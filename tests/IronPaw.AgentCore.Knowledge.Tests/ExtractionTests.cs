using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;

namespace IronPaw.AgentCore.Knowledge.Tests;

[TestClass]
public sealed class ExtractionTests
{
    [TestMethod]
    public async Task BindsOverloadsExtensionMethodsPartialTypesAndInterfaceDispatchAcrossProjects()
    {
        using var fixture = new KnowledgeFixture();
        var snapshot = await fixture.SnapshotAsync();
        KnowledgeNode Node(string qualified) => snapshot.Nodes.Single(n => n.QualifiedName == qualified);
        var execute = Node("Application.Runner.Execute()");
        var contract = Node("Demo.IWorker.Run(int)");
        var implementation = Node("Demo.Worker.Run(int)");
        Assert.IsTrue(snapshot.Edges.Any(e => e.From == execute.Id && e.To == contract.Id && e.Kind == "calls" && e.Provenance == KnowledgeProvenance.Semantic));
        Assert.IsTrue(snapshot.Edges.Any(e => e.From == contract.Id && e.To == implementation.Id && e.Kind == "dispatches_to" && e.Provenance == KnowledgeProvenance.Inferred));
        Assert.IsFalse(snapshot.Edges.Any(e => e.From == contract.Id && e.To == Node("Demo.Worker.Run(string)").Id && e.Kind == "dispatches_to"));
        Assert.IsTrue(snapshot.Edges.Any(e => e.From == Node("Application.Runner.Extra()").Id && e.To == Node("Demo.Extensions.Twice(Demo.Worker)").Id && e.Kind == "calls"));
        Assert.AreEqual(2, Node("Demo.Worker").Sources.Length);
        Assert.IsTrue(snapshot.Nodes.Any(n => n.QualifiedName.StartsWith("Demo.Box<", StringComparison.Ordinal)));
        Assert.IsTrue(snapshot.Edges.All(e => snapshot.Files.Any(f => f.Path == e.Source.Path && f.Sha256 == e.Source.Sha256)));
    }
    [TestMethod]
    public async Task MarkdownResolvesExplicitLinksAndUniqueSymbolsAndReportsAmbiguity()
    {
        using var fixture = new KnowledgeFixture(); var snapshot = await fixture.SnapshotAsync();
        Assert.IsTrue(snapshot.Nodes.Any(n => n.Id == "file:guide.md#details-1"));
        Assert.IsFalse(snapshot.Nodes.Any(n => n.Name == "Not a heading"));
        Assert.IsTrue(snapshot.Edges.Any(e => e.To == "file:guide.md#details" && e.Kind == "documents"));
        Assert.IsTrue(snapshot.Edges.Any(e => e.From.StartsWith("file:README.md", StringComparison.Ordinal) &&
            e.To == snapshot.Nodes.Single(n => n.QualifiedName == "Demo.IWorker").Id && e.Kind == "references"));
        Assert.IsTrue(snapshot.Diagnostics.Any(d => d.Message.Contains("ambiguous symbol 'Run'", StringComparison.Ordinal)));
    }
    [TestMethod]
    public async Task CachedRefreshEqualsFreshBuildAfterRenameDeletionAndProjectReferenceChange()
    {
        using var fixture = new KnowledgeFixture(); var extractor = new CSharpKnowledgeExtractor();
        var first = await extractor.ExtractAsync(await fixture.ContextAsync(), null, default);
        fixture.Write("Lib/Worker.cs", File.ReadAllText(Path.Combine(fixture.Root, "Lib/Worker.cs")).Replace("Help", "Assist", StringComparison.Ordinal));
        File.Move(Path.Combine(fixture.Root, "Lib/Worker.Partial.cs"), Path.Combine(fixture.Root, "Lib/Moved.cs"));
        File.Delete(Path.Combine(fixture.Root, "guide.md"));
        fixture.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        var context = await fixture.ContextAsync();
        var incremental = await extractor.ExtractAsync(context, null, default);
        var fresh = await new CSharpKnowledgeExtractor().ExtractAsync(context, null, default);
        Assert.IsTrue(incremental.ReusedSyntaxTrees > 0);
        CollectionAssert.AreEqual(fresh.Nodes.Select(n => n.Id).ToArray(), incremental.Nodes.Select(n => n.Id).ToArray());
        CollectionAssert.AreEqual(fresh.Edges.ToArray(), incremental.Edges.ToArray());
        Assert.IsFalse(incremental.Nodes.Any(n => n.Name == "Help"));
        Assert.IsFalse(incremental.Edges.Any(e => e.Source.Path == "guide.md"));
        Assert.IsTrue(first.Nodes.Single(n => n.QualifiedName == "Demo.Worker").Id == incremental.Nodes.Single(n => n.QualifiedName == "Demo.Worker").Id);
    }
    [TestMethod]
    public async Task MalformedAndConditionalSourceProducesPartialCoverageWithoutExecutingBuildTargets()
    {
        using var fixture = new KnowledgeFixture();
        fixture.Write("Broken.cs", "public class Broken { public void M( }");
        fixture.Write("Conditional.csproj", "<Project><PropertyGroup Condition=\"'$(Platform)' == 'x64'\"><DefineConstants>FEATURE</DefineConstants></PropertyGroup><Target Name=\"BeforeBuild\"><Exec Command=\"write-sentinel\" /></Target></Project>");
        var graph = await fixture.SnapshotAsync();
        Assert.IsTrue(graph.Diagnostics.Any(d => d.Path == "Broken.cs"));
        Assert.IsTrue(graph.Diagnostics.Any(d => d.Message.Contains("not executed", StringComparison.Ordinal)));
        Assert.IsTrue(graph.Nodes.Any(n => n.Name == "Broken"));
        Assert.IsFalse(File.Exists(Path.Combine(fixture.Root, "sentinel")));
    }
    [TestMethod]
    public async Task ExcludedCompileItemsAreNotIncorrectlyBoundIntoTheirOriginalProject()
    {
        using var fixture = new KnowledgeFixture(false);
        fixture.Write("Sample.csproj", "<Project><ItemGroup><Compile Remove=\"Skipped/**/*.cs\" /></ItemGroup></Project>");
        fixture.Write("Main.cs", "public class Main { }"); fixture.Write("Skipped/Other.cs", "public class Other { }");
        var graph = await fixture.SnapshotAsync();
        Assert.AreEqual("<loose-files>", graph.Nodes.Single(n => n.Name == "Other").Project);
        Assert.AreEqual("Sample.csproj", graph.Nodes.Single(n => n.Name == "Main").Project);
    }
}
