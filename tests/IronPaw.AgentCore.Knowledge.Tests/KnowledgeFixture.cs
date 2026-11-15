using System.Collections.Immutable;
using System.Text;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;

namespace IronPaw.AgentCore.Knowledge.Tests;

internal sealed class KnowledgeFixture : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("IronPaw-knowledge-").FullName;
    public KnowledgeFixture(bool example = true)
    {
        if (!example) return;
        Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
        Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup><Target Name=\"BeforeBuild\"><Exec Command=\"this-must-never-run\" /></Target></Project>");
        Write("Lib/Worker.cs", """
            namespace Demo;
            public interface IWorker { string Run(int value); }
            public partial class Worker : IWorker
            {
                public string Run(int value) => Help(value);
                public string Run(string value) => value;
                private string Help(int value) => value.ToString();
            }
            public static class Extensions { public static int Twice(this Worker worker) => worker.Count * 2; }
            public class Box<T> { public T? Value { get; set; } }
            """);
        Write("Lib/Worker.Partial.cs", "namespace Demo; public partial class Worker { public int Count { get; set; } }");
        Write("App/Runner.cs", """
            using Demo;
            namespace Application;
            public class Runner(IWorker worker)
            {
                public string Execute() => worker.Run(3);
                public int Extra() => new Worker().Twice();
            }
            """);
        Write("README.md", """
            # Workers
            `IWorker` and `Worker` process work. `Run` is ambiguous.
            [Implementation](Lib/Worker.cs)
            [Details](guide.md#details)
            ```csharp
            # Not a heading
            `Box`
            ```
            """);
        Write("guide.md", "# Details\n`Application.Runner.Execute()` calls `IWorker`.\n# Details\n");
    }
    public void Write(string relative, string text)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
    public async Task<KnowledgeExtractionContext> ContextAsync()
    {
        var input = await new WorkspaceKnowledgeReader(Root).ReadAsync(CancellationToken.None);
        return new(KnowledgePaths.WorkspaceId(Root), input.Files);
    }
    public async Task<KnowledgeSnapshot> SnapshotAsync()
    {
        using var service = new KnowledgeGraphService(Root, new MemoryKnowledgeGraphStore(), watch: false);
        await service.SetEnabledAsync(true, CancellationToken.None);
        return (await service.GetSnapshotAsync(CancellationToken.None))!;
    }
    public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
}
