using System.Collections.Immutable;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using IronPaw.AgentCore.Abstractions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>Static source analysis. Project XML is read as data; MSBuild and generators never run.</summary>
public sealed partial class CSharpKnowledgeExtractor : IKnowledgeExtractor
{
    public string Version => "roslyn-markdown-1";
    private readonly Dictionary<string, (string Key, SyntaxTree Tree)> _syntaxCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Key, CSharpCompilation[] Dependencies, CSharpCompilation Compilation)> _compilationCache = new(StringComparer.Ordinal);
    private readonly Dictionary<SyntaxTree, (CSharpCompilation Compilation, SemanticModel Model)> _models = new();
    private static readonly Lazy<ImmutableArray<MetadataReference>> RuntimeReferences = new(() =>
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToImmutableArray());
    private sealed record Project(string Path, string Directory, string Assembly, string[] References,
        CSharpParseOptions Options, bool ImplicitUsings, string[] Includes, string[] Removes, bool DefaultCompile,
        ImmutableArray<KnowledgeInput> Sources, bool Complete);

    public Task<KnowledgeExtraction> ExtractAsync(KnowledgeExtractionContext context,
        IProgress<KnowledgeProgress>? progress, CancellationToken ct) => Task.Run(() => Extract(context, progress, ct), ct);

    private KnowledgeExtraction Extract(KnowledgeExtractionContext context, IProgress<KnowledgeProgress>? progress, CancellationToken ct)
    {
        var diagnostics = new List<KnowledgeDiagnostic>();
        var nodes = new Dictionary<string, KnowledgeNode>(StringComparer.Ordinal);
        var edges = new Dictionary<string, KnowledgeEdge>(StringComparer.Ordinal);
        var inputs = context.Files.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var projects = LoadProjects(context.Files, diagnostics);
        var projectByPath = projects.ToDictionary(x => x.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var compilations = new Dictionary<string, CSharpCompilation>(StringComparer.Ordinal);
        var trees = new Dictionary<string, ImmutableArray<SyntaxTree>>(StringComparer.Ordinal);
        var reused = 0;
        var files = context.Files.Where(x => x.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        var liveCache = new HashSet<string>(StringComparer.Ordinal);

        foreach (var input in context.Files)
        {
            ct.ThrowIfCancellationRequested();
            nodes[FileId(input.Path)] = new(FileId(input.Path), "file", Path.GetFileName(input.Path), input.Path, "", "", [Source(input, 1)]);
        }
        foreach (var project in projects)
        {
            if (inputs.TryGetValue(project.Path, out var projectInput))
                nodes[ProjectId(project.Path)] = new(ProjectId(project.Path), "project", project.Assembly, project.Path, project.Path, "", [Source(projectInput, 1)]);
            var projectTrees = new List<SyntaxTree>();
            foreach (var file in project.Sources)
            {
                ct.ThrowIfCancellationRequested();
                var cacheId = project.Path + "|" + file.Path;
                var cacheKey = file.Sha256 + "|" + project.Options.LanguageVersion + "|" + string.Join(';', project.Options.PreprocessorSymbolNames);
                liveCache.Add(cacheId);
                SyntaxTree tree;
                if (_syntaxCache.TryGetValue(cacheId, out var cached) && cached.Key == cacheKey) { tree = cached.Tree; reused++; }
                else
                {
                    tree = CSharpSyntaxTree.ParseText(file.Content, project.Options, file.Path, cancellationToken: ct);
                    _syntaxCache[cacheId] = (cacheKey, tree);
                }
                projectTrees.Add(tree);
                if (nodes.ContainsKey(ProjectId(project.Path))) AddEdge(ProjectId(project.Path), FileId(file.Path), "contains", KnowledgeProvenance.Syntax, Source(file, 1), "Project source membership.");
            }
            if (project.ImplicitUsings)
                projectTrees.Add(CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;", project.Options, "<implicit-usings>"));
            trees[project.Path] = projectTrees.ToImmutableArray();
        }
        foreach (var key in _syntaxCache.Keys.Where(key => !liveCache.Contains(key)).ToArray()) _syntaxCache.Remove(key);
        var compiling = new HashSet<string>(StringComparer.Ordinal);
        CSharpCompilation Compile(Project project)
        {
            ct.ThrowIfCancellationRequested();
            if (compilations.TryGetValue(project.Path, out var existing)) return existing;
            compiling.Add(project.Path);
            var references = RuntimeReferences.Value.Where(reference => !projects.Any(p =>
                p.Assembly.Equals(Path.GetFileNameWithoutExtension(reference.Display), StringComparison.OrdinalIgnoreCase))).ToList();
            var dependencies = new List<CSharpCompilation>();
            foreach (var path in project.References)
            {
                if (!projectByPath.TryGetValue(path, out var dependency)) { diagnostics.Add(new(project.Path, "Unresolved or excluded project reference: " + path)); continue; }
                if (compiling.Contains(path)) { diagnostics.Add(new(project.Path, "Circular project references: semantic coverage is partial.")); continue; }
                var referenced = Compile(dependency);
                dependencies.Add(referenced);
                references.Add(referenced.ToMetadataReference());
            }
            var key = KnowledgePaths.Digest(string.Join('|', project.Sources.Select(s => s.Path + ":" + s.Sha256)) +
                "|" + string.Join(';', project.Options.PreprocessorSymbolNames) + "|" + project.Options.LanguageVersion + "|" + project.ImplicitUsings +
                "|" + project.Assembly + "|" + string.Join(';', project.References) + "|" + string.Join(';', projects.Select(p => p.Assembly).Order(StringComparer.Ordinal)));
            var compilation = _compilationCache.TryGetValue(project.Path, out var cachedCompilation) && cachedCompilation.Key == key &&
                cachedCompilation.Dependencies.SequenceEqual(dependencies, ReferenceEqualityComparer.Instance)
                ? cachedCompilation.Compilation : CSharpCompilation.Create(project.Assembly, trees[project.Path], references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
            _compilationCache[project.Path] = (key, dependencies.ToArray(), compilation);
            compiling.Remove(project.Path);
            compilations.Add(project.Path, compilation);
            return compilation;
        }
        foreach (var project in projects) Compile(project);
        foreach (var stale in _compilationCache.Keys.Except(projects.Select(p => p.Path)).ToArray()) _compilationCache.Remove(stale);
        var liveTrees = trees.Values.SelectMany(t => t).ToHashSet();
        foreach (var stale in _models.Keys.Where(tree => !liveTrees.Contains(tree)).ToArray()) _models.Remove(stale);
        SemanticModel Model(CSharpCompilation compilation, SyntaxTree tree)
        {
            if (_models.TryGetValue(tree, out var cached) && ReferenceEquals(cached.Compilation, compilation)) return cached.Model;
            var model = compilation.GetSemanticModel(tree); _models[tree] = (compilation, model); return model;
        }

        // Keys include the declaring project, so duplicate names/assembly names cannot merge symbols.
        var symbolNodes = new Dictionary<(string Project, string Symbol), string>();
        var declared = new Dictionary<(string Project, SyntaxNode Syntax), string>();
        var typeSymbols = new List<(Project Project, INamedTypeSymbol Symbol, string Node)>();
        foreach (var project in projects)
        {
            var compilation = compilations[project.Path];
            foreach (var tree in trees[project.Path].Where(t => inputs.ContainsKey(t.FilePath)))
            {
                ct.ThrowIfCancellationRequested();
                var input = inputs[tree.FilePath];
                var model = Model(compilation, tree);
                foreach (var syntax in tree.GetRoot(ct).DescendantNodes().Where(IsDeclaration))
                {
                    var symbol = model.GetDeclaredSymbol(syntax, ct);
                    if (symbol is null || symbol.IsImplicitlyDeclared) continue;
                    symbol = Canonical(symbol);
                    var key = SymbolIdentity(symbol);
                    var id = "symbol:" + project.Path + ":" + key;
                    var source = Source(input, syntax);
                    var kind = symbol switch { INamespaceSymbol => "namespace", INamedTypeSymbol => "type", _ => "member" };
                    var node = new KnowledgeNode(id, kind, symbol.Name, symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                        project.Path, symbol.ContainingNamespace?.ToDisplayString() ?? "", [source]);
                    if (nodes.TryGetValue(id, out var partial)) node = partial with { Sources = partial.Sources.Add(source) };
                    nodes[id] = node;
                    symbolNodes[(project.Path, key)] = id;
                    declared[(project.Path, syntax)] = id;
                    if (symbol is INamedTypeSymbol type) typeSymbols.Add((project, type, id));
                    AddEdge(FileId(input.Path), id, "declares", KnowledgeProvenance.Syntax, source, "Declaration in source.");
                }
                foreach (var diagnostic in tree.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).Take(10))
                    diagnostics.Add(new(input.Path, diagnostic.ToString()));
                var errors = model.GetDiagnostics(cancellationToken: ct).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                if (errors.Length > 0) diagnostics.Add(new(input.Path, $"Partial semantic coverage ({errors.Length} compiler diagnostics). " + string.Join("; ", errors.Take(2).Select(d => d.GetMessage()))));
            }
        }

        string? Find(Project project, ISymbol? symbol)
        {
            if (symbol is null) return null;
            symbol = Canonical(symbol);
            var key = SymbolIdentity(symbol);
            if (symbolNodes.TryGetValue((project.Path, key), out var own) &&
                SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilations[project.Path].Assembly)) return own;
            var candidates = projects.Where(p => p.Assembly == symbol.ContainingAssembly?.Name)
                .Select(p => symbolNodes.GetValueOrDefault((p.Path, key))).Where(x => x is not null).Distinct().ToArray();
            // Namespaces have no containing assembly, and are merged across assemblies by Roslyn.
            if (symbol is INamespaceSymbol)
            {
                if (symbolNodes.TryGetValue((project.Path, key), out own)) return own;
                var namespaces = symbolNodes.Where(pair => pair.Key.Symbol == key).Select(pair => pair.Value).Distinct().ToArray();
                return namespaces.Length == 1 ? namespaces[0] : null;
            }
            return candidates.Length == 1 ? candidates[0] : null;
        }
        foreach (var project in projects)
        {
            foreach (var tree in trees[project.Path].Where(t => inputs.ContainsKey(t.FilePath)))
            {
                ct.ThrowIfCancellationRequested();
                var input = inputs[tree.FilePath];
                var model = Model(compilations[project.Path], tree);
                string Owner(SyntaxNode syntax) => syntax.AncestorsAndSelf().Select(parent => declared.GetValueOrDefault((project.Path, parent)))
                    .FirstOrDefault(id => id is not null) ?? FileId(input.Path);
                foreach (var (syntax, id) in declared.Where(x => x.Key.Project == project.Path && x.Key.Syntax.SyntaxTree == tree).Select(x => (x.Key.Syntax, x.Value)))
                {
                    var parent = syntax.Ancestors().Select(n => declared.GetValueOrDefault((project.Path, n))).FirstOrDefault(x => x is not null);
                    if (parent is not null && parent != id) AddEdge(parent, id, "contains", KnowledgeProvenance.Syntax, Source(input, syntax), "Enclosing declaration.");
                }
                var unresolvedCalls = 0;
                foreach (var syntax in tree.GetRoot(ct).DescendantNodes())
                {
                    ct.ThrowIfCancellationRequested();
                    if (syntax is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax)
                    {
                        var info = model.GetSymbolInfo(syntax, ct);
                        var target = Find(project, info.Symbol);
                        if (target is not null) AddEdge(Owner(syntax), target, "calls", KnowledgeProvenance.Semantic, Source(input, syntax), "Roslyn resolved the static call target; runtime dispatch may differ.");
                        else if (info.Symbol is null) unresolvedCalls++;
                    }
                    else if (syntax is SimpleNameSyntax name && name.Parent is not UsingDirectiveSyntax)
                    {
                        var target = Find(project, model.GetSymbolInfo(name, ct).Symbol);
                        var owner = Owner(syntax);
                        if (target is not null && target != owner) AddEdge(owner, target, "references", KnowledgeProvenance.Semantic, Source(input, syntax), "Symbol reference resolved by Roslyn.");
                    }
                    else if (syntax is UsingDirectiveSyntax directive && directive.Name is not null)
                    {
                        var target = Find(project, model.GetSymbolInfo(directive.Name, ct).Symbol);
                        if (target is not null) AddEdge(FileId(input.Path), target, "imports", KnowledgeProvenance.Semantic, Source(input, syntax), "Using directive resolved to an indexed namespace or type.");
                    }
                }
                if (unresolvedCalls > 0) diagnostics.Add(new(input.Path, $"{unresolvedCalls} unresolved call sites retained without guessed targets."));
                progress?.Report(new(Array.IndexOf(files, input) + 1, files.Length, input.Path));
            }
        }
        foreach (var (project, type, id) in typeSymbols.DistinctBy(x => x.Node))
        {
            ct.ThrowIfCancellationRequested();
            var source = nodes[id].Sources[0];
            if (Find(project, type.BaseType) is { } baseId) AddEdge(id, baseId, "inherits", KnowledgeProvenance.Semantic, source, "Declared base type.");
            foreach (var contract in type.Interfaces)
                if (Find(project, contract) is { } contractId) AddEdge(id, contractId, "implements", KnowledgeProvenance.Semantic, source, "Declared interface.");
            foreach (var contract in type.AllInterfaces)
                foreach (var member in contract.GetMembers())
                    if (Find(project, member) is { } from && Find(project, type.FindImplementationForInterfaceMember(member)) is { } to && from != to)
                        AddEdge(from, to, "dispatches_to", KnowledgeProvenance.Inferred, source, "Possible implementation; does not establish the runtime receiver.");
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                if (Find(project, method.OverriddenMethod) is { } from && Find(project, method) is { } to)
                    AddEdge(from, to, "dispatches_to", KnowledgeProvenance.Inferred, source, "Possible virtual override; does not establish runtime execution.");
        }
        ExtractMarkdown(context.Files, nodes, edges, diagnostics, ct);
        diagnostics.Add(new("", "Static C# graph: external package APIs, reflection, generated sources and runtime dispatch are not a complete execution graph."));
        return new(nodes.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToImmutableArray(),
            edges.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToImmutableArray(),
            diagnostics.Distinct().OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Message, StringComparer.Ordinal).ToImmutableArray(), reused);

        void AddEdge(string from, string to, string kind, KnowledgeProvenance provenance, KnowledgeSource source, string reason) =>
            PutEdge(edges, from, to, kind, provenance, source, reason);
    }

    private static bool IsDeclaration(SyntaxNode node) => node is BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax or
        DelegateDeclarationSyntax or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax ||
        node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax };
    private static ISymbol Canonical(ISymbol symbol)
    {
        if (symbol is IMethodSymbol method) symbol = (method.ReducedFrom ?? method).PartialDefinitionPart ?? method.ReducedFrom ?? method;
        return symbol.OriginalDefinition;
    }
    private static string SymbolIdentity(ISymbol symbol) => symbol.GetDocumentationCommentId() ??
        $"{symbol.Kind}:{symbol.ContainingSymbol?.GetDocumentationCommentId()}:{symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}:{symbol.Locations.FirstOrDefault()?.SourceTree?.FilePath}:{symbol.Locations.FirstOrDefault()?.SourceSpan.Start}";
    internal static string FileId(string path) => "file:" + path;
    private static string ProjectId(string path) => "project:" + path;
    internal static KnowledgeSource Source(KnowledgeInput input, int line) => new(input.Path, line, 1, line, input.Sha256);
    private static KnowledgeSource Source(KnowledgeInput input, SyntaxNode syntax)
    {
        var span = syntax.GetLocation().GetLineSpan();
        return new(input.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1, span.EndLinePosition.Line + 1, input.Sha256);
    }
    internal static void PutEdge(Dictionary<string, KnowledgeEdge> edges, string from, string to, string kind,
        KnowledgeProvenance provenance, KnowledgeSource source, string reason)
    {
        var id = KnowledgePaths.Digest($"{from}\0{to}\0{kind}\0{source.Path}\0{source.Line}\0{source.Column}");
        edges[id] = new(id, from, to, kind, provenance, source, reason);
    }

    private static Project[] LoadProjects(ImmutableArray<KnowledgeInput> inputs, List<KnowledgeDiagnostic> diagnostics)
    {
        var projects = new List<Project>();
        foreach (var input in inputs.Where(x => x.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var reader = XmlReader.Create(new StringReader(input.Content), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var xml = XDocument.Load(reader);
                var directory = Path.GetDirectoryName(input.Path)?.Replace('\\', '/') ?? "";
                string? Property(string name) => xml.Descendants().LastOrDefault(x => x.Name.LocalName == name &&
                    !x.AncestorsAndSelf().Any(a => a.Attribute("Condition") is not null))?.Value;
                var conditions = xml.Descendants().Any(x => x.Attribute("Condition") is not null || x.Name.LocalName == "Import");
                var includes = xml.Descendants().Where(x => x.Name.LocalName == "Compile" && x.Attribute("Include") is not null)
                    .SelectMany(x => x.Attribute("Include")!.Value.Split(';')).ToArray();
                var removes = xml.Descendants().Where(x => x.Name.LocalName == "Compile" && x.Attribute("Remove") is not null)
                    .SelectMany(x => x.Attribute("Remove")!.Value.Split(';')).ToArray();
                var references = xml.Descendants().Where(x => x.Name.LocalName == "ProjectReference").Select(x => x.Attribute("Include")?.Value)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => NormalizeProjectPath(directory, x!)).Where(x => x is not null).Cast<string>().ToArray();
                var defines = (Property("DefineConstants") ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries).Where(SyntaxFacts.IsValidIdentifier).ToList();
                var framework = Regex.Match(Property("TargetFramework") ?? "", @"^net(\d+)\.(\d+)(?:-(windows).*)?$");
                if (framework.Success && int.TryParse(framework.Groups[1].Value, out var major) && major is >= 5 and <= 99)
                {
                    defines.AddRange(["NET", "NETCOREAPP", $"NET{major}_{framework.Groups[2].Value}"]);
                    for (var version = 5; version <= major; version++) defines.Add($"NET{version}_0_OR_GREATER");
                    if (framework.Groups[3].Success) defines.Add("WINDOWS");
                }
                var language = LanguageVersion.Latest;
                if (Property("LangVersion") is { } specified && LanguageVersionFacts.TryParse(specified, out var parsed)) language = parsed;
                var multiTarget = Property("TargetFrameworks") is not null;
                var complete = !conditions && !multiTarget && !includes.Concat(removes).Any(x => x.Contains("$("));
                if (!complete) diagnostics.Add(new(input.Path, "Conditional/imported/multi-target project settings require build evaluation and are not executed. Semantic coverage is partial."));
                if (inputs.Any(x => Path.GetFileName(x.Path).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)))
                    diagnostics.Add(new(input.Path, "Directory.Build.props is monitored but not evaluated; imported build settings may affect binding."));
                var assembly = Property("AssemblyName") ?? Path.GetFileNameWithoutExtension(input.Path);
                if (assembly.Contains("$(") || assembly.IndexOfAny(['/', '\\', ',', ':', '\0']) >= 0 || string.IsNullOrWhiteSpace(assembly))
                {
                    assembly = Path.GetFileNameWithoutExtension(input.Path);
                    diagnostics.Add(new(input.Path, "AssemblyName requires unsupported build-property evaluation or is invalid; using the project filename for static analysis."));
                }
                var project = new Project(input.Path, directory, assembly,
                    references, new CSharpParseOptions(language, preprocessorSymbols: defines.Distinct()),
                    Property("ImplicitUsings") is "enable" or "true", includes, removes,
                    Property("EnableDefaultCompileItems") != "false", [], complete);
                projects.Add(project);
            }
            catch (Exception error) when (error is XmlException or ArgumentException)
            { diagnostics.Add(new(input.Path, "Project XML could not be read: " + error.Message)); }
        }
        var csharp = inputs.Where(x => x.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        for (var index = 0; index < projects.Count; index++)
        {
            var project = projects[index];
            var sources = csharp.Where(file =>
            {
                var local = Path.GetRelativePath(project.Directory.Length == 0 ? "." : project.Directory, file.Path).Replace('\\', '/');
                var under = !local.StartsWith("../", StringComparison.Ordinal);
                // Nested projects own their default source glob. Explicit Compile includes can still share a file.
                var nested = projects.Any(p => p.Directory.Length > project.Directory.Length &&
                    p.Directory.StartsWith(project.Directory.Length == 0 ? "" : project.Directory + "/", StringComparison.Ordinal) &&
                    file.Path.StartsWith(p.Directory + "/", StringComparison.Ordinal));
                return ((project.DefaultCompile && under && !nested) || project.Includes.Any(pattern => Glob(local, pattern))) &&
                    !project.Removes.Any(pattern => Glob(local, pattern));
            }).ToImmutableArray();
            projects[index] = project with { Sources = sources };
        }
        var orphaned = csharp.Where(file => !projects.Any(project => project.Sources.Contains(file))).ToImmutableArray();
        if (orphaned.Length > 0)
        {
            projects.Add(new("<loose-files>", "", "IronPaw.LooseFiles", [], new(LanguageVersion.Latest), false, [], [], true, orphaned, false));
            diagnostics.Add(new("", "Loose or excluded-from-project C# files have syntax and best-effort semantic coverage."));
        }
        foreach (var duplicate in projects.GroupBy(x => x.Assembly).Where(x => x.Count() > 1))
            diagnostics.Add(new("", "Duplicate assembly name: cross-project symbol bindings are conservative for " + duplicate.Key));
        return projects.ToArray();
    }
    private static string? NormalizeProjectPath(string directory, string path)
    {
        if (path.Contains("$(") || Path.IsPathRooted(path)) return null;
        var root = Path.GetFullPath(".");
        var candidate = Path.GetFullPath(Path.Combine(root, directory, path.Replace('\\', '/')));
        var relative = Path.GetRelativePath(root, candidate).Replace('\\', '/');
        return relative.StartsWith("../", StringComparison.Ordinal) ? null : relative;
    }
    private static bool Glob(string path, string pattern)
    {
        if (pattern.Contains("$(")) return false;
        var expression = Regex.Escape(pattern.Replace('\\', '/')).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return Regex.IsMatch(path, "^" + expression + "$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}
