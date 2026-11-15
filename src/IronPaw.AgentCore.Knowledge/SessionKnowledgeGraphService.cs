using System.Collections.Immutable;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>A derived graph over one authorized session's immutable model/tool receipts.
/// No source history is copied from global transcripts or other workspace stores.</summary>
public sealed class SessionKnowledgeGraphService : IKnowledgeGraphService, IKnowledgeSourceResolver
{
    private sealed record View(KnowledgeWorkspaceState State, KnowledgeSnapshot? Snapshot, KnowledgeQueries? Queries);
    private readonly KnowledgeSessionScope _scope;
    private readonly IWorkflowStore _workflows;
    private readonly IKnowledgeGraphStore _store;
    private readonly IKnowledgeGraphService? _code;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile View _view = new(new(), null, null);
    private volatile string? _error;
    private volatile bool _building;

    public SessionKnowledgeGraphService(KnowledgeSessionScope scope, IWorkflowStore workflows,
        IKnowledgeGraphStore store, IKnowledgeGraphService? code = null)
    {
        _scope = scope; _workflows = workflows; _store = store; _code = code;
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.CallerId);
    }
    public async Task InitializeAsync(CancellationToken ct) => await SynchronizeAsync(false, ct).ConfigureAwait(false);
    public async Task<KnowledgeStatus> GetStatusAsync(CancellationToken ct)
    {
        if (_building) return Status(_view);
        await SynchronizeAsync(false, ct).ConfigureAwait(false);
        return Status(_view);
    }
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        if (!_scope.CallerIsOwner) throw new UnauthorizedAccessException("Only the local application owner can change conversation indexing.");
        await _store.SetEnabledAsync(enabled, ct).ConfigureAwait(false);
        await SynchronizeAsync(enabled, ct).ConfigureAwait(false);
    }
    public Task RefreshAsync(CancellationToken ct) => SynchronizeAsync(true, ct);
    public async Task<KnowledgeSnapshot?> GetSnapshotAsync(CancellationToken ct)
    {
        await SynchronizeAsync(false, ct).ConfigureAwait(false);
        return _view.State.Enabled ? _view.Snapshot : null;
    }
    public async Task<KnowledgeResult> QueryAsync(KnowledgeQuery query, CancellationToken ct)
    {
        await SynchronizeAsync(false, ct).ConfigureAwait(false);
        var view = _view;
        if (!view.State.Enabled) return new(Status(view), [], [], [], Message: "Conversation indexing is disabled for this session. Enable it in CLI or Desktop.");
        if (view.Queries is null || _error is not null) return new(Status(view), [], [], [], Message: "Conversation sources could not be reconciled; no cached conversation content was returned.");
        if (query.Operation == "impact") throw new ArgumentException("Conversation graphs support query, explain and path; impact is a code-analysis operation.");
        return view.Queries.Execute(query, Status(view), ct);
    }
    private async Task SynchronizeAsync(bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _error = null;
            var state = await _store.ReadStateAsync(ct).ConfigureAwait(false);
            if (!state.Enabled)
            {
                _view = new(state, null, null); // Disabled views expose neither old content nor counts.
                if (force) throw new InvalidOperationException("Enable conversation indexing for this session first.");
                return;
            }
            var snapshot = state.Generation == _view.Snapshot?.Generation ? _view.Snapshot : await _store.LoadSnapshotAsync(ct).ConfigureAwait(false);
            if (snapshot is not null && (snapshot.WorkspaceId != _scope.WorkspaceId || snapshot.SessionScope != _scope))
                throw new InvalidDataException("Conversation cache scope does not match this workspace, session and caller.");
            _view = new(state, snapshot, snapshot == _view.Snapshot ? _view.Queries : snapshot is null ? null : new KnowledgeQueries(snapshot));
            _building = true;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var runs = await ReadRunsAsync(ct).ConfigureAwait(false);
                KnowledgeSnapshot? code = null;
                if (_code is not null)
                    try { code = await _code.GetSnapshotAsync(ct).ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or System.Text.Json.JsonException)
                    { /* Optional code links cannot prevent conversation retrieval. */ }
                if (code?.WorkspaceId != _scope.WorkspaceId || code.SessionScope is not null) code = null;
                var generation = Fingerprint(runs, code);
                if (!force && snapshot?.Generation == generation && snapshot.ExtractorVersion == SessionKnowledgeBuilder.Version)
                { _view = new(state, snapshot, _view.Snapshot == snapshot ? _view.Queries : new KnowledgeQueries(snapshot)); return; }
                var built = await Task.Run(() => SessionKnowledgeBuilder.Build(_scope, runs, code, generation, ct), ct).ConfigureAwait(false);
                if (Fingerprint(await ReadRunsAsync(ct).ConfigureAwait(false), code) != generation) continue;
                if (await _store.TryPublishAsync(built, state.Revision, ct).ConfigureAwait(false))
                {
                    state = await _store.ReadStateAsync(ct).ConfigureAwait(false);
                    if (!state.Enabled) { _view = new(state, null, null); return; }
                    if (state.Generation != built.Generation) { snapshot = await _store.LoadSnapshotAsync(ct).ConfigureAwait(false); continue; }
                    _view = new(state, built, new KnowledgeQueries(built)); return;
                }
                state = await _store.ReadStateAsync(ct).ConfigureAwait(false);
                if (!state.Enabled) { _view = new(state, null, null); return; }
                snapshot = await _store.LoadSnapshotAsync(ct).ConfigureAwait(false);
            }
            throw new IOException("The session changed during indexing. Retry after the current receipt commits.");
        }
        catch (Exception error)
        {
            _error = error.Message;
            // Do not serve stale conversation content after a failed source/authorization reconciliation.
            _view = _view with { Snapshot = null, Queries = null };
            throw;
        }
        finally { _building = false; _gate.Release(); }
    }
    private async Task<IReadOnlyList<WorkflowCheckpoint>> ReadRunsAsync(CancellationToken ct) =>
        (await Task.Run(() => _workflows.ListAsync(ct), ct).ConfigureAwait(false)).Where(run => SessionKnowledgeBuilder.Allows(_scope, run))
            .OrderByDescending(run => run.UpdatedAt).ThenBy(run => run.RunId, StringComparer.Ordinal).Take(SessionKnowledgeBuilder.MaxRuns + 1).ToArray();
    private string Fingerprint(IReadOnlyList<WorkflowCheckpoint> runs, KnowledgeSnapshot? code) => KnowledgePaths.Digest(
        SessionKnowledgeBuilder.Version + "\0" + KnowledgePaths.SessionId(_scope) + "\0" + code?.Generation + "\0" +
        string.Join(';', runs.OrderBy(r => r.RunId, StringComparer.Ordinal).Select(r => r.RunId + ":" + r.Revision)));
    private KnowledgeStatus Status(View view) => new(_error is not null ? KnowledgeState.Failed : !view.State.Enabled ? KnowledgeState.Disabled : _building ? KnowledgeState.Building :
        KnowledgeState.Ready, _scope.WorkspaceId,
        view.Snapshot?.Generation, view.Snapshot?.CreatedAt, view.Snapshot?.Files.Length ?? 0,
        view.Snapshot?.Nodes.Length ?? 0, view.Snapshot?.Edges.Length ?? 0, Error: _error);

    public async Task<KnowledgeSourceDocument?> ResolveSourceAsync(KnowledgeSource source, CancellationToken ct)
    {
        var reference = source.Reference;
        if (reference is null || reference.SessionId != _scope.SessionId) return null;
        await SynchronizeAsync(false, ct).ConfigureAwait(false);
        var view = _view;
        if (!view.State.Enabled || view.Snapshot is null || !view.Snapshot.Nodes.Any(n => n.Sources.Any(s => s == source))) return null;
        IReadOnlyList<WorkflowCheckpoint> runs = [];
        if (reference.RunId.Length > 0)
        {
            var run = await Task.Run(() => _workflows.GetAsync(new(reference.RunId), ct), ct).ConfigureAwait(false);
            if (run is null || !SessionKnowledgeBuilder.Allows(_scope, run)) return null;
            runs = [run];
        }
        var item = SessionKnowledgeBuilder.ReadItems(_scope, runs, ct).Items.FirstOrDefault(item => item.Id == reference.Id && item.Reference.Kind == reference.Kind);
        if (item is null || KnowledgePaths.Digest(item.Content) != source.Sha256) return null;
        var title = $"{item.Label}\nSession: {_scope.SessionId}\nRun: {reference.RunId}\nRole: {reference.Role?.ToString() ?? "metadata"}\nRecorded: {reference.RecordedAt?.ToString("O") ?? "unavailable in the saved record"}";
        return new(title, item.Content[..Math.Min(item.Content.Length, 16_000)], ContentTrust.Untrusted, item.Content.Length > 16_000);
    }
}
