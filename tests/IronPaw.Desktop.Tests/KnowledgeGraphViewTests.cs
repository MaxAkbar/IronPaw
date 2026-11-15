using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.AgentCore.Persistence.CSharpDb;
using IronPaw.Desktop;

namespace IronPaw.Desktop.Tests;

[TestClass]
[DoNotParallelize] // WPF pack resources are shared across the test dispatchers.
public sealed class KnowledgeGraphViewTests
{
    [TestMethod]
    public Task ADelayedPathCannotRestoreAnotherSessionsNodesAndRevokedSourcesClearTheView() => Sta(() =>
    {
        var first = new HeldGraph("first"); var second = new HeldGraph("second");
        var selected = new SessionKey("first");
        var view = new KnowledgeGraphView(); view.Bind(null, null, new HeldProvider(first, second), () => selected);
        var window = new Window { Content = view, Width = 760, Height = 950, Left = -10000, Top = -10000,
            ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show(); ((ComboBox)view.FindName("GraphSourceMode")).SelectedIndex = 1;
            var nodes = (DataGrid)view.FindName("GraphNodes");
            Wait(() => nodes.Items.Count == 2);
            nodes.SelectedItem = nodes.Items[0];
            Buttons(view).Single(button => Equals(button.Content, "Start path here")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            nodes.SelectedItem = nodes.Items[1];
            Buttons(view).Single(button => Equals(button.Content, "Path to selected")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => first.QueryStarted.Task.IsCompleted);
            selected = new("second");
            Wait(() => nodes.Items.OfType<KnowledgeNode>().Count(n => n.Project == "second") == 2);
            // Simulate an already-completed backend result whose UI continuation arrives after the switch.
            first.Result.SetResult(new(first.Status, first.Snapshot.Nodes, [], []));
            Wait(() => !((Button)view.FindName("CancelGraph")).IsEnabled);
            Assert.IsTrue(nodes.Items.OfType<KnowledgeNode>().All(n => n.Project == "second"));
            second.Revoked = true;
            Wait(() => ((TextBlock)view.FindName("GraphStatus")).Text.Contains("fixture-revoked", StringComparison.Ordinal));
            Assert.AreEqual(0, nodes.Items.Count);
            Assert.AreEqual("", ((TextBox)view.FindName("GraphSource")).Text);
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task ConversationModeShowsMessageEvidenceAndClearsItWhenTheCurrentSessionChanges() => Sta(() =>
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-session-view-").FullName;
        using var workflows = Task.Run(() => CSharpDbWorkflowStore.OpenAsync(Path.Combine(root, "workflows.cdb"))).GetAwaiter().GetResult();
        var now = DateTimeOffset.UtcNow; var caller = CallerIdentity.LocalOwner();
        var request = new AgentRunRequest(new("first"), "We chose CSharpDB for reliable receipts.", "local", "fixture", new(ToolProfile.Coding), caller);
        Task.Run(() => workflows.CreateAsync(new("one", "one", null, "task", request, now, now), default)).GetAwaiter().GetResult();
        var provider = new SessionKnowledgeProvider(root, workflows, _ => new MemoryKnowledgeGraphStore());
        Task.Run(() => provider.GetSession(new("first"), caller).SetEnabledAsync(true, default)).GetAwaiter().GetResult();
        var selected = new SessionKey("first");
        var view = new KnowledgeGraphView(); view.Bind(null, root, provider, () => selected);
        var window = new Window { Content = view, Width = 760, Height = 950, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show(); ((ComboBox)view.FindName("GraphSourceMode")).SelectedIndex = 1;
            var nodes = (DataGrid)view.FindName("GraphNodes"); Wait(() => nodes.Items.OfType<KnowledgeNode>().Any(n => n.Kind == "message"));
            nodes.SelectedItem = nodes.Items.OfType<KnowledgeNode>().Single(n => n.Sources[0].Reference?.Role == ChatRole.User);
            Wait(() => ((TextBox)view.FindName("GraphSource")).Text.Contains("reliable receipts", StringComparison.Ordinal));
            Assert.IsFalse(((Button)view.FindName("ImpactGraph")).IsEnabled);
            var evidence = Environment.GetEnvironmentVariable("IRONPAW_KNOWLEDGE_UI_EVIDENCE");
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                Directory.CreateDirectory(evidence); window.UpdateLayout();
                var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(view); var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(evidence, "session-knowledge.png")); png.Save(file);
            }
            selected = new("second");
            Wait(() => ((TextBlock)view.FindName("GraphStatus")).Text.Contains("session second", StringComparison.Ordinal));
            Assert.AreEqual(0, nodes.Items.Count); Assert.IsFalse(((TextBox)view.FindName("GraphSource")).Text.Contains("CSharpDB", StringComparison.Ordinal));
        }
        finally { window.Close(); Task.Run(workflows.Dispose).GetAwaiter().GetResult(); Directory.Delete(root, true); }
    });

    [TestMethod]
    public Task RealGraphCanRenderFilterPreviewAndDisableWithoutBlockingTheDispatcher() => Sta(() =>
    {
        var root = Directory.CreateTempSubdirectory("IronPaw-knowledge-view-").FullName;
        File.WriteAllText(Path.Combine(root, "Source.cs"), "namespace Example; public interface IWorker { void Run(); } public class Worker : IWorker { public void Run() => Finish(); public void Finish() { } }");
        using var service = new KnowledgeGraphService(root, new MemoryKnowledgeGraphStore(), watch: false);
        Task.Run(() => service.SetEnabledAsync(true, default)).GetAwaiter().GetResult();
        var view = new KnowledgeGraphView(); view.Bind(service, root);
        var window = new Window { Content = view, Width = 760, Height = 950, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var nodes = (DataGrid)view.FindName("GraphNodes");
            Wait(() => nodes.Items.Count > 0);
            Assert.IsLessThanOrEqualTo(200, nodes.Items.Count);
            var canvas = (Canvas)view.FindName("GraphCanvas");
            Assert.IsTrue(canvas.Children.OfType<Button>().Any());
            nodes.SelectedItem = nodes.Items.OfType<KnowledgeNode>().First(n => n.QualifiedName == "Example.Worker.Run()");
            Wait(() => ((TextBox)view.FindName("GraphSource")).Text.Contains("Source.cs:1", StringComparison.Ordinal));
            Assert.Contains("dispatches_to", ((TextBox)view.FindName("GraphSource")).Text);
            var namespaces = (ComboBox)view.FindName("NamespaceFilter");
            namespaces.SelectedItem = namespaces.Items.Cast<object>().First(item => (string?)item.GetType().GetProperty("Id")?.GetValue(item) == "Example");
            Wait(() => nodes.Items.OfType<KnowledgeNode>().All(n => n.Namespace == "Example"));
            namespaces.SelectedIndex = 0;
            Wait(() => canvas.Children.OfType<Button>().Any());
            var evidence = Environment.GetEnvironmentVariable("IRONPAW_KNOWLEDGE_UI_EVIDENCE");
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                Directory.CreateDirectory(evidence);
                window.UpdateLayout();
                var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(view); var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(evidence, "knowledge-graph.png")); png.Save(file);
            }
            ((Button)view.FindName("DisableGraph")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => ((TextBlock)view.FindName("GraphStatus")).Text.StartsWith("Disabled", StringComparison.Ordinal));
            Assert.AreEqual(0, nodes.Items.Count);
        }
        finally { window.Close(); Directory.Delete(root, true); }
    });
    [TestMethod]
    public void LayoutIsBoundedDeterministicAndCancellable()
    {
        var nodes = Enumerable.Range(0, 20).Select(i => new KnowledgeNode(i.ToString(), "type", "N" + i, "N" + i, "", "", [])).ToArray();
        var first = KnowledgeGraphLayout.Calculate(nodes, [], default);
        var second = KnowledgeGraphLayout.Calculate(nodes, [], default);
        CollectionAssert.AreEqual(first.Values.ToArray(), second.Values.ToArray());
        Assert.IsTrue(first.Values.All(p => p.X is >= 90 and <= 1510 && p.Y is >= 30 and <= 970));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => KnowledgeGraphLayout.Calculate(nodes, [], cancellation.Token));
        Assert.Throws<ArgumentException>(() => KnowledgeGraphLayout.Calculate(Enumerable.Repeat(nodes[0], 201).ToArray(), [], default));
    }
    private sealed class HeldProvider(HeldGraph first, HeldGraph second) : ISessionKnowledgeProvider
    {
        public IKnowledgeGraphService GetSession(SessionKey session, CallerIdentity caller) => session.Value == "first" ? first : second;
    }
    private sealed class HeldGraph(string session) : IKnowledgeGraphService
    {
        public KnowledgeStatus Status { get; } = new(KnowledgeState.Ready, "workspace", session, DateTimeOffset.UtcNow, 0, 2, 0);
        public KnowledgeSnapshot Snapshot { get; } = new(1, "fixture", "workspace", session, DateTimeOffset.UtcNow, [],
            [new(session + ":a", "message", "A", "A", session, "User", []), new(session + ":b", "message", "B", "B", session, "Assistant", [])],
            [], [], [], new(0, 0, 0));
        public bool Revoked { get; set; }
        public TaskCompletionSource QueryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<KnowledgeResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SetEnabledAsync(bool enabled, CancellationToken ct) => Task.CompletedTask;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<KnowledgeStatus> GetStatusAsync(CancellationToken ct) => Revoked ? throw new UnauthorizedAccessException("fixture-revoked") : Task.FromResult(Status);
        public Task<KnowledgeSnapshot?> GetSnapshotAsync(CancellationToken ct) => Task.FromResult<KnowledgeSnapshot?>(Snapshot);
        public Task<KnowledgeResult> QueryAsync(KnowledgeQuery query, CancellationToken ct) { QueryStarted.SetResult(); return Result.Task; }
    }
    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is Button button) yield return button;
            foreach (var descendant in Buttons(child)) yield return descendant;
        }
    }
    private static Task Sta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { action(); completion.SetResult(); } catch (Exception error) { completion.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return completion.Task;
    }
    private static void Wait(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Knowledge graph UI did not settle.");
            var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame); Thread.Sleep(20);
        }
    }
}
