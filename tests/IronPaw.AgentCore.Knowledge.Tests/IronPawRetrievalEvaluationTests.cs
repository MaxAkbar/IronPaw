using System.Diagnostics;
using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;

namespace IronPaw.AgentCore.Knowledge.Tests;

[TestClass]
public sealed class IronPawRetrievalEvaluationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TwentySourceVerifiedIronPawQuestionsRetainTheirOwningSourceEvidence()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "IronPaw.sln"))) root = root.Parent ?? throw new DirectoryNotFoundException("IronPaw source checkout is required for this repository evaluation.");
        (string Question, string Symbol, string Source)[] cases =
        [
            ("Where does ToolPolicyEvaluator filter permitted tools?", "ToolPolicyEvaluator", "src/IronPaw.AgentCore.Tools/ToolPolicyEvaluator.cs"),
            ("Where does DefaultSystemPromptBuilder construct prompts?", "DefaultSystemPromptBuilder", "src/IronPaw.AgentCore/DefaultSystemPromptBuilder.cs"),
            ("Where does CSharpDbApplicationStore retain application memories?", "CSharpDbApplicationStore", "src/IronPaw.AgentCore.Persistence.CSharpDb/CSharpDbApplicationStore.cs"),
            ("Where does CSharpDbWorkflowStore persist workflows?", "CSharpDbWorkflowStore", "src/IronPaw.AgentCore.Persistence.CSharpDb/CSharpDbWorkflowStore.cs"),
            ("Where does AgentOrchestrator coordinate runs?", "AgentOrchestrator", "src/IronPaw.AgentCore/AgentOrchestrator.cs"),
            ("Where does TaskGraphHostController expose graph controls?", "TaskGraphHostController", "src/IronPaw.AgentCore/TaskGraphHostController.cs"),
            ("Where does TaskGraphScheduler schedule dependent work?", "TaskGraphScheduler", "src/IronPaw.AgentCore/TaskGraphScheduler.cs"),
            ("Where does IsolatedAgentTaskExecutor construct a child runtime?", "IsolatedAgentTaskExecutor", "src/IronPaw.AgentCore/IsolatedAgentTaskExecutor.cs"),
            ("Where does GitTaskWorkspaceManager prepare isolated workspaces?", "GitTaskWorkspaceManager", "src/IronPaw.AgentCore.Tools/GitTaskWorkspaceManager.cs"),
            ("Where does ScopedTaskToolRegistry enforce task path scopes?", "ScopedTaskToolRegistry", "src/IronPaw.AgentCore.Tools/ScopedTaskToolRegistry.cs"),
            ("Where does McpHost load connector configuration?", "McpHost", "src/IronPaw.AgentCore.Mcp/McpHost.cs"),
            ("Where does BrowserRuntime manage browsing?", "BrowserRuntime", "src/IronPaw.AgentCore.Browser/BrowserRuntime.cs"),
            ("Where does ToolExecutor execute tools?", "ToolExecutor", "src/IronPaw.AgentCore.Tools/ToolExecutor.cs"),
            ("Where does DefaultAgentCatalog register specialists?", "DefaultAgentCatalog", "src/IronPaw.AgentCore/DefaultAgentCatalog.cs"),
            ("Where does LiveEvaluationRunner coordinate evaluation campaigns?", "LiveEvaluationRunner", "src/IronPaw.AgentCore/LiveEvaluationRunner.cs"),
            ("Where does SessionLaneScheduler serialize a session?", "SessionLaneScheduler", "src/IronPaw.AgentCore/SessionLaneScheduler.cs"),
            ("Where does ToolResultTruncator bound tool output?", "ToolResultTruncator", "src/IronPaw.AgentCore/ToolResultTruncator.cs"),
            ("Where does ApplicationFileLock coordinate storage access?", "ApplicationFileLock", "src/IronPaw.AgentCore.Persistence.CSharpDb/ApplicationFileLock.cs"),
            ("Where does KnowledgeGraphService publish refreshed knowledge?", "KnowledgeGraphService", "src/IronPaw.AgentCore.Knowledge/KnowledgeGraphService.cs"),
            ("Where does WorkspaceKnowledgeReader enforce inventory exclusions?", "WorkspaceKnowledgeReader", "src/IronPaw.AgentCore.Knowledge/WorkspaceKnowledgeReader.cs")
        ];
        using var service = new KnowledgeGraphService(root.FullName, new MemoryKnowledgeGraphStore(), watch: false);
        await service.SetEnabledAsync(true, default);
        var snapshot = (await service.GetSnapshotAsync(default))!;
        var observations = new List<object>();
        var timings = new List<double>();
        var successes = 0;
        foreach (var (question, symbol, source) in cases)
        {
            var timer = Stopwatch.StartNew();
            var result = await service.QueryAsync(new("query", question), default);
            timer.Stop(); timings.Add(timer.Elapsed.TotalMilliseconds);
            var correct = result.Nodes.Any(n => n.Kind == "type" && n.Name == symbol && n.Sources.Any(s => s.Path == source));
            if (correct) successes++;
            var rawSource = await File.ReadAllTextAsync(Path.Combine(root.FullName, source));
            observations.Add(new { question, expectedSymbol = symbol, expectedSource = source, correct,
                graphCharacters = JsonSerializer.Serialize(result, KnowledgePresentation.Json).Length,
                owningFileCharacters = rawSource.Length, milliseconds = timer.Elapsed.TotalMilliseconds, result.Truncated });
        }
        var output = Environment.GetEnvironmentVariable("IRONPAW_KNOWLEDGE_EVALUATION_EVIDENCE") ?? TestContext.TestRunResultsDirectory!;
        Directory.CreateDirectory(output);
        var path = Path.Combine(output, "knowledge-retrieval-evaluation.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { schemaVersion = 1, source = root.FullName,
            snapshot.Generation, snapshot.CreatedAt, snapshot.Metrics, files = snapshot.Files.Length, nodes = snapshot.Nodes.Length,
            edges = snapshot.Edges.Length, diagnostics = snapshot.Diagnostics.Length, questions = cases.Length, successes,
            p95Milliseconds = timings.Order().ElementAt((int)Math.Ceiling(timings.Count * 0.95) - 1),
            qualification = "Offline source-location retrieval only. Owning-file characters are a reference measurement, not a controlled agent baseline. No provider token or task-quality savings established.", observations }, KnowledgePresentation.Json));
        TestContext.AddResultFile(path);
        Assert.AreEqual(20, successes, "Inspect knowledge-retrieval-evaluation.json for individual cases.");
    }
}
