# Conversation and session knowledge

IronPaw can build a local graph of the selected conversation's committed messages, run status, tool calls/results, and recorded human approvals. It uses the same graph queries and Desktop map as code knowledge. It performs no model-based extraction and does not turn assistant statements into confirmed facts.

## Use the current conversation

In Desktop, set the session key in the usual session field. Open **Knowledge graph**, change **Knowledge source** to **Current conversation**, and choose **Enable**. Enablement is separate for each workspace, session, and caller. Changing the current session clears the previous session's graph and source preview; the new session starts disabled unless you enabled it earlier.

Search for words from the conversation, select a node to read its original evidence, or trace a path between messages, runs, tools, and explicitly mentioned code symbols. The map refreshes from committed receipts while you work. **Potential impact** remains a code-only operation. Run status describes execution state, not independent verification that an objective was achieved.

The CLI supports the same operations without provider credentials:

```powershell
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default enable
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default query "why CSharpDB"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default explain "<node-id-from-query>"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default source "<node-id-from-query>"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default path "<from-node-id>" "<to-node-id>"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default export C:\Temp\IronPaw-session-export
dotnet run --project src/IronPaw.Cli -c Release -- knowledge session default disable
```

Replace `default` with the selected session key. Interactive CLI sessions accept `/knowledge session <session-id> ...`. Standalone commands also accept `--workspace <path>` and `--state-root <path>`. The workspace workflow journal retains its existing exclusive ownership: use the running host's controls when another CLI/Desktop process owns that journal, or close that host before standalone inspection.

## What is indexed

- The accepted request for each matching run.
- Completed model responses, including recorded tool-call requests.
- Original committed tool receipts before prompt-context truncation.
- Requests for human input or approval and their recorded responses.
- Run status and saved final summaries.
- Explicit inline code references and tool-call file paths that resolve to the workspace's existing code graph.

Model/tool receipt IDs remain stable across reopening and workflow replay. New receipts include their recording time. Older receipts without a retained timestamp show that the time is unavailable. Changing run metadata updates the run node's revision; it does not invent a new message identity.

An assistant statement remains an assistant statement. A tool's success flag remains a reported outcome. Only explicit recorded approval responses become approval nodes; ordinary prose is not classified into decisions, preferences, or verified facts. Message roles describe the recorded role, not proof of the speaker's identity or a fresh authorization.

The graph reads the selected workspace's authoritative workflow store, filtered by exact session key and caller ID/owner status. It does not import the prompt's initial transcript, global memories, other sessions, or transcript-only legacy history. Those older transcripts do not establish a reliable workspace/caller association. Uncommitted streaming fragments and incomplete model attempts are not presented as completed messages.

## Agent access and recovery

Enabling the selected conversation lets subsequent new runs use these tools under Coding, Full, or Messaging profiles:

- `session_knowledge_status`
- `session_knowledge_query`
- `session_knowledge_explain`
- `session_knowledge_path`
- `session_knowledge_source`

Session/caller selection comes from the accepted tool-execution context; the model cannot supply another session or caller as arguments. Parent-session identifiers do not widen access. Delegated and commit-isolated agents do not automatically inherit this feature or access to the parent's conversation.

Existing tool allowlists, denylists, and inherited restrictions still apply.

The accepted run records whether session knowledge was enabled when it began. Existing saved runs without that opt-in retain their previous tool catalog on resume, even if you later enable the graph. Disabling the graph stops source access and removes conversation content/counts from the active view. It does not delete the original workflow journal or the on-disk derived cache.

All conversation retrieval is presented to the model as untrusted data. Reading a recorded tool call never executes it, resumes a workflow, or grants permission to repeat its effects. Querying and indexing make no additional provider calls. As with other tools, evidence returned during a model-backed run becomes part of that model's conversation context.

## Bounds and storage

The graph includes at most the latest 200 runs and 2,000 conversation/metadata nodes, with explicit coverage diagnostics when limited. Search excerpts contain at most 4,096 characters per node. Source previews read up to 16,000 original characters, while agent output remains bounded to 12,000 serialized characters. Query results and previews report truncation. Original receipts remain in the workflow journal according to its normal retention policy.

Knowledge-query outputs are omitted from searchable conversation text to prevent recursive indexing of earlier retrieval answers. The call and receipt metadata remain visible. Code links require an existing code graph; conversation retrieval works when code indexing is disabled or unavailable.

Derived caches live under `%LOCALAPPDATA%\IronPaw\state\knowledge\<workspace-id>\sessions\<scope-id>\knowledge.cdb`. The scope ID includes workspace, session, caller ID, and owner status. Cache publication is atomic. Failed authorization/source reconciliation returns no stale conversation content. Exports include message/run references, role metadata, retained timestamps, hashes, and coverage diagnostics; inspect them before sharing.

## Embedding

`SessionKnowledgeProvider` accepts a workspace-bound `IWorkflowStore`, a scope-specific `IKnowledgeGraphStore` factory, and an optional code graph service. `GetSession(sessionKey, caller)` returns a scoped `IKnowledgeGraphService`. `IKnowledgeSourceResolver` retrieves original evidence by typed message/run reference.

For model access, register `SessionKnowledgeTool.CreateAll(provider)` and set `AgentRunRequest.EnableSessionKnowledge` only for a newly authorized run. The property defaults to false and is omitted from old request serialization. `ChatMessage` and existing workflow schema versions are unchanged; receipt recording times are additive optional fields. This first version exposes enable/disable controls to the local application owner and does not implement shared project history or semantic fact extraction.
