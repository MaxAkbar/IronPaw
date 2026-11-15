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
