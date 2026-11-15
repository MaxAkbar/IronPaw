using System.Collections.Immutable;
using CSharpDB.Engine;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence.CSharpDb;

namespace IronPaw.AgentCore.Knowledge.Tests;

[TestClass]
public sealed class StoreAndRefreshTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedPublicationRollsBackBothNewPayloadAndGenerationPointer(bool cancel)
    {
        using var fixture = new KnowledgeFixture(); var graph = await fixture.SnapshotAsync();
        using var data = new KnowledgeFixture(false); var path = Path.Combine(data.Root, "knowledge.cdb");
        var store = new CSharpDbKnowledgeGraphStore(path);
        var state = await store.SetEnabledAsync(true, default);
        Assert.IsTrue(await store.TryPublishAsync(graph, state.Revision, default));
        var published = await store.ReadStateAsync(default);
        using var cancellation = new CancellationTokenSource();
        var interrupted = new CSharpDbKnowledgeGraphStore(path, async ct =>
        {
            if (cancel) { cancellation.Cancel(); await Task.Delay(1, ct); }
            else throw new IOException("Interruption after writing the candidate generation, before commit.");
        });
        var candidate = graph with { Generation = Guid.NewGuid().ToString("N"), Nodes = [] };
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted.TryPublishAsync(candidate, published.Revision, cancellation.Token));
        else await Assert.ThrowsAsync<IOException>(() => interrupted.TryPublishAsync(candidate, published.Revision, default));
        Assert.AreEqual(published, await store.ReadStateAsync(default));
        Assert.AreEqual(graph.Generation, (await store.LoadSnapshotAsync(default))!.Generation);
        Assert.AreEqual(graph.Nodes.Length, (await store.LoadSnapshotAsync(default))!.Nodes.Length);
    }
    [TestMethod]
    public async Task CSharpDbReopensChunkedSnapshotsAndRejectsStalePublicationAndDisableRaces()
    {
        using var fixture = new KnowledgeFixture(); var graph = await fixture.SnapshotAsync();
        using var database = new KnowledgeFixture(false);
        var path = Path.Combine(database.Root, "graph.cdb");
        var store = new CSharpDbKnowledgeGraphStore(path);
        var state = await store.SetEnabledAsync(true, default);
        var large = graph with { Nodes = graph.Nodes.Add(new("large", "heading", "Unicode", new string('x', 300_000) + "世界🌱", "", "", [])) };
        Assert.IsTrue(await store.TryPublishAsync(large, state.Revision, default));
        var reopened = new CSharpDbKnowledgeGraphStore(path);
        var loaded = (await reopened.LoadSnapshotAsync(default))!;
        CollectionAssert.AreEqual(large.Nodes.Select(n => n.QualifiedName).ToArray(), loaded.Nodes.Select(n => n.QualifiedName).ToArray());
        Assert.IsFalse(await reopened.TryPublishAsync(graph, state.Revision, default));
        var disabled = await reopened.SetEnabledAsync(false, default);
        Assert.IsFalse(await store.TryPublishAsync(graph, disabled.Revision, default));
        Assert.AreEqual(large.Generation, (await store.LoadSnapshotAsync(default))!.Generation);
        var enabled = await reopened.SetEnabledAsync(true, default);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.TryPublishAsync(graph, enabled.Revision, cancelled.Token));
        Assert.AreEqual(large.Generation, (await store.LoadSnapshotAsync(default))!.Generation);
    }
    [TestMethod]
    public async Task ConcurrentHostsCoordinateStateAndObserveNewGenerationsWithoutHoldingConnections()
    {
        using var fixture = new KnowledgeFixture(); using var data = new KnowledgeFixture(false);
        var path = Path.Combine(data.Root, "knowledge.cdb");
        using var first = new KnowledgeGraphService(fixture.Root, new CSharpDbKnowledgeGraphStore(path), watch: false);
        using var second = new KnowledgeGraphService(fixture.Root, new CSharpDbKnowledgeGraphStore(path), watch: false);
        await first.SetEnabledAsync(true, default);
        var initial = (await second.GetSnapshotAsync(default))!.Generation;
        fixture.Write("New.cs", "public class Added { }");
        await first.RefreshAsync(default);
        Assert.AreNotEqual(initial, (await second.GetSnapshotAsync(default))!.Generation);
        Assert.IsTrue((await second.QueryAsync(new("query", "Added"), default)).Nodes.Any(n => n.Name == "Added"));
        await second.SetEnabledAsync(false, default);
        Assert.AreEqual(KnowledgeState.Disabled, (await first.GetStatusAsync(default)).State);
    }
    [TestMethod]
    public async Task FailedAndCancelledBuildsPreserveThePreviousCompletedGraph()
    {
        using var fixture = new KnowledgeFixture(); var extractor = new ControlledExtractor();
        var store = new MemoryKnowledgeGraphStore();
        using var service = new KnowledgeGraphService(fixture.Root, store, extractor, watch: false);
        await service.SetEnabledAsync(true, default);
        var original = (await service.GetSnapshotAsync(default))!.Generation;
        extractor.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => service.RefreshAsync(default));
        Assert.AreEqual(KnowledgeState.Failed, (await service.GetStatusAsync(default)).State);
        Assert.AreEqual(original, (await service.GetSnapshotAsync(default))!.Generation);
        extractor.Fail = false; extractor.Hold = true;
        using var cancellation = new CancellationTokenSource();
        var refresh = service.RefreshAsync(cancellation.Token);
        await extractor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh);
        Assert.AreEqual(original, (await store.LoadSnapshotAsync(default))!.Generation);
    }
    [TestMethod]
    public async Task WatcherReconcilesEditsRenamesAndOverflowStyleInvalidationsAutomatically()
    {
        using var fixture = new KnowledgeFixture(false); fixture.Write("Source.cs", "class First { }");
        using var service = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore());
        await service.SetEnabledAsync(true, default);
        fixture.Write("Source.cs", "class Second { }");
        await WaitAsync(async () => (await service.GetSnapshotAsync(default))!.Nodes.Any(n => n.Name == "Second"));
        File.Move(Path.Combine(fixture.Root, "Source.cs"), Path.Combine(fixture.Root, "Renamed.cs"));
        service.MarkStale(); // Same invalidation/reconciliation path used by watcher Error/overflow.
        await WaitAsync(async () => (await service.GetSnapshotAsync(default))!.Files.Any(f => f.Path == "Renamed.cs"));
        Assert.IsFalse((await service.GetSnapshotAsync(default))!.Files.Any(f => f.Path == "Source.cs"));
        await service.SetEnabledAsync(false, default);
        fixture.Write("Source.cs", "class Third { }");
        Assert.AreEqual(KnowledgeState.Disabled, (await service.GetStatusAsync(default)).State);
    }
    [TestMethod]
    public async Task UnknownDatabaseSchemaIsRejectedWithoutDestroyingIt()
    {
        using var fixture = new KnowledgeFixture(false); var path = Path.Combine(fixture.Root, "knowledge.cdb");
        var store = new CSharpDbKnowledgeGraphStore(path); await store.ReadStateAsync(default);
        await using (var db = await Database.OpenAsync(path)) await using (var result = await db.ExecuteAsync("UPDATE knowledge_schema SET version = 999 WHERE id = 1")) { }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadStateAsync(default));
        Assert.IsTrue(File.Exists(path));
    }
    [TestMethod]
    public async Task EditingDuringAnalysisCannotPublishMixedFileHashes()
    {
        using var fixture = new KnowledgeFixture(false); fixture.Write("Source.cs", "class Old { }");
        var extractor = new EditingExtractor(fixture);
        using var service = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore(), extractor, watch: false);
        await service.SetEnabledAsync(true, default);
        var snapshot = (await service.GetSnapshotAsync(default))!;
        Assert.IsTrue(snapshot.Nodes.Any(n => n.Name == "New"));
        Assert.IsFalse(snapshot.Nodes.Any(n => n.Name == "Old"));
        Assert.IsTrue(snapshot.Edges.All(e => snapshot.Files.Any(f => f.Sha256 == e.Source.Sha256 && f.Path == e.Source.Path)));
    }
    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await condition()) await Task.Delay(100, timeout.Token);
    }
    private sealed class ControlledExtractor : IKnowledgeExtractor
    {
        private readonly CSharpKnowledgeExtractor _inner = new();
        public bool Fail { get; set; } public bool Hold { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Version => _inner.Version;
        public async Task<KnowledgeExtraction> ExtractAsync(KnowledgeExtractionContext context, IProgress<KnowledgeProgress>? progress, CancellationToken ct)
        {
            if (Fail) throw new IOException("Fixture analysis failure.");
            if (Hold) { Started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            return await _inner.ExtractAsync(context, progress, ct);
        }
    }
    private sealed class EditingExtractor(KnowledgeFixture fixture) : IKnowledgeExtractor
    {
        private readonly CSharpKnowledgeExtractor _inner = new(); private bool _edited;
        public string Version => _inner.Version;
        public async Task<KnowledgeExtraction> ExtractAsync(KnowledgeExtractionContext context, IProgress<KnowledgeProgress>? progress, CancellationToken ct)
        {
            var result = await _inner.ExtractAsync(context, progress, ct);
            if (!_edited) { fixture.Write("Source.cs", "class New { }"); _edited = true; }
            return result;
        }
    }
}
