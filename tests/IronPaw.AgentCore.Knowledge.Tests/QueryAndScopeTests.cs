using System.Diagnostics;
using System.Collections.Immutable;
using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Tools;

namespace IronPaw.AgentCore.Knowledge.Tests;

[TestClass]
public sealed class QueryAndScopeTests
{
    [TestMethod]
    public async Task QueriesRefuseAmbiguityTracePathsAndReturnPotentialImpactWithBoundedEvidence()
    {
        using var fixture = new KnowledgeFixture(); var graph = await fixture.SnapshotAsync();
        var queries = new KnowledgeQueries(graph);
        var status = new KnowledgeStatus(KnowledgeState.Ready, graph.WorkspaceId, graph.Generation, graph.CreatedAt, graph.Files.Length, graph.Nodes.Length, graph.Edges.Length);
        var ambiguous = queries.Execute(new("explain", "Run"), status, default);
        Assert.AreEqual(3, ambiguous.Candidates.Length); Assert.IsEmpty(ambiguous.Nodes);
        var path = queries.Execute(new("path", From: "Application.Runner.Execute()", To: "Demo.Worker.Run(int)"), status, default);
        Assert.IsTrue(path.Nodes.Length >= 2); Assert.IsTrue(path.Edges.Any(e => e.Kind == "dispatches_to"));
        var impact = queries.Execute(new("impact", "Demo.Worker.Run(int)", Depth: 4), status, default);
        Assert.IsTrue(impact.Nodes.Any(n => n.QualifiedName == "Application.Runner.Execute()"));
        StringAssert.Contains(impact.Message!, "Potential impact");
        var limited = queries.Execute(new("query", "Worker", MaxNodes: 2, MaxEdges: 1, MaxChars: 1500), status, default);
        Assert.IsTrue(limited.Truncated); Assert.IsLessThanOrEqualTo(2, limited.Nodes.Length);
        Assert.IsLessThanOrEqualTo(1500, JsonSerializer.Serialize(limited, KnowledgePresentation.Json).Length);
        Assert.IsTrue(limited.Edges.All(e => limited.Nodes.Any(n => n.Id == e.From) && limited.Nodes.Any(n => n.Id == e.To)));
        Assert.Throws<ArgumentException>(() => queries.Execute(new("query", "anything", Depth: 9), status, default));
        var mentioned = queries.Execute(new("query", "Where does Worker process work?"), status, default);
        Assert.AreEqual("Worker", mentioned.Nodes[0].Name);
    }
    [TestMethod]
    public async Task ScopedIndexCannotRevealHiddenNodesSourcesOrIntermediatePaths()
    {
        using var fixture = new KnowledgeFixture(false);
        fixture.Write("visible/Allowed.cs", "public class Allowed { public void Run() { } }");
        fixture.Write("hidden/Secret.cs", "public class Secret { public string Credential = \"hidden-sentinel\"; }");
        fixture.Write("visible/README.md", "# Visible\n[Hidden](../hidden/Secret.cs)\n");
        using var service = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore(), readPaths: ["visible"], watch: false);
        await service.SetEnabledAsync(true, default);
        var graph = (await service.GetSnapshotAsync(default))!;
        Assert.IsTrue(graph.Files.All(f => f.Path.StartsWith("visible/", StringComparison.Ordinal)));
        Assert.IsFalse(graph.Nodes.Any(n => n.Name == "Secret"));
        var result = await service.QueryAsync(new("path", From: "Allowed", To: "Secret"), default);
        Assert.IsEmpty(result.Nodes);
        var json = JsonSerializer.Serialize(graph);
        Assert.IsFalse(json.Contains("hidden-sentinel", StringComparison.Ordinal));
        Assert.IsTrue(graph.Edges.All(e => graph.Nodes.Any(n => n.Id == e.From) && graph.Nodes.Any(n => n.Id == e.To)));
    }
    [TestMethod]
    public async Task GitInventoryHonorsLocalExcludesAndDefaultGeneratedDirectories()
    {
        using var fixture = new KnowledgeFixture(false);
        var start = new ProcessStartInfo("git") { WorkingDirectory = fixture.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("init"); start.ArgumentList.Add("--quiet");
        using (var process = Process.Start(start)!) { await process.WaitForExitAsync(); Assert.AreEqual(0, process.ExitCode); }
        fixture.Write(".git/info/exclude", "local-plan.md\n");
        fixture.Write("local-plan.md", "# Private planning sentinel"); fixture.Write("bin/Generated.cs", "class Generated { }");
        fixture.Write("Visible.cs", "class Visible { }"); fixture.Write(".gitignore", "ignored/\n"); fixture.Write("ignored/Hidden.cs", "class Hidden { }");
        var input = await new WorkspaceKnowledgeReader(fixture.Root).ReadAsync(default);
        Assert.AreEqual("Visible.cs", Assert.ContainsSingle(input.Files).Path);
        Assert.Throws<InvalidOperationException>(() => KnowledgePaths.Resolve(fixture.Root, "../outside.cs"));
        Assert.Throws<ArgumentException>(() => KnowledgePaths.Relative("C:/outside.cs"));
    }
    [TestMethod]
    public async Task KnowledgeToolsAreLocalReadOnlyAndRespectProfilesAndInheritedDenials()
    {
        using var fixture = new KnowledgeFixture();
        using var service = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore(), watch: false);
        await service.SetEnabledAsync(true, default);
        var tools = KnowledgeTool.CreateAll(service);
        Assert.AreEqual(5, ToolPolicyEvaluator.Apply(tools, new(ToolProfile.Coding)).Count);
        Assert.IsEmpty(ToolPolicyEvaluator.Apply(tools, new(ToolProfile.Web)));
        Assert.IsEmpty(ToolPolicyEvaluator.Apply(tools, new(ToolProfile.Minimal)));
        Assert.IsEmpty(ToolPolicyEvaluator.Apply(tools, new(ToolProfile.Full, InheritedPolicy: new(ToolProfile.Coding, DenyList: tools.Select(t => t.Descriptor.Name).ToArray()))));
        var tool = tools.Single(t => t.Descriptor.Name == "knowledge_query");
        var result = await tool.ExecuteAsync(new("call", tool.Descriptor.Name, JsonSerializer.SerializeToElement(new { query = "IWorker" })),
            new(RunId.New(), new("test"), "local", "local", CallerIdentity.LocalOwner()), default);
        Assert.IsFalse(result.IsError); Assert.AreEqual(ContentTrust.Local, result.Trust);
        var invalid = await tool.ExecuteAsync(new("call", tool.Descriptor.Name, JsonSerializer.SerializeToElement(new { query = "x", depth = "invalid" })),
            new(RunId.New(), new("test"), "local", "local", CallerIdentity.LocalOwner()), default);
        Assert.IsTrue(invalid.IsError);
    }
    [TestMethod]
    public async Task LouvainCommunitiesAreDeterministicAndGiveEveryNodeOneGroup()
    {
        using var fixture = new KnowledgeFixture(); var graph = await fixture.SnapshotAsync();
        var forward = KnowledgeCommunities.Calculate(graph.Nodes, graph.Edges, default);
        var reverse = KnowledgeCommunities.Calculate(graph.Nodes.Reverse().ToImmutableArray(), graph.Edges.Reverse().ToImmutableArray(), default);
        CollectionAssert.AreEqual(forward.Nodes.ToArray(), reverse.Nodes.ToArray());
        Assert.AreEqual(graph.Nodes.Length, forward.Communities.Sum(c => c.Nodes));
        Assert.IsTrue(forward.Nodes.All(n => n.Community.Length > 0));
    }

    [TestMethod]
    public async Task ScopedRegistryRejectsBroaderIndexesEvenIfAHostAccidentallySuppliesOne()
    {
        using var fixture = new KnowledgeFixture(false);
        fixture.Write("visible/Allowed.cs", "public class Allowed { }");
        fixture.Write("hidden/Hidden.cs", "public class Hidden { }");
        using var broad = new KnowledgeGraphService(fixture.Root, new MemoryKnowledgeGraphStore(), watch: false);
        await broad.SetEnabledAsync(true, default);
        var workspace = new TaskWorkspace("graph", "fingerprint", "task", "attempt", "commit", fixture.Root, fixture.Root);
        var registry = ScopedTaskToolRegistry.Create(workspace, new() { ReadPaths = ["visible"] }, broad);
        var tool = registry.ResolveTools(new(ToolProfile.Coding)).Single(t => t.Descriptor.Name == "knowledge_query");
        var result = await tool.ExecuteAsync(new("query", "knowledge_query", JsonSerializer.SerializeToElement(new { query = "Hidden" })),
            new(RunId.New(), new("scope"), "local", "local", CallerIdentity.LocalOwner()), default);
        Assert.IsTrue(result.IsError);
        Assert.Contains("outside the task read scope", result.Content);
        using var parent = new KnowledgeFixture(false);
        using var foreign = new KnowledgeGraphService(parent.Root, new MemoryKnowledgeGraphStore(), watch: false);
        var wrong = ScopedTaskToolRegistry.Create(workspace, new() { ReadPaths = ["visible"] }, foreign)
            .ResolveTools(new(ToolProfile.Coding)).Single(t => t.Descriptor.Name == "knowledge_status");
        var denied = await wrong.ExecuteAsync(new("status", "knowledge_status", JsonSerializer.SerializeToElement(new { })),
            new(RunId.New(), new("scope"), "local", "local", CallerIdentity.LocalOwner()), default);
        Assert.IsTrue(denied.IsError);
    }
}
