using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace IronPaw.AgentCore.Abstractions;

public enum KnowledgeState { Disabled, Building, Ready, Stale, Failed }
public enum KnowledgeProvenance { Syntax, Semantic, Inferred }

public sealed record KnowledgeSource(string Path, int Line, int Column, int EndLine, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KnowledgeReference? Reference { get; init; }
}
public sealed record KnowledgeReference(string Kind, string Id, string RunId, string SessionId,
    ChatRole? Role = null, DateTimeOffset? RecordedAt = null, int? Revision = null);
public sealed record KnowledgeSessionScope(string WorkspaceId, string SessionId, string CallerId, bool CallerIsOwner);
public sealed record KnowledgeSourceDocument(string Title, string Content, ContentTrust Trust, bool Truncated = false);
public interface IKnowledgeSourceResolver
{
    Task<KnowledgeSourceDocument?> ResolveSourceAsync(KnowledgeSource source, CancellationToken ct);
}
public interface ISessionKnowledgeProvider
{
    IKnowledgeGraphService GetSession(SessionKey session, CallerIdentity caller);
}
public sealed record KnowledgeFile(string Path, string Sha256);
public sealed record KnowledgeDiagnostic(string Path, string Message);
public sealed record KnowledgeProgress(int Completed, int Total, string Activity);
public sealed record KnowledgeNode(string Id, string Kind, string Name, string QualifiedName,
    string Project, string Namespace, ImmutableArray<KnowledgeSource> Sources,
    string Community = "", int Degree = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TextTruncated { get; init; }
}
public sealed record KnowledgeEdge(string Id, string From, string To, string Kind,
    KnowledgeProvenance Provenance, KnowledgeSource Source, string Reason);
public sealed record KnowledgeCommunity(string Id, string Label, int Nodes);
public sealed record KnowledgeMetrics(long BuildMilliseconds, long ManagedMemoryBytes, int ReusedSyntaxTrees);
public sealed record KnowledgeSnapshot(int SchemaVersion, string ExtractorVersion, string WorkspaceId,
    string Generation, DateTimeOffset CreatedAt, ImmutableArray<KnowledgeFile> Files,
    ImmutableArray<KnowledgeNode> Nodes, ImmutableArray<KnowledgeEdge> Edges,
    ImmutableArray<KnowledgeDiagnostic> Diagnostics, ImmutableArray<KnowledgeCommunity> Communities,
    KnowledgeMetrics Metrics)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KnowledgeSessionScope? SessionScope { get; init; }
}
public sealed record KnowledgeWorkspaceState(long Revision = 0, bool Enabled = false, string? Generation = null);
public sealed record KnowledgeStatus(KnowledgeState State, string WorkspaceId, string? Generation,
    DateTimeOffset? CreatedAt, int Files, int Nodes, int Edges, KnowledgeProgress? Progress = null,
    string? Error = null);

/// <summary>Repository text captured by the host after path, ignore and resource-scope checks.</summary>
public sealed record KnowledgeInput(string Path, string Content, string Sha256);
public sealed record KnowledgeExtractionContext(string WorkspaceId, ImmutableArray<KnowledgeInput> Files);
public sealed record KnowledgeExtraction(ImmutableArray<KnowledgeNode> Nodes,
    ImmutableArray<KnowledgeEdge> Edges, ImmutableArray<KnowledgeDiagnostic> Diagnostics, int ReusedSyntaxTrees = 0);
public interface IKnowledgeExtractor
{
    string Version { get; }
    Task<KnowledgeExtraction> ExtractAsync(KnowledgeExtractionContext context,
        IProgress<KnowledgeProgress>? progress, CancellationToken ct);
}

/// <summary>Snapshot publication is a compare-and-swap against the workspace configuration/revision.
/// A disabled workspace cannot accept a publication. Implementations must not expose partial generations.</summary>
public interface IKnowledgeGraphStore
{
    Task<KnowledgeWorkspaceState> ReadStateAsync(CancellationToken ct);
    Task<KnowledgeSnapshot?> LoadSnapshotAsync(CancellationToken ct);
    Task<KnowledgeWorkspaceState> SetEnabledAsync(bool enabled, CancellationToken ct);
    Task<bool> TryPublishAsync(KnowledgeSnapshot snapshot, long expectedRevision, CancellationToken ct);
}

public sealed record KnowledgeQuery(string Operation, string? Text = null, string? From = null,
    string? To = null, int Depth = 2, int MaxNodes = 50, int MaxEdges = 100, int MaxChars = 12_000);
public sealed record KnowledgeResult(KnowledgeStatus Status, ImmutableArray<KnowledgeNode> Nodes,
    ImmutableArray<KnowledgeEdge> Edges, ImmutableArray<KnowledgeNode> Candidates,
    bool Truncated = false, string? Message = null);
public interface IKnowledgeGraphService
{
    Task InitializeAsync(CancellationToken ct);
    Task<KnowledgeStatus> GetStatusAsync(CancellationToken ct);
    Task SetEnabledAsync(bool enabled, CancellationToken ct);
    Task RefreshAsync(CancellationToken ct);
    Task<KnowledgeSnapshot?> GetSnapshotAsync(CancellationToken ct);
    Task<KnowledgeResult> QueryAsync(KnowledgeQuery query, CancellationToken ct);
}
