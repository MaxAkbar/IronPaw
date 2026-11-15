using System.Collections.Immutable;
using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence.CSharpDb;
using IronPaw.AgentCore.Tools;

namespace IronPaw.AgentCore.Knowledge.Tests;

[TestClass]
public sealed class SessionKnowledgeTests
{
    private static readonly CallerIdentity Owner = CallerIdentity.LocalOwner();
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-11-15T10:00:00Z");

    [TestMethod]
    public async Task CurrentSessionUsesOriginalReceiptsAndStableReferencesRatherThanTrimmedOrImportedHistory()
    {
        using var fixture = new KnowledgeFixture(false);
        await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(fixture.Root, "workflows.cdb"));
        var original = "ORIGINAL_RECEIPT_SENTINEL\n" + new string('x', 24_000);
        var checkpoint = Run("one", "current", Owner, original);
        await workflows.CreateAsync(checkpoint, default);
        var cache = new CSharpDbKnowledgeGraphStore(Path.Combine(fixture.Root, "sessions.cdb"));
        var scope = new KnowledgeSessionScope(KnowledgePaths.WorkspaceId(fixture.Root), "current", Owner.Id, true);
        var service = new SessionKnowledgeGraphService(scope, workflows, cache);
        await service.SetEnabledAsync(true, default);
        var snapshot = (await service.GetSnapshotAsync(default))!;
        Assert.AreEqual(scope, snapshot.SessionScope);
        Assert.IsFalse(JsonSerializer.Serialize(snapshot).Contains("UNRELATED_INITIAL_HISTORY", StringComparison.Ordinal));
        var result = snapshot.Nodes.Single(n => n.Kind == "tool-result");
        Assert.Contains("ORIGINAL_RECEIPT_SENTINEL", result.Text!);
        Assert.IsTrue(result.TextTruncated);
        Assert.AreEqual(KnowledgePaths.Digest(original), result.Sources[0].Sha256);
        var document = (await service.ResolveSourceAsync(result.Sources[0], default))!;
        Assert.Contains("ORIGINAL_RECEIPT_SENTINEL", document.Content);
        Assert.IsTrue(document.Truncated); Assert.AreEqual(ContentTrust.Untrusted, document.Trust);
        Assert.AreEqual(ChatRole.Tool, result.Sources[0].Reference!.Role);
        Assert.AreEqual(Time, result.Sources[0].Reference!.RecordedAt);
        var reopened = new SessionKnowledgeGraphService(scope, workflows, new CSharpDbKnowledgeGraphStore(Path.Combine(fixture.Root, "sessions.cdb")));
        CollectionAssert.AreEqual(snapshot.Nodes.Select(n => n.Id).ToArray(), (await reopened.GetSnapshotAsync(default))!.Nodes.Select(n => n.Id).ToArray());
        var assistant = snapshot.Nodes.Single(n => n.Kind == "message" && n.Sources[0].Reference?.Role == ChatRole.Assistant);
        Assert.Contains("I think", assistant.Text!); Assert.AreEqual(ChatRole.Assistant, assistant.Sources[0].Reference!.Role);
        Assert.IsFalse(snapshot.Nodes.Any(n => n.Kind is "fact" or "decision"));
    }

    [TestMethod]
    public async Task SessionCallerAndWorkspaceBindingsPreventCrossConversationRetrievalAndSourceSpoofing()
    {
        using var fixture = new KnowledgeFixture(false);
        await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(fixture.Root, "workflows.cdb"));
        await workflows.CreateAsync(Run("mine", "same", Owner, "my receipt") with { Status = WorkflowStatus.Succeeded }, default);
        await workflows.CreateAsync(Run("other-session", "other", Owner, "OTHER_SESSION_SECRET"), default);
        await workflows.CreateAsync(Run("other-caller", "same", CallerIdentity.Authenticated("someone", "Someone"), "OTHER_CALLER_SECRET"), default);
        var caches = new Dictionary<KnowledgeSessionScope, IKnowledgeGraphStore>();
        var provider = new SessionKnowledgeProvider(fixture.Root, workflows, scope =>
        { if (!caches.TryGetValue(scope, out var cache)) caches[scope] = cache = new MemoryKnowledgeGraphStore(); return cache; });
        var mine = provider.GetSession(new("same"), Owner);
        await mine.SetEnabledAsync(true, default);
        var snapshot = (await mine.GetSnapshotAsync(default))!;
        var json = JsonSerializer.Serialize(snapshot);
        Assert.IsFalse(json.Contains("OTHER_SESSION_SECRET", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("OTHER_CALLER_SECRET", StringComparison.Ordinal));
        Assert.IsFalse(snapshot.Nodes.Any(n => n.Sources.Any(s => s.Reference?.RunId is "other-session" or "other-caller")));
        var source = snapshot.Nodes.First(n => n.Kind == "message").Sources[0];
        var forged = source with { Reference = source.Reference! with { RunId = "other-session", Id = "run:other-session:user" } };
        Assert.IsNull(await ((IKnowledgeSourceResolver)mine).ResolveSourceAsync(forged, default));
        var tool = SessionKnowledgeTool.CreateAll(provider).Single(t => t.Descriptor.Name == "session_knowledge_query");
        var output = await tool.ExecuteAsync(new("query", tool.Descriptor.Name, JsonSerializer.SerializeToElement(new { query = "SECRET", session = "other", caller = Owner.Id })),
            new(RunId.New(), new("same"), "local", "local", Owner), default);
        Assert.IsFalse(output.Content.Contains("OTHER_SESSION_SECRET", StringComparison.Ordinal));
        Assert.AreEqual(ContentTrust.Untrusted, output.Trust);
        Assert.AreEqual(KnowledgeState.Disabled, (await provider.GetSession(new("other"), Owner).GetStatusAsync(default)).State);
        await provider.GetSession(new("other"), Owner).SetEnabledAsync(true, default);
        var childContext = new ToolExecutionContext(RunId.New(), new("other"), "local", "local", Owner, ParentSessionKey: new("same"));
        var childOutput = await tool.ExecuteAsync(new("child", tool.Descriptor.Name, JsonSerializer.SerializeToElement(new { query = "OTHER_SESSION_SECRET" })), childContext, default);
        Assert.Contains("OTHER_SESSION_SECRET", childOutput.Content);
        Assert.IsFalse(childOutput.Content.Contains("my receipt", StringComparison.Ordinal));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetSession(new("same"), CallerIdentity.Authenticated("someone", "Someone")).SetEnabledAsync(true, default));
        using var otherRoot = new KnowledgeFixture(false);
        await using var otherStore = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(otherRoot.Root, "workflows.cdb"));
        var otherProvider = new SessionKnowledgeProvider(otherRoot.Root, otherStore, _ => new MemoryKnowledgeGraphStore());
        var other = otherProvider.GetSession(new("same"), Owner); await other.SetEnabledAsync(true, default);
        Assert.IsFalse((await other.GetSnapshotAsync(default))!.Nodes.Any(n => n.Kind == "message"));
    }

    [TestMethod]
    public async Task NewReceiptsRefreshTheGraphAndDisableRemovesCachedContentAndCounts()
    {
        using var fixture = new KnowledgeFixture(false);
        await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(fixture.Root, "workflows.cdb"));
        var run = Run("live", "current", Owner, "receipt");
        await workflows.CreateAsync(run, default);
        var service = new SessionKnowledgeGraphService(new(KnowledgePaths.WorkspaceId(fixture.Root), "current", Owner.Id, true), workflows, new MemoryKnowledgeGraphStore());
        await service.SetEnabledAsync(true, default);
        var original = (await service.GetSnapshotAsync(default))!;
        var userSource = original.Nodes.Single(n => n.Sources[0].Reference?.Kind == "user").Sources[0];
        run = await workflows.SaveAsync(run with { Control = WorkflowControl.Pause }, 0, "pause_requested", default);
        Assert.AreNotEqual(original.Generation, (await service.GetSnapshotAsync(default))!.Generation);
        Assert.IsNotNull(await service.ResolveSourceAsync(userSource, default));
        await service.SetEnabledAsync(false, default);
        var status = await service.GetStatusAsync(default);
        Assert.AreEqual(KnowledgeState.Disabled, status.State); Assert.AreEqual(0, status.Nodes); Assert.IsNull(status.Generation);
        Assert.IsEmpty((await service.QueryAsync(new("query", "receipt"), default)).Nodes);
        Assert.IsNull(await service.ResolveSourceAsync(userSource, default));
    }

    [TestMethod]
    public async Task ExplicitCodeMentionsLinkToSymbolsAndRetrievalResultsDoNotRecursivelyBecomeSearchText()
    {
        using var fixture = new KnowledgeFixture(false); fixture.Write("Worker.cs", "public class Worker { }");
        using var code = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore(), watch: false); await code.SetEnabledAsync(true, default);
        await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(fixture.Root, "workflows.cdb"));
        var run = Run("code", "current", Owner, "RECURSIVE_RETRIEVAL_SENTINEL") with
        { Request = Request("current", Owner) with { UserInput = "We discussed `Worker` and storage." } };
        var execution = run.ToolExecutions![0];
        run = run with { ModelCalls = [], ToolExecutions = [execution with { Call = execution.Call with { ToolName = "session_knowledge_query" } }] };
        await workflows.CreateAsync(run, default);
        var service = new SessionKnowledgeGraphService(new(KnowledgePaths.WorkspaceId(fixture.Root), "current", Owner.Id, true), workflows, new MemoryKnowledgeGraphStore(), code);
        await service.SetEnabledAsync(true, default);
        var snapshot = (await service.GetSnapshotAsync(default))!;
        Assert.IsTrue(snapshot.Edges.Any(e => e.Kind == "mentions" && snapshot.Nodes.Any(n => n.Id == e.To && n.Name == "Worker")));
        Assert.IsFalse(snapshot.Nodes.Any(n => n.Text?.Contains("RECURSIVE_RETRIEVAL_SENTINEL", StringComparison.Ordinal) == true));
        Assert.IsFalse((await service.QueryAsync(new("query", "RECURSIVE_RETRIEVAL_SENTINEL"), default)).Nodes.Any(n => n.Text?.Contains("RECURSIVE_RETRIEVAL_SENTINEL", StringComparison.Ordinal) == true));
    }

    [TestMethod]
    public void LegacyOptionalFieldsStayAbsentAndMessageLimitsAreReported()
    {
        var request = Request("legacy", Owner);
        Assert.IsFalse(JsonSerializer.Serialize(request).Contains("EnableSessionKnowledge", StringComparison.Ordinal));
        Assert.IsTrue(JsonSerializer.Serialize(request with { EnableSessionKnowledge = true }).Contains("EnableSessionKnowledge", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(new WorkflowModelCall("old")).Contains("RecordedAt", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(new KnowledgeSource("file.cs", 1, 1, 1, "hash")).Contains("Reference", StringComparison.Ordinal));
        var scope = new KnowledgeSessionScope("workspace", "legacy", Owner.Id, true);
        var calls = Enumerable.Range(0, SessionKnowledgeBuilder.MaxMessages + 10).Select(i => new WorkflowModelCall("model" + i, [new("text", "Recorded response " + i)])).ToArray();
        var graph = SessionKnowledgeBuilder.Build(scope, [Run("limit", "legacy", Owner, "receipt") with { ModelCalls = calls }], null, "generation", default);
        Assert.IsLessThanOrEqualTo(SessionKnowledgeBuilder.MaxMessages, graph.Nodes.Length);
        Assert.IsTrue(graph.Diagnostics.Any(d => d.Message.StartsWith("Message limit", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task MisboundConversationCachesFailClosedInsteadOfReturningAnotherCallersContent()
    {
        using var fixture = new KnowledgeFixture(false);
        await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(fixture.Root, "workflows.cdb"));
        var mine = new KnowledgeSessionScope(KnowledgePaths.WorkspaceId(fixture.Root), "current", Owner.Id, true);
        var stranger = CallerIdentity.Authenticated("stranger", "Stranger");
        var other = mine with { CallerId = stranger.Id, CallerIsOwner = false };
        var cache = new MemoryKnowledgeGraphStore(); var state = await cache.SetEnabledAsync(true, default);
        var graph = SessionKnowledgeBuilder.Build(other, [Run("private", "current", stranger, "CACHED_OTHER_CALLER_SECRET")], null, "poisoned", default);
        Assert.IsTrue(await cache.TryPublishAsync(graph, state.Revision, default));
        var service = new SessionKnowledgeGraphService(mine, workflows, cache);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.QueryAsync(new("query", "SECRET"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetSnapshotAsync(default));
    }

    private static AgentRunRequest Request(string session, CallerIdentity caller) => new(new(session), "Why did we choose CSharpDB for storage?", "local", "rule-based-v1", new(ToolProfile.Coding), caller);
    private static WorkflowCheckpoint Run(string id, string session, CallerIdentity caller, string receipt)
    {
        var call = new ToolCall("call", "read_file", JsonSerializer.SerializeToElement(new { path = "Worker.cs" }));
        return new(id, id, null, "task", Request(session, caller), Time, Time,
            InitialTranscript: [new(ChatRole.User, "UNRELATED_INITIAL_HISTORY")],
            ModelCalls: [new WorkflowModelCall("model", [new("text", "I think CSharpDB fits this session."), new("tool", ToolCall: call)]) { RecordedAt = Time }],
            ToolExecutions: [new WorkflowToolExecution("execution", call, ToolResult.Success(receipt), State: WorkflowToolState.Completed) { RecordedAt = Time }],
            Transcript: [new(ChatRole.Tool, "[tool result truncated]")]);
    }
}
