using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Knowledge;

public static class SessionKnowledgeAccess
{
    public static async Task<bool> IsEnabledAsync(ISessionKnowledgeProvider? provider, SessionKey session, CallerIdentity caller, CancellationToken ct)
    {
        if (provider is null) return false;
        try { return (await provider.GetSession(session, caller).GetStatusAsync(ct).ConfigureAwait(false)).State is KnowledgeState.Ready or KnowledgeState.Building or KnowledgeState.Stale; }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or System.Text.Json.JsonException)
        { return false; }
    }
}
