using System.Collections.Immutable;
using System.Diagnostics;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

public sealed class KnowledgeGraphService : IKnowledgeGraphService, IDisposable
{
    private sealed record View(KnowledgeWorkspaceState State, KnowledgeSnapshot? Snapshot, KnowledgeQueries? Queries);
    private readonly string _root;
    private readonly string _workspaceId;
    private readonly IKnowledgeGraphStore _store;
    private readonly IKnowledgeExtractor _extractor;
    private readonly WorkspaceKnowledgeReader _reader;
    private readonly bool _watch;
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private readonly SemaphoreSlim _synchronization = new(1, 1);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _watchGate = new();
    private volatile View _view = new(new(), null, null);
    private volatile KnowledgeProgress? _progress;
    private volatile string? _error;
    private volatile bool _initialized;
    private FileSystemWatcher? _watcher;
    private Task? _background;
    private int _dirty;
    private int _building;
    private int _disposed;
    private long _changes;

    public KnowledgeGraphService(string workspaceRoot, IKnowledgeGraphStore store, IKnowledgeExtractor? extractor = null,
        IReadOnlyList<string>? readPaths = null, bool watch = true)
    {
        _root = Path.GetFullPath(workspaceRoot);
        _workspaceId = KnowledgePaths.WorkspaceId(_root);
        _store = store;
        _extractor = extractor ?? new CSharpKnowledgeExtractor();
        _reader = new(_root, readPaths);
        _watch = watch;
    }
    public async Task InitializeAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_initialized) return;
        await _initialization.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await SynchronizeAsync(ct).ConfigureAwait(false);
            _initialized = true;
            if (_view.State.Enabled)
            {
                Interlocked.Exchange(ref _dirty, 1); // Reconcile hashes on every workspace open.
                if (!_watch && _view.Snapshot is { } existing && existing.ExtractorVersion == _extractor.Version)
                {
                    var (files, _) = await _reader.ReadAsync(ct).ConfigureAwait(false);
                    if (files.Select(f => new KnowledgeFile(f.Path, f.Sha256)).SequenceEqual(existing.Files)) Interlocked.Exchange(ref _dirty, 0);
                }
                ConfigureWatcher();
                if (_watch) ScheduleRefresh();
            }
        }
        finally { _initialization.Release(); }
    }
    public async Task<KnowledgeStatus> GetStatusAsync(CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await SynchronizeAsync(ct).ConfigureAwait(false);
        ConfigureWatcher();
        if (_watch && _view.State.Enabled && _dirty != 0 && _error is null) ScheduleRefresh();
        return Status();
    }
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _store.SetEnabledAsync(enabled, ct).ConfigureAwait(false);
        await SynchronizeAsync(ct).ConfigureAwait(false);
        ConfigureWatcher();
        if (enabled) await RefreshAsync(ct).ConfigureAwait(false);
    }
    public async Task<KnowledgeSnapshot?> GetSnapshotAsync(CancellationToken ct)
    {
        await GetStatusAsync(ct).ConfigureAwait(false);
        return _view.State.Enabled ? _view.Snapshot : null;
    }
    public async Task<KnowledgeResult> QueryAsync(KnowledgeQuery query, CancellationToken ct)
    {
        await GetStatusAsync(ct).ConfigureAwait(false);
        var view = _view;
        var status = Status(view);
        if (!view.State.Enabled || view.Queries is null)
            return new(status, [], [], [], Message: view.State.Enabled ? "No completed graph yet. Refresh the workspace index." : "Knowledge indexing is disabled. Enable it for this workspace in CLI or Desktop.");
        return view.Queries.Execute(query, status, ct);
    }
    public async Task RefreshAsync(CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _refresh.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await SynchronizeAsync(linked.Token).ConfigureAwait(false);
            if (!_view.State.Enabled) throw new InvalidOperationException("Enable knowledge indexing for this workspace before refreshing.");
            Interlocked.Exchange(ref _building, 1);
            Interlocked.Exchange(ref _dirty, 1);
            _error = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var expectedRevision = _view.State.Revision;
                var changes = Interlocked.Read(ref _changes);
                var timer = Stopwatch.StartNew();
                _progress = new(0, 0, "Reading workspace files");
                var (files, readDiagnostics) = await _reader.ReadAsync(linked.Token).ConfigureAwait(false);
                var extraction = await _extractor.ExtractAsync(new(_workspaceId, files), new ProgressReceiver(p => _progress = p), linked.Token).ConfigureAwait(false);
                _progress = new(files.Length, files.Length, "Calculating communities");
                var clustered = await Task.Run(() => KnowledgeCommunities.Calculate(extraction.Nodes, extraction.Edges, linked.Token), linked.Token).ConfigureAwait(false);
                // A source edit during analysis must never publish a graph claiming the new file contents.
                var (verified, _) = await _reader.ReadAsync(linked.Token).ConfigureAwait(false);
                if (!files.Select(x => new KnowledgeFile(x.Path, x.Sha256)).SequenceEqual(verified.Select(x => new KnowledgeFile(x.Path, x.Sha256))) ||
                    changes != Interlocked.Read(ref _changes)) continue;
                var snapshot = new KnowledgeSnapshot(1, _extractor.Version, _workspaceId, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
                    files.Select(x => new KnowledgeFile(x.Path, x.Sha256)).ToImmutableArray(), clustered.Nodes, extraction.Edges,
                    readDiagnostics.AddRange(extraction.Diagnostics), clustered.Communities,
                    new(timer.ElapsedMilliseconds, GC.GetTotalMemory(false), extraction.ReusedSyntaxTrees));
                if (!await _store.TryPublishAsync(snapshot, expectedRevision, linked.Token).ConfigureAwait(false))
                {
                    await SynchronizeAsync(linked.Token).ConfigureAwait(false);
                    if (!_view.State.Enabled) return;
                    continue;
                }
                await SynchronizeAsync(linked.Token).ConfigureAwait(false);
                if (changes == Interlocked.Read(ref _changes)) Interlocked.Exchange(ref _dirty, 0);
                return;
            }
            _error = "Workspace changed during indexing or another host published first. The previous graph is retained; refresh will retry.";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            _error = error.Message;
            throw;
        }
        finally { _progress = null; Interlocked.Exchange(ref _building, 0); _refresh.Release(); }
    }
    private async Task SynchronizeAsync(CancellationToken ct)
    {
        await _synchronization.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _store.ReadStateAsync(ct).ConfigureAwait(false);
            if (_initialized && state == _view.State) return;
            var snapshot = _view.Snapshot;
            if (state.Generation != snapshot?.Generation)
            {
                snapshot = await _store.LoadSnapshotAsync(ct).ConfigureAwait(false);
                // State and payload loads are individually atomic; another host may publish between them.
                state = await _store.ReadStateAsync(ct).ConfigureAwait(false);
                if (snapshot?.Generation != state.Generation) { Interlocked.Exchange(ref _dirty, 1); return; }
            }
            if (snapshot is not null)
            {
                if (snapshot.WorkspaceId != _workspaceId || snapshot.SchemaVersion != 1)
                    throw new InvalidDataException("Knowledge cache belongs to a different workspace or schema.");
                if (snapshot.ExtractorVersion != _extractor.Version) Interlocked.Exchange(ref _dirty, 1);
            }
            var queries = snapshot == _view.Snapshot ? _view.Queries : snapshot is null ? null : new KnowledgeQueries(snapshot);
            _view = new(state, snapshot, queries);
        }
        finally { _synchronization.Release(); }
    }
    private KnowledgeStatus Status() => Status(_view);
    private KnowledgeStatus Status(View view)
    {
        var state = !view.State.Enabled ? KnowledgeState.Disabled : _building != 0 ? KnowledgeState.Building :
            _error is not null ? KnowledgeState.Failed : _dirty != 0 || view.Snapshot is null ? KnowledgeState.Stale : KnowledgeState.Ready;
        return new(state, _workspaceId, view.Snapshot?.Generation, view.Snapshot?.CreatedAt,
            view.Snapshot?.Files.Length ?? 0, view.Snapshot?.Nodes.Length ?? 0, view.Snapshot?.Edges.Length ?? 0, _progress, _error);
    }
    private void ConfigureWatcher()
    {
        if (!_watch) return;
        lock (_watchGate)
        {
            if (_disposed != 0) return;
            if (!_view.State.Enabled) { _watcher?.Dispose(); _watcher = null; return; }
            if (_watcher is not null) return;
            KnowledgePaths.Resolve(_root, ".");
            _watcher = new(_root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            _watcher.Changed += Changed; _watcher.Created += Changed; _watcher.Deleted += Changed;
            _watcher.Renamed += (_, _) => MarkStale();
            _watcher.Error += (_, _) => MarkStale(); // Overflow requires a full manifest reconciliation.
            _watcher.EnableRaisingEvents = true;
        }
    }
    private void Changed(object sender, FileSystemEventArgs args)
    {
        var extension = Path.GetExtension(args.FullPath);
        if (new[] { ".cs", ".md", ".csproj", ".props", ".targets", ".sln", ".slnx" }.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            Path.GetFileName(args.FullPath) is ".gitignore" or "exclude" || Directory.Exists(args.FullPath)) MarkStale();
    }
    public void MarkStale()
    {
        if (_disposed != 0) return;
        Interlocked.Increment(ref _changes); Interlocked.Exchange(ref _dirty, 1);
        if (_watch && _view.State.Enabled) ScheduleRefresh();
    }
    private void ScheduleRefresh()
    {
        lock (_watchGate)
        {
            if (_disposed != 0 || _background is { IsCompleted: false }) return;
            _background = Task.Run(async () =>
            {
                try
                {
                    do
                    {
                        await Task.Delay(750, _lifetime.Token).ConfigureAwait(false);
                        if (_dirty == 0 || !_view.State.Enabled) break;
                        await RefreshAsync(_lifetime.Token).ConfigureAwait(false);
                    } while (_dirty != 0 && _error is null && _view.State.Enabled);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { _error = error.Message; }
                finally
                {
                    lock (_watchGate)
                    {
                        _background = null;
                        if (_disposed == 0 && _dirty != 0 && _error is null && _view.State.Enabled) ScheduleRefresh();
                    }
                }
            });
        }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        lock (_watchGate) { _watcher?.Dispose(); _watcher = null; }
        // Work runs off the UI dispatcher and observes lifetime cancellation. Do not block WPF disposal.
    }
    private sealed class ProgressReceiver(Action<KnowledgeProgress> report) : IProgress<KnowledgeProgress>
    { public void Report(KnowledgeProgress value) => report(value); }
}
