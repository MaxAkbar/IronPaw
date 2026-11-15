using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>Reads text only. Git is used for ignore semantics, never for builds or hooks.
/// Scoped task indexes deliberately do not inspect parent repository metadata.</summary>
public sealed class WorkspaceKnowledgeReader(string root, IReadOnlyList<string>? readPaths = null)
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", "bin", "obj", "artifacts", "node_modules", ".idea", ".venv", "packages" };
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".md", ".csproj", ".props", ".targets", ".sln", ".slnx" };
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const long MaxTotalBytes = 64 * 1024 * 1024;
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private readonly string[]? _readPaths = readPaths?.Select(KnowledgePaths.Relative).ToArray();

    public async Task<(ImmutableArray<KnowledgeInput> Files, ImmutableArray<KnowledgeDiagnostic> Diagnostics)> ReadAsync(CancellationToken ct)
    {
        KnowledgePaths.Resolve(_root, ".");
        var diagnostics = new List<KnowledgeDiagnostic>();
        var gitFiles = _readPaths is null ? await GitFilesAsync(ct).ConfigureAwait(false) : null;
        var candidates = gitFiles ?? Enumerate(_root, [], ct).ToArray();
        var inputs = new List<KnowledgeInput>();
        long total = 0;
        foreach (var relative in candidates.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!Extensions.Contains(Path.GetExtension(relative)) ||
                relative.Split('/').Any(ExcludedDirectories.Contains) || !KnowledgePaths.Allowed(relative, _readPaths)) continue;
            try
            {
                var path = KnowledgePaths.Resolve(_root, KnowledgePaths.Relative(relative));
                if (!File.Exists(path)) continue;
                if (inputs.Count >= 50_000 || new FileInfo(path).Length > MaxFileBytes)
                { diagnostics.Add(new(relative, "File skipped: indexing file-count or 2 MiB file limit.")); continue; }
                // Bound the read itself, including files that grow between stat and read.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var buffer = new MemoryStream();
                var block = new byte[8192];
                int length;
                while ((length = await stream.ReadAsync(block, ct).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + length > MaxFileBytes) break;
                    buffer.Write(block, 0, length);
                }
                if (length > 0) { diagnostics.Add(new(relative, "File skipped: exceeds 2 MiB.")); continue; }
                var bytes = buffer.ToArray();
                total += bytes.Length;
                if (total > MaxTotalBytes) { diagnostics.Add(new("", "Indexing stopped at the 64 MiB text limit.")); break; }
                if (bytes.AsSpan().IndexOf((byte)0) >= 0 && !(bytes.Length >= 2 &&
                    ((bytes[0] == 0xff && bytes[1] == 0xfe) || (bytes[0] == 0xfe && bytes[1] == 0xff))))
                { diagnostics.Add(new(relative, "Binary content skipped.")); continue; }
                using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
                var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                inputs.Add(new(relative, text, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { diagnostics.Add(new(relative, "File skipped: " + error.Message)); }
        }
        if (gitFiles is null && _readPaths is null)
            diagnostics.Add(new("", "Git inventory unavailable: local .gitignore rules applied; global Git excludes require Git."));
        return (inputs.ToImmutableArray(), diagnostics.ToImmutableArray());
    }

    private IEnumerable<string> Enumerate(string directory, List<(string Base, string Pattern)> inherited, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var rules = new List<(string Base, string Pattern)>(inherited);
        var ignorePath = Path.Combine(directory, ".gitignore");
        var ignoreRelative = Path.GetRelativePath(_root, ignorePath).Replace('\\', '/');
        if (KnowledgePaths.Allowed(ignoreRelative, _readPaths) && File.Exists(ignorePath))
        {
            KnowledgePaths.Resolve(_root, ignoreRelative);
            rules.AddRange(File.ReadAllLines(ignorePath).Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith('#'))
                .Select(x => (Path.GetRelativePath(_root, directory).Replace('\\', '/'), x.Trim())));
        }
        foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(_root, path).Replace('\\', '/');
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (isDirectory && ExcludedDirectories.Contains(Path.GetFileName(path))) continue;
            if (Ignored(relative, isDirectory, rules)) continue;
            if (isDirectory)
            {
                if (_readPaths is not null && !KnowledgePaths.Allowed(relative, _readPaths) &&
                    !_readPaths.Any(scope => scope.StartsWith(relative + "/", KnowledgePaths.Comparison))) continue;
                foreach (var file in Enumerate(path, rules, ct)) yield return file;
            }
            else yield return relative;
        }
    }
    private static bool Ignored(string relative, bool directory, List<(string Base, string Pattern)> rules)
    {
        var ignored = false;
        foreach (var (parent, original) in rules)
        {
            var prefix = parent == "." ? "" : parent + "/";
            if (!relative.StartsWith(prefix, KnowledgePaths.Comparison)) continue;
            var local = relative[prefix.Length..];
            var negate = original.StartsWith('!');
            var pattern = negate ? original[1..] : original;
            if (pattern.EndsWith('/') && !directory) continue;
            pattern = pattern.TrimEnd('/');
            var anchored = pattern.StartsWith('/') || pattern.Contains('/');
            pattern = pattern.TrimStart('/');
            var expression = Regex.Escape(pattern).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
            if (Regex.IsMatch(local, (anchored ? "^" : "(?:^|/)") + expression + "$", RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100))) ignored = !negate;
        }
        return ignored;
    }
    private async Task<string[]?> GitFilesAsync(CancellationToken ct)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-c", "core.fsmonitor=false", "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", "." })
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var output = await stdout.ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                return process.ExitCode == 0 ? output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : null;
            }
            catch { if (!process.HasExited) process.Kill(true); throw; }
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
}
