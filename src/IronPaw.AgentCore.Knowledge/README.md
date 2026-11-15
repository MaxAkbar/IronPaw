# IronPaw.AgentCore.Knowledge

Native, local C# and Markdown knowledge graph extraction, immutable query indexes, deterministic Louvain communities, and workspace refresh coordination. Depends on Abstractions and the same Roslyn version used by IronPaw's skill compiler; it does not execute repository code or build targets.

Public contracts live in `IronPaw.AgentCore.Abstractions`. The CSharpDB cache adapter lives in `IronPaw.AgentCore.Persistence.CSharpDb`. CLI, Desktop, and agent tools share the service; task workspaces use independent, read-scoped ephemeral services.

See [knowledge graph setup, evidence, and limits](../../docs/knowledge-graphs.md).
