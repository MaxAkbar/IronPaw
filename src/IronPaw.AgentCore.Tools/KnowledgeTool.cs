using System.Text.Json;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;

namespace IronPaw.AgentCore.Tools;

/// <summary>Read-only access to the host-bound workspace graph. Enabling/index configuration
/// is a host command, never model authority.</summary>
public sealed class KnowledgeTool : ITool
{
    private readonly IKnowledgeGraphService _service;
    private readonly string _operation;
    private readonly bool _refreshBeforeQuery;
    public KnowledgeTool(IKnowledgeGraphService service, string operation, bool refreshBeforeQuery = false)
    {
        if (operation is not ("status" or "query" or "explain" or "path" or "impact")) throw new ArgumentException("Unknown knowledge tool operation.");
        _service = service; _operation = operation; _refreshBeforeQuery = refreshBeforeQuery;
        var properties = new List<JsonSchemaBuilder.SchemaProperty>();
        if (operation == "query") properties.Add(new("query", "string", "Symbol name, node ID, or a question to match lexically.", true));
        if (operation is "explain" or "impact") properties.Add(new("node", "string", "Exact node ID, qualified symbol name, or unique name.", true));
        if (operation == "path")
        {
            properties.Add(new("from", "string", "Start node ID or unique symbol name.", true));
            properties.Add(new("to", "string", "End node ID or unique symbol name.", true));
        }
        if (operation != "status") properties.Add(new("depth", "integer", "Traversal depth from 0 to 8; default 2. Path search always uses at most 8 hops.", false));
        Descriptor = new("knowledge_" + operation, operation switch
        {
            "status" => "Shows whether this workspace's local code knowledge graph is enabled, fresh, or still building.",
            "query" => "Finds C# symbols and Markdown headings and returns a bounded source-cited neighborhood.",
            "explain" => "Explains a unique code/document node through its sources and adjacent relationships.",
            "path" => "Finds a source-backed relationship path between two unique nodes; arrows preserve direction.",
            _ => "Finds potential change impact through reverse static references and possible dispatch; not proof of runtime effects."
        }, JsonSchemaBuilder.BuildObjectSchema(properties), "group:knowledge");
    }
    public ToolDescriptor Descriptor { get; }
    public static IReadOnlyList<ITool> CreateAll(IKnowledgeGraphService service, bool refreshBeforeQuery = false) =>
        new[] { "status", "query", "explain", "path", "impact" }.Select(operation => (ITool)new KnowledgeTool(service, operation, refreshBeforeQuery)).ToArray();
    public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken ct)
    {
        try
        {
            if (_operation == "status") return ToolResult.Success(JsonSerializer.Serialize(await _service.GetStatusAsync(ct), KnowledgePresentation.Json), ContentTrust.Local);
            string? Text(string key)
            {
                if (!call.Arguments.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new ArgumentException("Missing required string argument: " + key);
                if (value.GetString()!.Length > 2000) throw new ArgumentException("Knowledge query arguments are limited to 2000 characters.");
                return value.GetString();
            }
            var depth = 2;
            if (call.Arguments.TryGetProperty("depth", out var number) && !number.TryGetInt32(out depth)) throw new ArgumentException("depth must be an integer.");
            var query = new KnowledgeQuery(_operation, _operation == "query" ? Text("query") : _operation is "explain" or "impact" ? Text("node") : null,
                _operation == "path" ? Text("from") : null, _operation == "path" ? Text("to") : null, depth);
            if (_refreshBeforeQuery) await _service.RefreshAsync(ct);
            var result = await _service.QueryAsync(query, ct);
            return ToolResult.Success(JsonSerializer.Serialize(result, KnowledgePresentation.Json), ContentTrust.Local,
                new Dictionary<string, object?> { ["generation"] = result.Status.Generation, ["truncated"] = result.Truncated });
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        { return ToolResult.Error("Knowledge graph: " + error.Message); }
    }
}
