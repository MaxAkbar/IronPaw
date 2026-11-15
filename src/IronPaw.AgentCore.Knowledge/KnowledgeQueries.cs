using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>An immutable, generation-bound in-memory adjacency index. No recursive SQL or model calls.</summary>
public sealed class KnowledgeQueries
{
    private readonly KnowledgeSnapshot _snapshot;
    private readonly Dictionary<string, KnowledgeNode> _nodes;
    private readonly Dictionary<string, KnowledgeEdge[]> _outgoing;
    private readonly Dictionary<string, KnowledgeEdge[]> _incoming;
    private readonly (KnowledgeNode Node, HashSet<string> Words)[] _search;
    public KnowledgeQueries(KnowledgeSnapshot snapshot)
    {
        _snapshot = snapshot;
        _nodes = snapshot.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        _outgoing = snapshot.Edges.GroupBy(e => e.From).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        _incoming = snapshot.Edges.GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        _search = snapshot.Nodes.Select(node => (node, Tokens(node.QualifiedName + " " + node.Name + " " + node.Text).ToHashSet(StringComparer.OrdinalIgnoreCase))).ToArray();
    }
    public KnowledgeResult Execute(KnowledgeQuery query, KnowledgeStatus status, CancellationToken ct)
    {
        if (query.Depth is < 0 or > 8 || query.MaxNodes is < 1 or > 200 || query.MaxEdges is < 0 or > 500 || query.MaxChars is < 256 or > 50_000)
            throw new ArgumentException("Depth must be 0–8, nodes 1–200, edges 0–500 and output characters 256–50000.");
        var selected = new List<string>();
        var selectedEdges = new List<KnowledgeEdge>();
        var truncated = false;
        var candidates = ImmutableArray<KnowledgeNode>.Empty;
        string? message = null;
        string? Resolve(string? text)
        {
            var matches = Exact(text ?? "");
            if (matches.Length == 1) return matches[0].Id;
            candidates = matches.Take(query.MaxNodes).ToImmutableArray();
            truncated = matches.Length > query.MaxNodes;
            message = matches.Length == 0 ? "No exact symbol match. Use knowledge_query to find a node ID." : "Ambiguous reference: select a candidate node ID.";
            return null;
        }
        switch (query.Operation)
        {
            case "query":
                var exact = Exact(query.Text ?? "");
                if (exact.Length > 1)
                {
                    candidates = exact.Take(query.MaxNodes).ToImmutableArray(); truncated = exact.Length > query.MaxNodes;
                    message = "Ambiguous reference: select a candidate node ID.";
                    break;
                }
                var seeds = exact.Length == 1 ? [exact[0].Id] : Rank(query.Text ?? "", ct).Take(Math.Min(8, query.MaxNodes)).Select(n => n.Id).ToArray();
                Expand(seeds, query.Depth, false);
                if (selected.Count == 0) message = "No matching symbols or documents.";
                break;
            case "explain":
                if (Resolve(query.Text) is { } explained) Expand([explained], Math.Min(1, query.Depth), false);
                break;
            case "impact":
                if (Resolve(query.Text) is { } impacted)
                {
                    Expand([impacted], query.Depth, true);
                    message = "Potential impact through static references and possible dispatch; this is not proof of runtime effects.";
                }
                break;
            case "path":
                var start = Resolve(query.From);
                var end = start is null ? null : Resolve(query.To);
                if (start is not null && end is not null) Path(start, end);
                break;
            default: throw new ArgumentException("Unknown knowledge query operation.");
        }
        // Complete the induced subgraph without losing edge direction or call-site evidence.
        var selectedSet = selected.ToHashSet(StringComparer.Ordinal);
        if (query.Operation != "path")
            foreach (var edge in selected.SelectMany(id => _outgoing.GetValueOrDefault(id) ?? []))
                if (selectedSet.Contains(edge.To))
                {
                    if (selectedEdges.Count >= query.MaxEdges) { truncated = true; break; }
                    selectedEdges.Add(edge);
                }
        return KnowledgePresentation.Bound(new(status, selected.Select(id => _nodes[id]).ToImmutableArray(),
            selectedEdges.ToImmutableArray(), candidates, truncated, message), query.MaxChars);

        void Expand(string[] seeds, int depth, bool reverseOnly)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(string Node, int Depth)>();
            foreach (var seed in seeds) if (seen.Add(seed)) queue.Enqueue((seed, 0));
            while (queue.TryDequeue(out var entry))
            {
                ct.ThrowIfCancellationRequested();
                if (selected.Count >= query.MaxNodes) { truncated = true; break; }
                selected.Add(entry.Node);
                if (entry.Depth >= depth) continue;
                var adjacent = reverseOnly
                    ? (_incoming.GetValueOrDefault(entry.Node) ?? []).Where(e => e.Kind is "calls" or "references" or "inherits" or "implements" or "dispatches_to" or "documents")
                    : (_incoming.GetValueOrDefault(entry.Node) ?? []).Concat(_outgoing.GetValueOrDefault(entry.Node) ?? []);
                foreach (var edge in adjacent)
                {
                    var next = edge.From == entry.Node ? edge.To : edge.From;
                    if (seen.Add(next)) queue.Enqueue((next, entry.Depth + 1));
                    // Queue growth is bounded even for a very highly connected hub.
                    if (seen.Count >= query.MaxNodes + 1) { truncated = true; break; }
                }
            }
        }
        void Path(string start, string end)
        {
            var queue = new Queue<(string Node, int Depth)>(); queue.Enqueue((start, 0));
            var previous = new Dictionary<string, (string Parent, KnowledgeEdge Edge)>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal) { start };
            while (queue.TryDequeue(out var item) && !seen.Contains(end))
            {
                ct.ThrowIfCancellationRequested();
                if (item.Depth >= 8) continue;
                foreach (var edge in (_outgoing.GetValueOrDefault(item.Node) ?? []).Concat(_incoming.GetValueOrDefault(item.Node) ?? [])
                    .OrderBy(e => e.Kind == "calls" ? 0 : e.Kind == "dispatches_to" ? 1 : e.Kind == "references" ? 2 : 3)
                    .ThenBy(e => e.Id, StringComparer.Ordinal))
                {
                    var next = edge.From == item.Node ? edge.To : edge.From;
                    if (!seen.Add(next)) continue;
                    previous[next] = (item.Node, edge); queue.Enqueue((next, item.Depth + 1));
                    if (seen.Count >= 50_000) { truncated = true; break; }
                }
                if (truncated) break;
            }
            if (!seen.Contains(end)) { message = "No connection found within eight hops and the search limit."; return; }
            var current = end; selected.Add(current);
            while (current != start)
            { var step = previous[current]; selectedEdges.Add(step.Edge); current = step.Parent; selected.Add(current); }
            selected.Reverse(); selectedEdges.Reverse();
            if (selected.Count > query.MaxNodes || selectedEdges.Count > query.MaxEdges)
            { selected.Clear(); selectedEdges.Clear(); truncated = true; message = "The path exceeds the requested output limits."; }
            else message = "Shortest relationship path (traversable in either direction); arrows preserve the source relationship direction.";
        }
    }
    private KnowledgeNode[] Exact(string text)
    {
        if (_nodes.TryGetValue(text, out var idMatch)) return [idMatch];
        var qualified = _snapshot.Nodes.Where(n => n.QualifiedName.Equals(text, StringComparison.Ordinal)).ToArray();
        return qualified.Length > 0 ? qualified : _snapshot.Nodes.Where(n => n.Name.Equals(text, StringComparison.Ordinal)).ToArray();
    }
    private IEnumerable<KnowledgeNode> Rank(string query, CancellationToken ct)
    {
        var terms = Tokens(query).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length == 0) return [];
        var mentions = Regex.Matches(query, @"[\p{L}_][\p{L}\p{N}_]*").Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        var scored = new List<(KnowledgeNode Node, double Score)>();
        foreach (var (node, words) in _search)
        {
            ct.ThrowIfCancellationRequested();
            var score = terms.Sum(term => words.Contains(term) ? 4 : node.QualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            if (mentions.Contains(node.Name)) score += 100;
            if (score > 0) scored.Add((node, score + (node.Kind is "type" or "member" ? 0.5 : 0)));
        }
        return scored.OrderByDescending(x => x.Score).ThenBy(x => x.Node.Id, StringComparer.Ordinal).Select(x => x.Node);
    }
    private static IEnumerable<string> Tokens(string text) => Regex.Split(Regex.Replace(text, "([a-z])([A-Z])", "$1 $2"), @"[^\p{L}\p{N}_]+")
        .Where(x => x.Length > 1);
}

public static class KnowledgePresentation
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public static KnowledgeSourceDocument BoundSource(KnowledgeSourceDocument document, int maxChars = 12_000)
    {
        if (document.Title.Length > 512) document = document with { Title = document.Title[..512], Truncated = true };
        while (JsonSerializer.Serialize(document, Json).Length > maxChars)
        {
            if (document.Content.Length == 0) throw new ArgumentException("Output limit too small for source metadata.");
            document = document with { Content = document.Content[..(document.Content.Length / 2)], Truncated = true };
        }
        return document;
    }
    public static string Citation(KnowledgeSource source) => source.Reference is { } reference
        ? $"{reference.Kind} {reference.Id} · session {reference.SessionId}" : $"{source.Path}:{source.Line}";
    public static KnowledgeResult Bound(KnowledgeResult result, int maxChars)
    {
        var limitedSources = result.Nodes.Concat(result.Candidates).Any(node => node.Sources.Length > 8);
        if (limitedSources) result = result with { Nodes = result.Nodes.Select(node => node with { Sources = node.Sources.Take(8).ToImmutableArray() }).ToImmutableArray(),
            Candidates = result.Candidates.Select(node => node with { Sources = node.Sources.Take(8).ToImmutableArray() }).ToImmutableArray(), Truncated = true };
        while (JsonSerializer.Serialize(result, Json).Length > maxChars)
        {
            if (result.Edges.Length > 0) result = result with { Edges = result.Edges.RemoveAt(result.Edges.Length - 1), Truncated = true };
            else if (result.Nodes.Length > 0) result = result with { Nodes = result.Nodes.RemoveAt(result.Nodes.Length - 1), Truncated = true };
            else if (result.Candidates.Length > 0) result = result with { Candidates = result.Candidates.RemoveAt(result.Candidates.Length - 1), Truncated = true };
            else throw new ArgumentException("Output limit too small for graph metadata.");
        }
        return result;
    }
    public static string Report(KnowledgeSnapshot snapshot)
    {
        var text = new StringBuilder("# IronPaw knowledge graph\n\n");
        if (snapshot.SessionScope is { } scope)
        {
            text.AppendLine($"Session: `{Clean(scope.SessionId)}` · Caller: `{Clean(scope.CallerId)}`");
            text.AppendLine("\nSources are committed conversation/workflow receipts. Roles and provenance do not establish that a statement is true.\n");
        }
        text.AppendLine($"Generation: `{snapshot.Generation}` · Created: {snapshot.CreatedAt:O}");
        text.AppendLine($"\n{snapshot.Files.Length} files · {snapshot.Nodes.Length} nodes · {snapshot.Edges.Length} relationships");
        text.AppendLine($"\nBuild: {snapshot.Metrics.BuildMilliseconds} ms · Managed memory: {snapshot.Metrics.ManagedMemoryBytes} bytes · Reused syntax trees: {snapshot.Metrics.ReusedSyntaxTrees}");
        text.AppendLine("\n## Hubs\n");
        foreach (var node in snapshot.Nodes.OrderByDescending(n => n.Degree).ThenBy(n => n.Id, StringComparer.Ordinal).Take(20))
            text.AppendLine($"- {Clean(node.QualifiedName)} ({node.Degree} relationships) — {Citations(node)}");
        text.AppendLine("\n## Communities\n");
        foreach (var community in snapshot.Communities.OrderByDescending(c => c.Nodes).Take(100)) text.AppendLine($"- {Clean(community.Label)}: {community.Nodes} nodes (`{community.Id}`)");
        text.AppendLine("\n## Coverage diagnostics\n");
        foreach (var diagnostic in snapshot.Diagnostics) text.AppendLine($"- {Clean(diagnostic.Path)}: {Clean(diagnostic.Message)}");
        text.AppendLine("\nStatic relationships and potential dispatch are evidence for investigation, not proof of runtime behavior.");
        return text.ToString();
    }
    private static string Citations(KnowledgeNode node) => string.Join(", ", node.Sources.Select(s => s.Reference is { } reference
        ? $"{Clean(reference.Kind)} {Clean(reference.Id)} (session {Clean(reference.SessionId)})" : $"{Clean(s.Path)}:{s.Line}"));
    private static string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
}
