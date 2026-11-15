using System.Collections.Immutable;
using System.Text.RegularExpressions;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

public sealed partial class CSharpKnowledgeExtractor
{
    private static readonly Regex Heading = new(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?)|[ \t]*)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Link = new(@"\[[^\]]*\]\(([^\s)]+)(?:\s+[^)]*)?\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex CodeReference = new(@"(?<!`)(`+)(?!`)(.*?)\1(?!`)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static void ExtractMarkdown(ImmutableArray<KnowledgeInput> files, Dictionary<string, KnowledgeNode> nodes,
        Dictionary<string, KnowledgeEdge> edges, List<KnowledgeDiagnostic> diagnostics, CancellationToken ct)
    {
        var documents = files.Where(x => x.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).ToArray();
        var body = new Dictionary<string, List<(int Line, string Text, string Owner)>>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            var lines = document.Content.Replace("\r\n", "\n").Split('\n');
            var slugs = new Dictionary<string, int>(StringComparer.Ordinal);
            var active = FileId(document.Path);
            char fence = '\0';
            var fenceLength = 0;
            var entries = new List<(int, string, string)>();
            for (var index = 0; index < lines.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var trimmed = lines[index].TrimStart();
                var indentation = lines[index].Length - trimmed.Length;
                if (indentation <= 3 && trimmed.Length >= 3 && trimmed[0] is '`' or '~')
                {
                    var run = trimmed.TakeWhile(c => c == trimmed[0]).Count();
                    if (run >= 3)
                    {
                        if (fence == '\0') { fence = trimmed[0]; fenceLength = run; continue; }
                        if (fence == trimmed[0] && run >= fenceLength && trimmed[run..].Trim().Length == 0) { fence = '\0'; continue; }
                    }
                }
                if (fence != '\0' || indentation >= 4) continue;
                var heading = Heading.Match(lines[index]);
                var setext = index + 1 < lines.Length && trimmed.Length > 0 &&
                    Regex.IsMatch(lines[index + 1], @"^ {0,3}(?:=+|-+)[ \t]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                if (heading.Success || setext)
                {
                    var title = heading.Success ? Regex.Replace(heading.Groups[2].Value, @"[ \t]+#+[ \t]*$", "").Trim() : trimmed;
                    var slug = Regex.Replace(title.ToLowerInvariant(), @"[^\p{L}\p{N}_\-\s]", "").Replace(' ', '-');
                    var occurrence = slugs.GetValueOrDefault(slug);
                    slugs[slug] = occurrence + 1;
                    if (occurrence > 0) slug += "-" + occurrence;
                    active = FileId(document.Path) + "#" + slug;
                    nodes[active] = new(active, "heading", title, document.Path + "#" + slug, "", "", [Source(document, index + 1)]);
                    PutEdge(edges, FileId(document.Path), active, "contains", KnowledgeProvenance.Syntax, Source(document, index + 1), "Markdown heading.");
                    if (setext) index++;
                }
                entries.Add((index + 1, lines[index], active));
            }
            body[document.Path] = entries;
        }
        var symbolNodes = nodes.Values.Where(x => x.Kind is "type" or "member" or "namespace").ToArray();
        foreach (var document in documents)
        {
            foreach (var (line, text, owner) in body[document.Path])
            {
                ct.ThrowIfCancellationRequested();
                foreach (Match link in Link.Matches(text))
                {
                    var written = link.Groups[1].Value.Trim('<', '>');
                    if (Uri.TryCreate(written, UriKind.Absolute, out _) || written.StartsWith('/')) continue;
                    var parts = written.Split('#', 2);
                    var relative = parts[0].Length == 0 ? document.Path : NormalizeProjectPath(Path.GetDirectoryName(document.Path) ?? "", Uri.UnescapeDataString(parts[0]));
                    if (relative is null) continue;
                    var target = FileId(relative) + (parts.Length == 2 ? "#" + Uri.UnescapeDataString(parts[1]) : "");
                    if (nodes.ContainsKey(target)) PutEdge(edges, owner, target, "documents", KnowledgeProvenance.Syntax, Source(document, line), "Explicit local Markdown link.");
                    else diagnostics.Add(new(document.Path, $"Line {line}: unresolved or excluded local link: {written}"));
                }
                foreach (Match code in CodeReference.Matches(text))
                {
                    var reference = code.Groups[2].Value.Trim();
                    if (reference.Length == 0 || reference.Any(char.IsWhiteSpace)) continue;
                    var exact = symbolNodes.Where(n => n.QualifiedName == reference || n.QualifiedName == reference.TrimEnd('(', ')')).ToArray();
                    var matches = exact.Length > 0 ? exact : symbolNodes.Where(n => n.Name == reference ||
                        n.QualifiedName.EndsWith("." + reference, StringComparison.Ordinal)).ToArray();
                    if (matches.Length == 1) PutEdge(edges, owner, matches[0].Id, "references", KnowledgeProvenance.Semantic, Source(document, line), "Explicit code span uniquely matched an indexed symbol.");
                    else if (matches.Length > 1) diagnostics.Add(new(document.Path, $"Line {line}: ambiguous symbol '{reference}': " + string.Join(", ", matches.Take(8).Select(n => n.Id))));
                }
            }
        }
    }
}
