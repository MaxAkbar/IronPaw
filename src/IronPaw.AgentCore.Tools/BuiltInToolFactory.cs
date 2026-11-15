using IronPaw.AgentCore.Abstractions;

namespace IronPaw.AgentCore.Tools;

public static class BuiltInToolFactory
{
    public static IReadOnlyList<ITool> CreateWithKnowledge(string workspaceRoot, IKnowledgeGraphService knowledge,
        IEnumerable<ITool>? additionalTools = null, IMemoryStore? memoryStore = null,
        IRunHistoryStore? runHistoryStore = null, IWebBrowserService? webBrowserService = null) =>
        CreateDefault(workspaceRoot, additionalTools, memoryStore, runHistoryStore, webBrowserService)
            .Concat(KnowledgeTool.CreateAll(knowledge)).ToArray();

    public static IReadOnlyList<ITool> CreateDefault(
        string workspaceRoot,
        IEnumerable<ITool>? additionalTools = null,
        IMemoryStore? memoryStore = null,
        IRunHistoryStore? runHistoryStore = null,
        IWebBrowserService? webBrowserService = null)
    {
        var webBrowser = webBrowserService ?? new WebBrowserService();
        var tools = new List<ITool>
        {
            new CurrentTimeTool(),
            new RequestInputTool(),
            new ListFilesTool(workspaceRoot),
            new ReadFileTool(workspaceRoot),
            new WriteFileTool(workspaceRoot),
            new WebNavigateTool(webBrowser),
            new WebExtractStructuredTool(webBrowser)
        };

        if (memoryStore is not null)
        {
            tools.Add(new SaveMemoryTool(memoryStore));
            tools.Add(new RecallMemoryTool(memoryStore));
            tools.Add(new ForgetMemoryTool(memoryStore));
        }

        if (runHistoryStore is not null)
        {
            tools.Add(new ReviewRunsTool(runHistoryStore));
            tools.Add(new ReviewRunDetailTool(runHistoryStore));
        }

        if (additionalTools is not null)
        {
            tools.AddRange(additionalTools);
        }

        return tools;
    }
}
