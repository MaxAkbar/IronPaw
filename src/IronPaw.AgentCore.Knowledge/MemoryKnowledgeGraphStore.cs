using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>For library consumers and ephemeral, scope-bound task workspaces.</summary>
public sealed class MemoryKnowledgeGraphStore : IKnowledgeGraphStore
{
    private readonly object _gate = new();
    private KnowledgeWorkspaceState _state = new();
    private KnowledgeSnapshot? _snapshot;
    public Task<KnowledgeWorkspaceState> ReadStateAsync(CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); lock (_gate) return Task.FromResult(_state); }
    public Task<KnowledgeSnapshot?> LoadSnapshotAsync(CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); lock (_gate) return Task.FromResult(_snapshot); }
    public Task<KnowledgeWorkspaceState> SetEnabledAsync(bool enabled, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); lock (_gate) return Task.FromResult(_state = _state with { Revision = _state.Revision + 1, Enabled = enabled }); }
    public Task<bool> TryPublishAsync(KnowledgeSnapshot snapshot, long expectedRevision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_state.Enabled || _state.Revision != expectedRevision) return Task.FromResult(false);
            _snapshot = snapshot;
            _state = _state with { Revision = _state.Revision + 1, Generation = snapshot.Generation };
            return Task.FromResult(true);
        }
    }
}
