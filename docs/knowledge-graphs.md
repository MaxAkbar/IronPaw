# Code knowledge graphs

For committed messages, tool receipts and run history, choose **Current conversation** in the Knowledge graph tab. See [conversation and session knowledge](session-knowledge.md) for enablement and access boundaries.

IronPaw can map a working folder's C# source and Markdown into a local knowledge graph. Use it to find symbols, follow calls and references, inspect possible change impact, and explore related documentation. Indexing and queries use no AI service or embeddings.

## Enable a working folder

In the Windows app, open **Knowledge graph** and choose **Enable**. IronPaw builds the first graph and watches for changes while the app is running. Enablement applies to that folder and is shared with the CLI through local state. A repository cannot enable indexing through its own settings.

From the repository root, the equivalent commands are:

```powershell
dotnet run --project src/IronPaw.Cli -c Release -- knowledge enable
dotnet run --project src/IronPaw.Cli -c Release -- knowledge query "ToolPolicyEvaluator"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge explain "IronPaw.AgentCore.Tools.ToolPolicyEvaluator"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge path "ToolExecutor" "ITool"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge impact "ITool"
dotnet run --project src/IronPaw.Cli -c Release -- knowledge status
```

Packaged CLI users can run `IronPaw.Cli.exe knowledge ...`. Interactive sessions accept `/knowledge ...` with the same commands; put names containing spaces inside double quotes. Standalone commands also accept `--workspace <path>` and `--state-root <path>` and do not require provider credentials.

Use `knowledge refresh` to force a rebuild. `knowledge disable` stops automatic indexing and graph queries, preserving the cache. New hosts reconcile file hashes on opening an enabled workspace. Long-lived CLI/Desktop hosts debounce changes; watcher overflow triggers a complete manifest reconciliation. A one-shot command refreshes a stale graph before querying it.

## Explore and inspect evidence

The Desktop map shows at most 200 nodes and 500 relationships. Search and project, namespace, and community filters narrow the view. Click a node or use the keyboard-accessible **Nodes** table to inspect sources and relationships. Pan with the middle mouse button, scroll, or adjust zoom. **Start path here** records the selected start node; select a destination and choose **Path to selected**. Orange relationships identify the returned path.

**Potential impact** follows reverse calls, references, inheritance, and possible dispatch relationships. **Coverage** lists incomplete bindings and excluded or unreadable inputs. Communities are deterministic Louvain groups based on graph structure; their labels come from connected symbols and do not establish architectural boundaries.

Each relationship has a source path, line, file hash, and provenance:

| Provenance | Meaning |
| --- | --- |
| Syntax | Explicit source structure, such as a declaration or Markdown link |
| Semantic | A symbol or static call target resolved by Roslyn, or a unique explicit documentation reference |
| Inferred | A possible interface implementation or virtual override; the actual runtime receiver is unknown |

Path queries traverse relationships in either direction and preserve their original arrows. They find connections, not necessarily execution paths. Ambiguous names return candidate IDs rather than choosing a target. Use an exact node ID or qualified name to disambiguate.

Default agent results contain at most 50 nodes, 100 edges, two traversal hops, and 12,000 serialized characters. Path searches examine at most eight hops and 50,000 visited nodes. Results explicitly report truncation. Inspect current source before making changes, especially if the graph is stale or the source preview reports a changed hash.

## Agent access and isolated work

Coding and Full profiles expose `knowledge_status`, `knowledge_query`, `knowledge_explain`, `knowledge_path`, and `knowledge_impact`. The reviewer also has access. These tools cannot enable indexing or change its configuration. Existing allowlists, denylists, and inherited policies still apply. Repository-derived output is marked as local content.

Commit-isolated task agents receive an ephemeral graph built only from their own attempt workspace and permitted read paths, when the source workspace has indexing enabled. It is rebuilt before queries to include task edits. Parent graphs and excluded intermediate nodes are not shared with the task. Narrow read grants can therefore produce intentionally incomplete relationships.

## Coverage and limits

The extractor reads project XML as data. It never runs MSBuild, build targets, analyzers, or source generators. It uses available host runtime metadata and indexed project references for semantic binding. Conditional/imported project properties, multi-targeting, third-party references unavailable to the host, generated code, reflection, and dynamic dispatch can leave bindings incomplete. Diagnostics describe these limits; missing relationships are not evidence that a dependency does not exist.

Markdown indexing covers ATX/setext headings, local links, and explicit inline code references. Headings inside fenced code blocks are excluded. Documents with ambiguous symbol references retain diagnostics instead of guessed links. PDFs, Office files, media, model-generated concepts, and cloud integrations are outside this release.

Git inventory honors local and global ignore configuration when Git is available. A plain folder uses local `.gitignore` rules and reports the fallback. Git metadata, generated-output directories, symlinks/junctions, files larger than 2 MiB, and binary content are excluded. An index is limited to 50,000 text files and 64 MiB of input. Skipped inputs appear in coverage diagnostics. Linked source outside the permitted workspace is not read.

## Storage and export

Each workspace has a separate cache at `%LOCALAPPDATA%\IronPaw\state\knowledge\<workspace-id>\knowledge.cdb`. Conversation and workflow databases are unaffected. The cache contains versioned, immutable generations; publication and enablement checks commit atomically. Concurrent hosts coordinate through a sidecar lock. Failed or cancelled refreshes preserve the last completed generation.

Export through the Desktop button or into a new directory:

```powershell
dotnet run --project src/IronPaw.Cli -c Release -- knowledge export C:\Temp\IronPaw-graph-export
```

Exports contain `graph.json` and `GRAPH_REPORT.md`, with schema/extractor versions, source hashes, communities, hubs, diagnostics, and build measurements. Existing export files are not overwritten. Exported paths are relative to the indexed workspace; inspect their contents before sharing.

An unsupported cache schema is rejected without overwriting it. To rebuild a derived cache, close hosts using it, move that workspace's `knowledge.cdb` aside, then enable indexing again. Keep the sidecar lock file in place. An unavailable knowledge cache does not prevent ordinary file-based work.

## Embed the feature

```csharp
using var knowledge = new KnowledgeGraphService(workspaceRoot,
    new CSharpDbKnowledgeGraphStore(KnowledgePaths.DatabasePath(stateRoot, workspaceRoot)));
await knowledge.SetEnabledAsync(true, cancellationToken);
var result = await knowledge.QueryAsync(new KnowledgeQuery("query", "IWorkflowStore"), cancellationToken);
var tools = BuiltInToolFactory.CreateWithKnowledge(workspaceRoot, knowledge);
```

`IKnowledgeExtractor`, `IKnowledgeGraphStore`, and `IKnowledgeGraphService` are independent public interfaces. `MemoryKnowledgeGraphStore` supports ephemeral/library indexes. Existing tool-factory and task-runner entry points retain their original signatures.

## Verification and performance

The knowledge test project covers extraction, refresh equivalence, query limits, access scopes, CSharpDB publication/reopen, cancellation, and watcher reconciliation. CLI and Desktop tests exercise commands and native rendering. A 20-question repository evaluation records source-location retrieval, context size, build time, managed memory, and query latency in `knowledge-retrieval-evaluation.json`.

This offline evaluation is not a controlled comparison of agent task quality or billed tokens. Live provider comparisons remain opt-in under the existing evaluation framework. No Graphify-equivalent token savings or performance improvement is assumed.
