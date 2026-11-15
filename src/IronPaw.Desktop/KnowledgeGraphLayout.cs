using System.Windows;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.Desktop;

internal static class KnowledgeGraphLayout
{
    public static IReadOnlyDictionary<string, Point> Calculate(KnowledgeNode[] nodes, KnowledgeEdge[] edges, CancellationToken ct)
    {
        if (nodes.Length > 200) throw new ArgumentException("The map is limited to 200 visible nodes.");
        var indices = nodes.Select((node, index) => (node.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var positions = nodes.Select((_, index) => new Point(800 + 500 * Math.Cos(2 * Math.PI * index / Math.Max(1, nodes.Length)),
            500 + 300 * Math.Sin(2 * Math.PI * index / Math.Max(1, nodes.Length)))).ToArray();
        for (var iteration = 0; iteration < 100; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            var forces = new Vector[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
                for (var j = i + 1; j < nodes.Length; j++)
                {
                    var delta = positions[i] - positions[j];
                    var distance = Math.Max(20, delta.Length);
                    var force = delta / distance * (1800 / distance);
                    forces[i] += force; forces[j] -= force;
                }
            foreach (var edge in edges)
                if (indices.TryGetValue(edge.From, out var from) && indices.TryGetValue(edge.To, out var to) && from != to)
                {
                    var delta = positions[to] - positions[from];
                    var distance = Math.Max(1, delta.Length);
                    var force = delta / distance * ((distance - 150) * 0.025);
                    forces[from] += force; forces[to] -= force;
                }
            for (var i = 0; i < nodes.Length; i++)
            {
                var force = forces[i] + (new Point(800, 500) - positions[i]) * 0.003;
                if (force.Length > 12) force = force / force.Length * 12;
                positions[i] = new(Math.Clamp(positions[i].X + force.X, 90, 1510), Math.Clamp(positions[i].Y + force.Y, 30, 970));
            }
        }
        return nodes.Select((node, index) => (node.Id, Point: positions[index])).ToDictionary(x => x.Id, x => x.Point);
    }
}
