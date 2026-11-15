using System.Text;
using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence.CSharpDb;

namespace IronPaw.Cli;

internal static class KnowledgeCommands
{
    public const string Help = "knowledge enable|disable|status|refresh|query <text>|explain <node>|path <from> <to>|impact <node>|export <new-directory> [--workspace <path>] [--state-root <path>]";
    public static async Task<int> ExecuteStandaloneAsync(string[] arguments, CancellationToken ct)
    {
        var values = new List<string>();
        var root = Directory.GetCurrentDirectory();
        var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IronPaw", "state");
        try
        {
            for (var i = 0; i < arguments.Length; i++)
                if (arguments[i] is "--workspace" or "--state-root")
                {
                    var option = arguments[i];
                    if (++i >= arguments.Length || string.IsNullOrWhiteSpace(arguments[i])) throw new ArgumentException(option + " requires a path.");
                    if (option == "--workspace") root = Path.GetFullPath(arguments[i]); else state = Path.GetFullPath(arguments[i]);
                }
                else values.Add(arguments[i]);
            if (!Directory.Exists(root)) throw new ArgumentException("Workspace directory does not exist.");
            using var service = new KnowledgeGraphService(root, new CSharpDbKnowledgeGraphStore(KnowledgePaths.DatabasePath(state, root)), watch: false);
            var status = await service.GetStatusAsync(ct);
            if (status.State == KnowledgeState.Stale && values.FirstOrDefault() is not ("disable" or "enable" or "refresh" or "help" or "--help"))
                await service.RefreshAsync(ct);
            return await ExecuteAsync(service, values.ToArray(), Console.Out, ct);
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or TimeoutException)
        { Console.Error.WriteLine("Knowledge graph: " + error.Message); return 2; }
    }
    public static async Task<int> ExecuteAsync(IKnowledgeGraphService service, string[] arguments, TextWriter output, CancellationToken ct)
    {
        if (arguments.Length == 0 || arguments[0] is "--help" or "help") { await output.WriteLineAsync(Help); return 0; }
        var operation = arguments[0];
        var expected = operation switch { "enable" or "disable" or "status" or "refresh" => 1, "query" or "explain" or "impact" or "export" => 2, "path" => 3, _ => -1 };
        if (arguments.Length != expected) throw new ArgumentException("Usage: " + Help);
        switch (operation)
        {
            case "enable": case "disable": await service.SetEnabledAsync(operation == "enable", ct); break;
            case "refresh": await service.RefreshAsync(ct); break;
            case "query": case "explain": case "impact": case "path":
                var result = await service.QueryAsync(new(operation, operation == "path" ? null : arguments[1],
                    operation == "path" ? arguments[1] : null, operation == "path" ? arguments[2] : null), ct);
                await output.WriteLineAsync(JsonSerializer.Serialize(result, KnowledgePresentation.Json));
                return result.Status.State == KnowledgeState.Disabled || result.Status.Generation is null ? 2 : 0;
            case "export":
                var snapshot = await service.GetSnapshotAsync(ct) ?? throw new InvalidOperationException("Enable and refresh the graph before exporting.");
                var directory = Path.GetFullPath(arguments[1]);
                Directory.CreateDirectory(directory);
                // CreateNew prevents overwriting user files, including an existing export.
                await using (var graph = new FileStream(Path.Combine(directory, "graph.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(graph, snapshot, KnowledgePresentation.Json, ct);
                await using (var report = new FileStream(Path.Combine(directory, "GRAPH_REPORT.md"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await using (var writer = new StreamWriter(report, new UTF8Encoding(false)))
                    await writer.WriteAsync(KnowledgePresentation.Report(snapshot).AsMemory(), ct);
                await output.WriteLineAsync("Exported graph.json and GRAPH_REPORT.md to " + directory);
                return 0;
        }
        await output.WriteLineAsync(JsonSerializer.Serialize(await service.GetStatusAsync(ct), KnowledgePresentation.Json));
        return 0;
    }
    public static string[] ParseInteractive(string command)
    {
        var words = new List<string>(); var word = new StringBuilder(); var quoted = false;
        foreach (var character in command.Trim())
        {
            if (character == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(character) && !quoted) { if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); } }
            else word.Append(character);
        }
        if (quoted) throw new ArgumentException("Unclosed double quote in knowledge command.");
        if (word.Length > 0) words.Add(word.ToString());
        return words.Skip(1).ToArray();
    }
}
