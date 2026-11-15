using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>Projects committed workflow receipts into a conversation graph. It never
/// imports the prompt's InitialTranscript, executes recovered calls, or infers facts from prose.</summary>
public static class SessionKnowledgeBuilder
{
    public const string Version = "session-receipts-1";
    public const int MaxRuns = 200;
    public const int MaxMessages = 2000;
    public const int ExcerptChars = 4096;
    internal sealed record Item(string Id, string Kind, string Label, string Content, KnowledgeReference Reference,
        string? ToolName = null, bool OmitRetrievalBody = false);
    internal sealed record Link(string From, string To, string Kind, string Source, string Reason);

    public static bool Allows(KnowledgeSessionScope scope, WorkflowCheckpoint run) =>
        run.Request.SessionKey.Value == scope.SessionId && run.Request.Caller.Id == scope.CallerId &&
        run.Request.Caller.IsOwner == scope.CallerIsOwner;

    public static KnowledgeSnapshot Build(KnowledgeSessionScope scope, IReadOnlyList<WorkflowCheckpoint> runs,
        KnowledgeSnapshot? code, string generation, CancellationToken ct)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var (items, links, diagnostics) = ReadItems(scope, runs, ct);
        var nodes = new Dictionary<string, KnowledgeNode>(StringComparer.Ordinal);
        var edges = new Dictionary<string, KnowledgeEdge>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var text = item.OmitRetrievalBody ? "Retrieval output omitted from indexing to avoid recursively indexing graph answers." : item.Content;
            nodes[item.Id] = new(item.Id, item.Kind, item.Label, item.Label, item.Reference.RunId,
                item.Reference.Role?.ToString() ?? "Run metadata", [Source(item)])
            { Text = text[..Math.Min(text.Length, ExcerptChars)], TextTruncated = text.Length > ExcerptChars || item.OmitRetrievalBody };
        }
        foreach (var link in links)
            if (nodes.ContainsKey(link.From) && nodes.ContainsKey(link.To) && nodes.TryGetValue(link.Source, out var owner))
                CSharpKnowledgeExtractor.PutEdge(edges, link.From, link.To, link.Kind, KnowledgeProvenance.Syntax, owner.Sources[0], link.Reason);

        if (code is not null)
        {
            var aliases = new Dictionary<string, List<KnowledgeNode>>(StringComparer.Ordinal);
            foreach (var node in code.Nodes.Where(n => n.Kind is "type" or "member" or "namespace"))
                foreach (var alias in new[] { node.Name, node.QualifiedName, node.QualifiedName.Split('(')[0] }.Distinct())
                {
                    if (!aliases.TryGetValue(alias, out var values)) aliases[alias] = values = [];
                    values.Add(node);
                }
            var files = code.Nodes.Where(n => n.Kind == "file").ToDictionary(n => n.QualifiedName,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in items.Where(i => !i.OmitRetrievalBody && i.Kind is "message" or "tool-call" or "tool-result"))
            {
                ct.ThrowIfCancellationRequested();
                var content = item.Content[..Math.Min(item.Content.Length, ExcerptChars)];
                foreach (Match mention in Regex.Matches(content, @"`([^`\r\n]+)`", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                {
                    var reference = mention.Groups[1].Value;
                    if (!aliases.TryGetValue(reference, out var candidates)) continue;
                    var unique = candidates.DistinctBy(n => n.Id).ToArray();
                    if (unique.Length == 1)
                    {
                        var target = unique[0]; nodes.TryAdd(target.Id, target);
                        CSharpKnowledgeExtractor.PutEdge(edges, item.Id, target.Id, "mentions", KnowledgeProvenance.Semantic, Source(item),
                            "Explicit code span uniquely identifies a symbol; this does not establish that the statement about it is true.");
                    }
                    else if (diagnostics.Count < 100) diagnostics.Add(new("", "Ambiguous code mention in " + item.Id + ": " + reference));
                }
                if (item.Kind == "tool-call")
                    try
                    {
                        using var json = JsonDocument.Parse(item.Content);
                        if (json.RootElement.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
                            files.TryGetValue(path.GetString()!.Replace('\\', '/'), out var target))
                        {
                            nodes.TryAdd(target.Id, target);
                            CSharpKnowledgeExtractor.PutEdge(edges, item.Id, target.Id, "targets", KnowledgeProvenance.Syntax, Source(item),
                                "The recorded call names this file. Its receipt, not the call alone, establishes the reported outcome.");
                        }
                    }
                    catch (JsonException) { }
            }
        }
        else diagnostics.Add(new("", "Code links are unavailable until this workspace has a completed code graph."));
        diagnostics.Add(new("", "User messages, assistant statements and tool receipts retain their roles. No prose has been promoted into confirmed facts or inferred decisions."));
        diagnostics.Add(new("", "Only committed workflow records in this workspace/session/caller are indexed. Transcript-only legacy history and uncommitted streaming text are not imported."));
        var clustered = KnowledgeCommunities.Calculate(nodes.Values.ToImmutableArray(), edges.Values.ToImmutableArray(), ct);
        return new(1, Version, scope.WorkspaceId, generation, DateTimeOffset.UtcNow,
            nodes.Values.SelectMany(n => n.Sources).Where(s => s.Reference is null).Select(s => new KnowledgeFile(s.Path, s.Sha256)).Distinct().ToImmutableArray(),
            clustered.Nodes, edges.Values.OrderBy(e => e.Id, StringComparer.Ordinal).ToImmutableArray(), diagnostics.ToImmutableArray(), clustered.Communities,
            new(timer.ElapsedMilliseconds, GC.GetTotalMemory(false), 0)) { SessionScope = scope };
    }

    internal static (List<Item> Items, List<Link> Links, List<KnowledgeDiagnostic> Diagnostics) ReadItems(
        KnowledgeSessionScope scope, IReadOnlyList<WorkflowCheckpoint> candidates, CancellationToken ct)
    {
        var selected = candidates.Where(run => Allows(scope, run)).OrderByDescending(r => r.UpdatedAt).ThenBy(r => r.RunId, StringComparer.Ordinal).ToArray();
        var runs = selected.Take(MaxRuns).ToArray();
        var items = new List<Item>(); var links = new List<Link>(); var diagnostics = new List<KnowledgeDiagnostic>();
        var session = "session:" + KnowledgePaths.SessionId(scope);
        var sessionContent = $"Session: {scope.SessionId}\nWorkspace: {scope.WorkspaceId}\nCaller: {scope.CallerId}\nOnly this session's committed workflow receipts are included.";
        items.Add(new(session, "session", "Session " + scope.SessionId, sessionContent, new("session", session, "", scope.SessionId)));
        if (selected.Length > MaxRuns) diagnostics.Add(new("", $"Only the latest {MaxRuns} runs are indexed."));
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            var root = "run:" + Uri.EscapeDataString(run.RunId);
            var content = $"Run {run.RunId}\nStatus: {run.Status}\nControl: {run.Control}\nStarted: {run.CreatedAt:O}\nUpdated: {run.UpdatedAt:O}\nProvider: {run.Request.Provider}\nModel: {run.Request.Model}\nExecution status is not independent artifact verification.";
            Add(new(root, "run", $"Run {run.RunId} · {run.Status}", content, new("run", root, run.RunId, scope.SessionId, RecordedAt: run.UpdatedAt, Revision: run.Revision)));
            Link(session, root, "contains", root, "Run belongs to the selected session and caller.");
            var prompt = root + ":user";
            Add(new(prompt, "message", "User: " + Title(run.Request.UserInput), run.Request.UserInput,
                new("user", prompt, run.RunId, scope.SessionId, ChatRole.User, run.CreatedAt)));
            Link(root, prompt, "contains", prompt, "Accepted user request for this run.");
            var previous = prompt;
            var claimed = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < (run.ModelCalls?.Count ?? 0); index++)
            {
                var call = run.ModelCalls![index];
                if (call.Response is null) continue; // Partial/retried responses are not asserted to be complete.
                var assistant = string.Concat(call.Response.Where(delta => delta.Kind == "text").Select(delta => delta.Text));
                if (!string.IsNullOrWhiteSpace(assistant))
                {
                    var id = root + ":model:" + index + ":assistant";
                    Add(new(id, "message", "Assistant: " + Title(assistant), assistant,
                        new("assistant", id, run.RunId, scope.SessionId, ChatRole.Assistant, call.RecordedAt)));
                    Link(root, id, "contains", id, "Committed model response; an assistant statement, not a confirmed fact.");
                    Link(previous, id, "next", id, "Recorded response order within this run."); previous = id;
                }
                for (var delta = 0; delta < call.Response.Count; delta++)
                    if (call.Response[delta] is { Kind: "tool", ToolCall: { } tool })
                    {
                        var id = root + ":model:" + index + ":call:" + delta;
                        Add(new(id, "tool-call", "Tool call: " + tool.ToolName, tool.Arguments.GetRawText(),
                            new("model-tool-call", id, run.RunId, scope.SessionId, ChatRole.Assistant, call.RecordedAt), tool.ToolName));
                        Link(root, id, "contains", id, "A committed request to invoke a tool; not evidence it succeeded.");
                        Link(previous, id, "requests", id, "The response requests this tool call.");
                        var execution = (run.ToolExecutions ?? []).FirstOrDefault(e => !claimed.Contains(e.ExecutionId) &&
                            e.Call.ToolCallId == tool.ToolCallId && e.Call.ToolName == tool.ToolName && JsonElement.DeepEquals(e.Call.Arguments, tool.Arguments));
                        if (execution is not null) { claimed.Add(execution.ExecutionId); Result(execution, id); }
                    }
            }
            foreach (var execution in run.ToolExecutions ?? [])
                if (!claimed.Contains(execution.ExecutionId))
                {
                    var id = root + ":execution:" + Uri.EscapeDataString(execution.ExecutionId) + ":call";
                    Add(new(id, "tool-call", "Tool call: " + execution.Call.ToolName, execution.Call.Arguments.GetRawText(),
                        new("execution-call", id, run.RunId, scope.SessionId, ChatRole.Assistant), execution.Call.ToolName));
                    Link(root, id, "contains", id, "Host-recorded tool request."); Result(execution, id);
                }
            foreach (var request in run.HumanRequests ?? [])
            {
                var id = root + ":human:" + Uri.EscapeDataString(request.RequestId);
                Add(new(id, "human-request", request.Kind + ": " + Title(request.Prompt), request.Prompt,
                    new("human-request", id, run.RunId, scope.SessionId, ChatRole.Assistant, request.CreatedAt)));
                Link(root, id, "contains", id, "Recorded request for human input or approval.");
                if (request.Response is { } response)
                {
                    var reply = id + ":response";
                    var answer = response.Answer ?? (response.Approved switch { true => "Approved the specified tool operation.", false => "Denied the specified tool operation.", _ => "No response value was recorded." });
                    Add(new(reply, response.Approved.HasValue ? "approval" : "message", "User response: " + Title(answer), answer,
                        new("human-response", reply, run.RunId, scope.SessionId, ChatRole.User, response.RespondedAt)));
                    Link(reply, id, "answers", reply, "The human response applies to this specific recorded request.");
                }
            }
            if (run.Result?.FinalAssistantMessage is { Length: > 0 } summary && !items.Any(item => item.Reference.RunId == run.RunId && item.Content == summary))
            {
                var id = root + ":summary";
                Add(new(id, "run-summary", "Run summary: " + Title(summary), summary, new("summary", id, run.RunId, scope.SessionId, ChatRole.Assistant)));
                Link(root, id, "contains", id, "Recorded final summary; inspect its evidence before treating claims as established.");
            }
            void Result(WorkflowToolExecution execution, string callId)
            {
                if (execution.Result is not { } result) return;
                var id = root + ":execution:" + Uri.EscapeDataString(execution.ExecutionId) + ":result";
                var retrieval = execution.Call.ToolName.StartsWith("session_knowledge_", StringComparison.Ordinal) || execution.Call.ToolName.StartsWith("knowledge_", StringComparison.Ordinal);
                Add(new(id, "tool-result", $"Tool result: {execution.Call.ToolName} · {(result.IsError ? "reported error" : "reported success")}", result.Content,
                    new("tool-result", id, run.RunId, scope.SessionId, ChatRole.Tool, execution.RecordedAt), execution.Call.ToolName, retrieval));
                Link(callId, id, "returned", id, "Durable tool receipt. A tool's success flag is not independent verification.");
            }
        }
        return (items, links, diagnostics);
        void Add(Item item)
        {
            if (items.Count >= MaxMessages) { if (!diagnostics.Any(d => d.Message.StartsWith("Message limit", StringComparison.Ordinal))) diagnostics.Add(new("", $"Message limit reached ({MaxMessages}); narrow the session or export the original run records.")); return; }
            items.Add(item);
        }
        void Link(string from, string to, string kind, string source, string reason) => links.Add(new(from, to, kind, source, reason));
    }
    internal static KnowledgeSource Source(Item item) => new("", 0, 0, 0, KnowledgePaths.Digest(item.Content)) { Reference = item.Reference };
    private static string Title(string text) => text.Replace('\r', ' ').Replace('\n', ' ')[..Math.Min(text.Length, 100)];
}
