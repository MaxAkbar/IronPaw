using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence.CSharpDb;
using IronPaw.Cli;

namespace IronPaw.Cli.Tests;

[TestClass]
public sealed class KnowledgeCommandsTests
{
    [TestMethod]
    public async Task ConversationCommandsReadOnlyTheSelectedSessionAndExportMessageReferences()
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-session-cli-").FullName;
        try
        {
            await using var workflows = await CSharpDbWorkflowStore.OpenAsync(Path.Combine(root, "workflows.cdb"));
            var caller = CallerIdentity.LocalOwner(); var session = new SessionKey("selected"); var now = DateTimeOffset.UtcNow;
            var request = new AgentRunRequest(session, "We selected CSharpDB for durable receipts.", "local", "fixture", new(ToolProfile.Coding), caller);
            await workflows.CreateAsync(new("one", "one", null, "task", request, now, now), default);
            var provider = new SessionKnowledgeProvider(root, workflows, _ => new MemoryKnowledgeGraphStore());
            var output = new StringWriter();
            Assert.AreEqual(0, await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["enable"], output, default));
            output.GetStringBuilder().Clear();
            Assert.AreEqual(0, await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["query", "durable receipts"], output, default));
            Assert.Contains("CSharpDB", output.ToString());
            var snapshot = (await provider.GetSession(session, caller).GetSnapshotAsync(default))!;
            var user = snapshot.Nodes.Single(n => n.Sources[0].Reference?.Role == ChatRole.User);
            output.GetStringBuilder().Clear();
            Assert.AreEqual(0, await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["source", user.Id], output, default));
            Assert.Contains("durable receipts", output.ToString());
            Assert.AreEqual(2, await KnowledgeCommands.ExecuteSessionAsync(provider, new("other"), ["source", user.Id], TextWriter.Null, default));
            var export = Path.Combine(root, "export");
            Assert.AreEqual(0, await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["export", export], TextWriter.Null, default));
            Assert.Contains("Session:", await File.ReadAllTextAsync(Path.Combine(export, "GRAPH_REPORT.md")));
            await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["disable"], TextWriter.Null, default);
            Assert.AreEqual(2, await KnowledgeCommands.ExecuteSessionAsync(provider, session, ["query", "receipts"], TextWriter.Null, default));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task EnableQueryPathExportDisableAndReopenNeedNoProviderOrWorkflowStore()
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-knowledge-cli-").FullName;
        var stateRoot = Directory.CreateTempSubdirectory("IronPaw-knowledge-cli-state-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Source.cs"), "public class First { public void Start() => End(); public void End() { } }");
            using (var service = new KnowledgeGraphService(root, new CSharpDbKnowledgeGraphStore(KnowledgePaths.DatabasePath(stateRoot, root)), watch: false))
            {
                var text = new StringWriter();
                Assert.AreEqual(0, await KnowledgeCommands.ExecuteAsync(service, ["enable"], text, default));
                Assert.Contains("Ready", text.ToString());
                text.GetStringBuilder().Clear();
                Assert.AreEqual(0, await KnowledgeCommands.ExecuteAsync(service, ["query", "First"], text, default));
                Assert.Contains("Source.cs", text.ToString());
                text.GetStringBuilder().Clear();
                Assert.AreEqual(0, await KnowledgeCommands.ExecuteAsync(service, ["path", "Start", "End"], text, default));
                Assert.Contains("calls", text.ToString());
                var output = Path.Combine(stateRoot, "export");
                Assert.AreEqual(0, await KnowledgeCommands.ExecuteAsync(service, ["export", output], text, default));
                using var exported = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "graph.json")));
                Assert.AreEqual(1, exported.RootElement.GetProperty("SchemaVersion").GetInt32());
                Assert.IsTrue(File.Exists(Path.Combine(output, "GRAPH_REPORT.md")));
                await Assert.ThrowsAsync<IOException>(() => KnowledgeCommands.ExecuteAsync(service, ["export", output], text, default));
            }
            using var reopened = new KnowledgeGraphService(root, new CSharpDbKnowledgeGraphStore(KnowledgePaths.DatabasePath(stateRoot, root)), watch: false);
            Assert.AreEqual(KnowledgeState.Ready, (await reopened.GetStatusAsync(default)).State);
            await KnowledgeCommands.ExecuteAsync(reopened, ["disable"], TextWriter.Null, default);
            Assert.AreEqual(2, await KnowledgeCommands.ExecuteAsync(reopened, ["query", "First"], TextWriter.Null, default));
            Assert.IsFalse(Directory.Exists(Path.Combine(stateRoot, "workflows")));
        }
        finally { Directory.Delete(root, true); Directory.Delete(stateRoot, true); }
    }
    [TestMethod]
    public async Task InvalidCommandsAndInteractiveQuotingAreHandledExplicitly()
    {
        CollectionAssert.AreEqual(new[] { "query", "two words" }, KnowledgeCommands.ParseInteractive("/knowledge query \"two words\""));
        Assert.Throws<ArgumentException>(() => KnowledgeCommands.ParseInteractive("/knowledge query \"unfinished"));
        var root = Directory.CreateTempSubdirectory("IronPaw-knowledge-cli-invalid-").FullName;
        try
        {
            using var service = new KnowledgeGraphService(root, new MemoryKnowledgeGraphStore(), watch: false);
            await Assert.ThrowsAsync<ArgumentException>(() => KnowledgeCommands.ExecuteAsync(service, ["path", "one"], TextWriter.Null, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => KnowledgeCommands.ExecuteAsync(service, ["refresh"], TextWriter.Null, default));
        }
        finally { Directory.Delete(root, true); }
    }
}
