using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;
using IronPaw.Desktop;

namespace IronPaw.Desktop.Tests;

[TestClass]
public sealed class KnowledgeGraphViewTests
{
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
