using System.Collections.Immutable;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>Deterministic, weighted Louvain modularity optimization. Structural containment
/// carries less weight than semantic links. Communities describe topology, not architectural truth.</summary>
public static class KnowledgeCommunities
{
    public static (ImmutableArray<KnowledgeNode> Nodes, ImmutableArray<KnowledgeCommunity> Communities) Calculate(
        ImmutableArray<KnowledgeNode> nodes, ImmutableArray<KnowledgeEdge> edges, CancellationToken ct)
    {
        var ordered = nodes.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray();
        var indices = ordered.Select((n, i) => (n.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var graph = Enumerable.Range(0, ordered.Length).Select(_ => new Dictionary<int, double>()).ToArray();
        var degree = new int[ordered.Length];
        foreach (var edge in edges)
        {
            if (!indices.TryGetValue(edge.From, out var a) || !indices.TryGetValue(edge.To, out var b) || a == b) continue;
            var structural = edge.Kind is "contains" or "declares" or "imports";
            var weight = structural ? 0.15 : 1.0;
            graph[a][b] = graph[a].GetValueOrDefault(b) + weight;
            graph[b][a] = graph[b].GetValueOrDefault(a) + weight;
            if (!structural) { degree[a]++; degree[b]++; }
        }
        var groups = Enumerable.Range(0, ordered.Length).Select(i => new List<int> { i }).ToArray();
        for (var level = 0; level < 10 && graph.Length > 0; level++)
        {
            ct.ThrowIfCancellationRequested();
            var communities = Enumerable.Range(0, graph.Length).ToArray();
            var weights = graph.Select(row => row.Values.Sum()).ToArray();
            var totals = weights.ToArray();
            var twiceEdges = weights.Sum();
            if (twiceEdges == 0) break;
            for (var pass = 0; pass < 20; pass++)
            {
                var moved = false;
                for (var node = 0; node < graph.Length; node++)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = communities[node];
                    var neighborWeights = new Dictionary<int, double>();
                    foreach (var (neighbor, weight) in graph[node])
                        if (neighbor != node) neighborWeights[communities[neighbor]] = neighborWeights.GetValueOrDefault(communities[neighbor]) + weight;
                    totals[current] -= weights[node];
                    double Gain(int community) => neighborWeights.GetValueOrDefault(community) - weights[node] * totals[community] / twiceEdges;
                    var best = current;
                    var gain = Gain(current);
                    foreach (var candidate in neighborWeights.Keys.Order())
                    {
                        var candidateGain = Gain(candidate);
                        if (candidateGain > gain + 1e-10) { best = candidate; gain = candidateGain; }
                    }
                    totals[best] += weights[node];
                    communities[node] = best;
                    moved |= best != current;
                }
                if (!moved) break;
            }
            var partitions = Enumerable.Range(0, graph.Length).GroupBy(i => communities[i])
                .OrderBy(g => g.SelectMany(i => groups[i]).Min()).ToArray();
            if (partitions.Length == graph.Length) break;
            var nextGroups = partitions.Select(g => g.SelectMany(i => groups[i]).Order().ToList()).ToArray();
            var nextIndex = new int[graph.Length];
            for (var i = 0; i < partitions.Length; i++) foreach (var member in partitions[i]) nextIndex[member] = i;
            var nextGraph = partitions.Select(_ => new Dictionary<int, double>()).ToArray();
            for (var i = 0; i < graph.Length; i++)
                foreach (var (neighbor, weight) in graph[i])
                {
                    var from = nextIndex[i]; var to = nextIndex[neighbor];
                    nextGraph[from][to] = nextGraph[from].GetValueOrDefault(to) + weight;
                }
            graph = nextGraph;
            groups = nextGroups;
        }
        var result = new KnowledgeNode[ordered.Length];
        var descriptions = new List<KnowledgeCommunity>();
        foreach (var members in groups.OrderBy(g => g.Min()))
        {
            var id = KnowledgePaths.Digest(ordered[members.Min()].Id)[..12];
            var hub = members.OrderByDescending(i => degree[i]).ThenBy(i => ordered[i].Id, StringComparer.Ordinal).First();
            descriptions.Add(new(id, ordered[hub].QualifiedName, members.Count));
            foreach (var member in members) result[member] = ordered[member] with { Community = id, Degree = degree[member] };
        }
        return (result.ToImmutableArray(), descriptions.ToImmutableArray());
    }
}
