using System.Collections.Concurrent;
using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

/// <summary>Workspace-bound factory. Tools supply session/caller from the accepted execution
/// context, never from model arguments. Each scope owns a separate cache and enablement flag.</summary>
public sealed class SessionKnowledgeProvider(string workspaceRoot, IWorkflowStore workflows,
    Func<KnowledgeSessionScope, IKnowledgeGraphStore> stores, IKnowledgeGraphService? code = null) : ISessionKnowledgeProvider
{
    private readonly string _workspaceId = KnowledgePaths.WorkspaceId(workspaceRoot);
    private readonly ConcurrentDictionary<KnowledgeSessionScope, SessionKnowledgeGraphService> _views = new();
    public IKnowledgeGraphService GetSession(SessionKey session, CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrWhiteSpace(caller.Id);
        var scope = new KnowledgeSessionScope(_workspaceId, session.Value, caller.Id, caller.IsOwner);
        var view = _views.GetOrAdd(scope, key => new(key, workflows, stores(key), code));
        // Views hold only derived memory, not open DB connections or background workers.
        // Eviction never disposes a view another caller may still be using.
        foreach (var stale in _views.Keys.Where(key => key != scope).Take(Math.Max(0, _views.Count - 32)))
            _views.TryRemove(stale, out _);
        return view;
    }
}
