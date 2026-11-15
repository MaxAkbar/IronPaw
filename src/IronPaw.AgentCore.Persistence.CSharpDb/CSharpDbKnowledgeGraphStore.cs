using System.Text;
using System.Text.Json;
using CSharpDB.Engine;
using CSharpDB.Storage.StorageEngine;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Persistence.CSharpDb;

/// <summary>Derived knowledge data, independent of application and workflow schemas.
/// Readers hold the shared sidecar lock only while loading an immutable generation.</summary>
public sealed class CSharpDbKnowledgeGraphStore : IKnowledgeGraphStore
{
    private readonly string _path;
    private readonly Func<CancellationToken, Task>? _beforePublicationCommit;
    public CSharpDbKnowledgeGraphStore(string databasePath) : this(databasePath, null) { }
    internal CSharpDbKnowledgeGraphStore(string databasePath, Func<CancellationToken, Task>? beforePublicationCommit)
    { _path = Path.GetFullPath(databasePath); _beforePublicationCommit = beforePublicationCommit; }
    private const int SchemaVersion = 1;
    private const int ChunkChars = 128 * 1024;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 128 };

    public Task<KnowledgeWorkspaceState> ReadStateAsync(CancellationToken ct) => OperationAsync(ReadState, false, ct);
    public Task<KnowledgeSnapshot?> LoadSnapshotAsync(CancellationToken ct) => OperationAsync<KnowledgeSnapshot?>(async (db, token) =>
    {
        var state = await ReadState(db, token);
        if (state.Generation is null) return null;
        var text = new StringBuilder();
        await using (var rows = await db.ExecuteAsync("SELECT payload FROM knowledge_snapshot ORDER BY id", token))
            while (await rows.MoveNextAsync(token))
            {
                if (text.Length > 256 * 1024 * 1024) throw new InvalidDataException("Knowledge snapshot exceeds the 256 MiB cache limit.");
                text.Append(rows.Current[0].AsText);
            }
        var snapshot = JsonSerializer.Deserialize<KnowledgeSnapshot>(text.ToString(), Json) ?? throw new InvalidDataException("Missing knowledge snapshot.");
        if (snapshot.SchemaVersion != 1 || snapshot.Generation != state.Generation)
            throw new InvalidDataException("Incompatible knowledge snapshot. Rebuild the derived cache with a compatible IronPaw version.");
        return snapshot;
    }, false, ct);
    public Task<KnowledgeWorkspaceState> SetEnabledAsync(bool enabled, CancellationToken ct) => OperationAsync(async (db, token) =>
    {
        var state = await ReadState(db, token);
        var next = state with { Revision = checked(state.Revision + 1), Enabled = enabled };
        await WriteState(db, next, token);
        return next;
    }, true, ct);
    public Task<bool> TryPublishAsync(KnowledgeSnapshot snapshot, long expectedRevision, CancellationToken ct) => OperationAsync(async (db, token) =>
    {
        if (snapshot.SchemaVersion != 1 || string.IsNullOrWhiteSpace(snapshot.WorkspaceId) || string.IsNullOrWhiteSpace(snapshot.Generation))
            throw new ArgumentException("Invalid knowledge snapshot.");
        var state = await ReadState(db, token);
        if (!state.Enabled || state.Revision != expectedRevision) return false;
        var payload = JsonSerializer.Serialize(snapshot, Json);
        if (payload.Length > 256 * 1024 * 1024) throw new InvalidDataException("Knowledge snapshot exceeds the cache limit.");
        await Execute(db, "DELETE FROM knowledge_snapshot", token);
        for (var offset = 0; offset < payload.Length; offset += ChunkChars)
            await Execute(db, $"INSERT INTO knowledge_snapshot VALUES ({offset / ChunkChars + 1}, {Quote(payload.Substring(offset, Math.Min(ChunkChars, payload.Length - offset)))})", token);
        await WriteState(db, state with { Revision = checked(state.Revision + 1), Generation = snapshot.Generation }, token);
        if (_beforePublicationCommit is not null) await _beforePublicationCommit(token);
        return true;
    }, true, ct);

    private Task<T> OperationAsync<T>(Func<Database, CancellationToken, Task<T>> operation, bool write, CancellationToken ct) => Task.Run(async () =>
    {
        await using var fileLock = await ApplicationFileLock.AcquireAsync(_path, ct);
        await using var db = await Database.OpenAsync(_path, new DatabaseOptions
            { StorageEngineOptions = new StorageEngineOptions { PrimaryFileShare = FileShare.None } }, ct);
        await Execute(db, "CREATE TABLE IF NOT EXISTS knowledge_schema (id INTEGER PRIMARY KEY, version INTEGER)", ct);
        var initialized = false;
        await using (var rows = await db.ExecuteAsync("SELECT version FROM knowledge_schema WHERE id = 1", ct))
        {
            initialized = await rows.MoveNextAsync(ct);
            if (initialized && rows.Current[0].AsInteger != SchemaVersion)
                throw new InvalidDataException("Unsupported knowledge cache schema. Use a compatible IronPaw version.");
        }
        if (!initialized) await Execute(db, $"INSERT INTO knowledge_schema VALUES (1, {SchemaVersion})", ct);
        await Execute(db, "CREATE TABLE IF NOT EXISTS knowledge_state (id INTEGER PRIMARY KEY, payload TEXT)", ct);
        await Execute(db, "CREATE TABLE IF NOT EXISTS knowledge_snapshot (id INTEGER PRIMARY KEY, payload TEXT)", ct);
        if (!write) return await operation(db, ct);
        await db.BeginTransactionAsync(ct);
        try
        {
            var result = await operation(db, ct);
            ct.ThrowIfCancellationRequested();
            await db.CommitAsync(ct);
            return result;
        }
        catch { await db.RollbackAsync(CancellationToken.None); throw; }
    }, ct);
    private static async Task<KnowledgeWorkspaceState> ReadState(Database db, CancellationToken ct)
    {
        await using var rows = await db.ExecuteAsync("SELECT payload FROM knowledge_state WHERE id = 1", ct);
        return await rows.MoveNextAsync(ct) ? JsonSerializer.Deserialize<KnowledgeWorkspaceState>(rows.Current[0].AsText, Json) ?? throw new InvalidDataException("Missing knowledge state.") : new();
    }
    private static async Task WriteState(Database db, KnowledgeWorkspaceState state, CancellationToken ct)
    {
        await Execute(db, "DELETE FROM knowledge_state", ct);
        await Execute(db, $"INSERT INTO knowledge_state VALUES (1, {Quote(JsonSerializer.Serialize(state, Json))})", ct);
    }
    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
    private static async Task Execute(Database db, string sql, CancellationToken ct) { await using var result = await db.ExecuteAsync(sql, ct); }
}
