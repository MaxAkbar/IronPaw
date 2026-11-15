using System.Runtime.CompilerServices;
using System.Text.Json;
using IronPaw.AgentCore;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence;
using IronPaw.AgentCore.Persistence.CSharpDb;
using IronPaw.AgentCore.Tools;

namespace IronPaw.AgentCore.Tests;

[TestClass]
public sealed class SessionKnowledgeIntegrationTests
{
    [TestMethod]
    public async Task RealWorkflowRetainsUntrimmedReceiptsAndPublishesSessionEvidenceWithoutExtraModelCalls()
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-session-integration-").FullName;
        try
        {
            await using var store = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(root, "workflows.cdb"));
            var provider = new SessionKnowledgeProvider(root, store, _ => new MemoryKnowledgeGraphStore());
            var session = new SessionKey("current"); var caller = CallerIdentity.LocalOwner();
            var graph = provider.GetSession(session, caller); await graph.SetEnabledAsync(true, default);
            var tool = new ReceiptTool(); var client = new ProbeClient();
            using var lane = new SessionLaneScheduler();
            var runtime = Runtime(root, store, lane, client, new InMemoryToolRegistry(new[] { (ITool)tool }.Concat(SessionKnowledgeTool.CreateAll(provider))));
            var request = new AgentRunRequest(session, "Keep original receipt evidence", "local", "fixture", new(ToolProfile.Coding), caller, ContextWindowChars: 1024)
                { EnableSessionKnowledge = true };
            var result = await runtime.RunAsync(request, NullAgentEventSink.Instance, default);
            Assert.AreEqual(AgentRunStatus.Succeeded, result.Status);
            Assert.AreEqual(2, client.Requests.Count);
            Assert.IsTrue(client.Requests.All(r => r.Tools.Any(t => t.Name == "session_knowledge_query")));
            var transcriptTool = result.Transcript.Single(m => m.Role == ChatRole.Tool);
            Assert.IsTrue(transcriptTool.Content.Length < tool.Content.Length);
            var checkpoint = (await store.GetAsync(result.RunId, default))!;
            Assert.AreEqual(tool.Content, checkpoint.ToolExecutions![0].Result!.Content);
            Assert.IsNotNull(checkpoint.ToolExecutions[0].RecordedAt);
            Assert.IsTrue(checkpoint.ModelCalls!.All(call => call.RecordedAt.HasValue));
            var node = (await graph.GetSnapshotAsync(default))!.Nodes.Single(n => n.Kind == "tool-result");
            var source = (await ((IKnowledgeSourceResolver)graph).ResolveSourceAsync(node.Sources[0], default))!;
            Assert.Contains("UNTRIMMED_RECEIPT_EVIDENCE", source.Content);
            Assert.AreEqual(2, client.Requests.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task SavedRunsWithoutTheOptInFlagResumeWithTheirOriginalToolCatalog()
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-session-replay-").FullName;
        try
        {
            await using var store = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(root, "workflows.cdb"));
            using var lane = new SessionLaneScheduler();
            using var cancellation = new CancellationTokenSource();
            var tool = new ReceiptTool(); var firstClient = new ProbeClient(interrupt: cancellation);
            var initial = Runtime(root, store, lane, firstClient, new InMemoryToolRegistry([tool]));
            var request = new AgentRunRequest(new("older"), "Existing accepted workflow", "local", "fixture", new(ToolProfile.Coding), CallerIdentity.LocalOwner());
            await Assert.ThrowsAsync<OperationCanceledException>(() => initial.RunAsync(request, NullAgentEventSink.Instance, cancellation.Token));
            var saved = Assert.ContainsSingle(await store.ListAsync(default));
            Assert.IsFalse(saved.Request.EnableSessionKnowledge); Assert.AreEqual(1, tool.Calls);
            var provider = new SessionKnowledgeProvider(root, store, _ => new MemoryKnowledgeGraphStore());
            await provider.GetSession(request.SessionKey, request.Caller).SetEnabledAsync(true, default);
            var client = new ProbeClient(finishOnly: true);
            var resumed = Runtime(root, store, lane, client, new InMemoryToolRegistry(new[] { (ITool)tool }.Concat(SessionKnowledgeTool.CreateAll(provider))));
            var result = await resumed.ResumeAsync(new(saved.RunId), request.Caller, NullAgentEventSink.Instance, default);
            Assert.AreEqual(AgentRunStatus.Succeeded, result.Status);
            Assert.AreEqual(1, tool.Calls);
            Assert.IsTrue(client.Requests.All(r => r.Tools.All(t => !t.Name.StartsWith("session_knowledge_", StringComparison.Ordinal))));
        }
        finally { Directory.Delete(root, true); }
    }

    private static AgentOrchestrator Runtime(string root, IWorkflowStore store, ISessionLaneScheduler lanes, ILlmClient client, IToolRegistry tools) =>
        new(lanes, new FileSessionStore(new(Path.Combine(root, "sessions.json"), TimeSpan.Zero)), new JsonTranscriptStore(Path.Combine(root, "transcripts")),
            tools, new ToolExecutor(), new ToolSchemaNormalizer(), client, new TranscriptSanitizer(), new ToolResultTruncator(), new DefaultSystemPromptBuilder(), workflowStore: store);
    private sealed class ReceiptTool : ITool
    {
        public string Content { get; } = "UNTRIMMED_RECEIPT_EVIDENCE\n" + new string('x', 20_000);
        public int Calls { get; private set; }
        public ToolDescriptor Descriptor { get; } = new("receipt", "Returns fixture receipt data.", JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }), "group:fs");
        public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken ct)
        { Calls++; return Task.FromResult(ToolResult.Success(Content, ContentTrust.Untrusted)); }
    }
    private sealed class ProbeClient(bool finishOnly = false, CancellationTokenSource? interrupt = null) : ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];
        public async IAsyncEnumerable<LlmDelta> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request); await Task.Yield();
            if (interrupt is not null && Requests.Count > 1) { interrupt.Cancel(); ct.ThrowIfCancellationRequested(); }
            if (!finishOnly && Requests.Count == 1) yield return new ToolCallDelta("fixture-call", "receipt", JsonSerializer.SerializeToElement(new { }));
            else yield return new AssistantTextDelta("Finished the fixture workflow.");
            yield return new CompletedDelta();
        }
    }
}
