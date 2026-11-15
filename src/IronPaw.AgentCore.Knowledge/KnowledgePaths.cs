using System.Security.Cryptography;
using System.Text;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

public static class KnowledgePaths
{
    public static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static string WorkspaceId(string root)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Digest(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);
    }
    public static string DatabasePath(string stateRoot, string workspaceRoot) =>
        Path.Combine(Path.GetFullPath(stateRoot), "knowledge", WorkspaceId(workspaceRoot), "knowledge.cdb");
    public static string SessionDatabasePath(string stateRoot, KnowledgeSessionScope scope) =>
        Path.Combine(Path.GetFullPath(stateRoot), "knowledge", scope.WorkspaceId, "sessions", SessionId(scope), "knowledge.cdb");
    public static string SessionId(KnowledgeSessionScope scope) => Digest($"{scope.WorkspaceId}\0{scope.SessionId}\0{scope.CallerId}\0{scope.CallerIsOwner}");
    public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string Relative(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Contains(':') ||
            normalized.Split('/').Any(x => x == ".." || x.Length == 0))
            throw new ArgumentException("Knowledge paths must be relative and cannot escape the workspace.");
        return normalized.TrimEnd('/');
    }
    public static bool Allowed(string relative, IReadOnlyList<string>? readPaths) => readPaths is null ||
        readPaths.Any(scope => scope == "." || relative.Equals(scope, Comparison) || relative.StartsWith(scope + "/", Comparison));
    public static string Resolve(string root, string relative)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.GetFullPath(Path.Combine(root, relative));
        if (!candidate.Equals(root, Comparison) && !candidate.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
            throw new InvalidOperationException("Knowledge path escapes the workspace.");
        var current = root;
        NoLink(current);
        foreach (var part in Path.GetRelativePath(root, candidate).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            NoLink(current);
        }
        return candidate;
    }
    private static void NoLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Knowledge indexing cannot traverse symbolic links or junctions.");
    }
}
