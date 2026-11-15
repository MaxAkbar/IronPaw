using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using IronPaw.AgentCore.Abstractions;
using IronPaw.AgentCore.Knowledge;

namespace IronPaw.Desktop;

public partial class KnowledgeGraphView : UserControl
{
    private sealed record Choice(string Id, string Label);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private IKnowledgeGraphService? _service;
    private IKnowledgeGraphService? _codeService;
    private ISessionKnowledgeProvider? _sessions;
    private Func<SessionKey>? _sessionKey;
    private string? _selectedSession;
    private string? _root;
    private KnowledgeSnapshot? _snapshot;
    private KnowledgeResult? _query;
    private KnowledgeNode? _selected;
    private string? _pathStart;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _drawing;
    private bool _filtering;
    private bool _polling;
    private int _selectionVersion;
    private Point? _pan;
    private Point _scrollOrigin;
    public KnowledgeGraphView()
    {
        InitializeComponent();
        GraphCanvas.LayoutTransform = new ScaleTransform(GraphZoom.Value, GraphZoom.Value);
        _timer.Tick += async (_, _) => { if (IsVisible && !_polling) await PollAsync(); };
    }
    public void Bind(IKnowledgeGraphService? service, string? workspaceRoot)
        => Bind(service, workspaceRoot, null, null);

    public void Bind(IKnowledgeGraphService? service, string? workspaceRoot, ISessionKnowledgeProvider? sessions, Func<SessionKey>? sessionKey)
    {
        _service = _codeService = service; _root = workspaceRoot; _sessions = sessions; _sessionKey = sessionKey;
        EnableGraph.IsEnabled = service is not null;
        DisableGraph.IsEnabled = RefreshGraph.IsEnabled = ExportGraph.IsEnabled = service is not null;
        if (service is null) GraphStatus.Text = "Knowledge indexing is unavailable in this host.";
    }
    private async void View_OnLoaded(object sender, RoutedEventArgs e) { _timer.Start(); await PollAsync(); }
    private void View_OnUnloaded(object sender, RoutedEventArgs e) { _timer.Stop(); _drawing?.Cancel(); _operation?.Cancel(); }
    private async Task PollAsync()
    {
        if (_polling) return;
        SelectSource();
        if (_service is null) return;
        var service = _service;
        _polling = true;
        try
        {
            var status = await service.GetStatusAsync(CancellationToken.None);
            if (service != _service) return;
            GraphStatus.Text = $"{status.State} · " + (ConversationMode ? $"session {_selectedSession} · " : $"{status.Files} files · ") + $"{status.Nodes} nodes · {status.Edges} relationships" +
                (status.Progress is { } p ? $"\n{p.Activity} ({p.Completed}/{p.Total})" : "") +
                (status.Error is { } error ? "\n" + error : "");
            if (status.State == KnowledgeState.Disabled) GraphStatus.Text += ConversationMode
                ? "\nEnable to index this session's committed messages and tool receipts. No model extraction is used."
                : "\nEnable to map C# and Markdown locally. No model calls are used.";
            EnableGraph.IsEnabled = _operation is null && status.State == KnowledgeState.Disabled;
            DisableGraph.IsEnabled = status.State != KnowledgeState.Disabled;
            RefreshGraph.IsEnabled = _operation is null && status.State != KnowledgeState.Disabled;
            ExportGraph.IsEnabled = status.Generation is not null && status.State != KnowledgeState.Disabled;
            if (status.State == KnowledgeState.Disabled)
            {
                ClearGraph();
            }
            else if (status.Generation is not null && status.Generation != _snapshot?.Generation)
            {
                var snapshot = await service.GetSnapshotAsync(CancellationToken.None);
                if (service != _service) return;
                _snapshot = snapshot;
                _query = null;
                FillFilters();
                GraphCoverage.Text = _snapshot is null ? "" : string.Join(Environment.NewLine, _snapshot.Diagnostics.Select(d => $"{d.Path}: {d.Message}"));
                await DrawAsync();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            if (service != _service) return;
            if (ConversationMode) ClearGraph();
            GraphStatus.Text = "Knowledge graph: " + error.Message;
        }
        finally { _polling = false; }
    }
    private void ClearGraph()
    {
        _drawing?.Cancel(); ++_selectionVersion; _selected = null; _pathStart = null;
        _snapshot = null; _query = null; GraphCanvas.Children.Clear(); GraphNodes.ItemsSource = null;
        GraphCoverage.Clear(); GraphSource.Clear(); GraphCount.Text = "";
    }
    private bool ConversationMode => GraphSourceMode?.SelectedIndex == 1;
    private void SelectSource()
    {
        var session = ConversationMode ? _sessionKey?.Invoke() : null;
        var selected = !ConversationMode ? _codeService : session is { } key ? _sessions?.GetSession(key, CallerIdentity.LocalOwner()) : null;
        if (selected == _service && _selectedSession == session?.Value) return;
        _operation?.Cancel(); ClearGraph();
        _service = selected; _selectedSession = session?.Value;
        GraphTitle.Text = ConversationMode ? "Explore this conversation" : "Explore your code";
        ImpactGraph.IsEnabled = !ConversationMode;
        GraphSearch.ToolTip = ConversationMode ? "Search recorded messages, tool receipts and code references" : "Search symbols, files or a question";
        if (selected is null) GraphStatus.Text = "This knowledge source is unavailable in this host.";
    }
    private async void SourceMode_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GraphCanvas is null || !ReferenceEquals(e.Source, GraphSourceMode)) return;
        SelectSource(); await PollAsync();
    }
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_service is null || _operation is not null) return;
        using var cancellation = new CancellationTokenSource(); _operation = cancellation;
        EnableGraph.IsEnabled = RefreshGraph.IsEnabled = false; CancelGraph.IsEnabled = true;
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) { GraphStatus.Text = "Cancelled. The last completed graph is preserved."; }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or JsonException or TimeoutException)
        { GraphStatus.Text = "Knowledge graph: " + error.Message; }
        finally { _operation = null; CancelGraph.IsEnabled = false; await PollAsync(); }
    }
    private async void Enable_OnClick(object sender, RoutedEventArgs e) => await RunAsync(ct => _service!.SetEnabledAsync(true, ct));
    private async void Disable_OnClick(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        try { if (_service is not null) { await _service.SetEnabledAsync(false, CancellationToken.None); await PollAsync(); } }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or JsonException or TimeoutException)
        { GraphStatus.Text = "Could not disable knowledge indexing: " + error.Message; }
    }
    private async void Refresh_OnClick(object sender, RoutedEventArgs e) => await RunAsync(ct => _service!.RefreshAsync(ct));
    private void Cancel_OnClick(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private async void Export_OnClick(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        var snapshot = _snapshot;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder for graph.json and GRAPH_REPORT.md" };
        if (dialog.ShowDialog() != true) return;
        await RunAsync(async ct =>
        {
            var json = System.IO.Path.Combine(dialog.FolderName, "graph.json");
            var report = System.IO.Path.Combine(dialog.FolderName, "GRAPH_REPORT.md");
            if (File.Exists(json) || File.Exists(report)) throw new IOException("Choose a folder without an existing graph export.");
            await using (var stream = new FileStream(json, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, snapshot, KnowledgePresentation.Json, ct);
            await using var file = new FileStream(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(file, new UTF8Encoding(false));
            await writer.WriteAsync(KnowledgePresentation.Report(snapshot).AsMemory(), ct);
        });
    }
    private async void Search_OnClick(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void Search_OnKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); } }
    private async Task SearchAsync()
    {
        if (_service is null) return;
        await RunAsync(async ct =>
        {
            var service = _service;
            var query = string.IsNullOrWhiteSpace(GraphSearch.Text) ? null : await service.QueryAsync(new("query", GraphSearch.Text, MaxNodes: 200, MaxEdges: 500, MaxChars: 50_000), ct);
            if (service != _service || ct.IsCancellationRequested) return;
            _query = query;
            await DrawAsync();
        });
    }
    private async void Impact_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _service is null) return;
        var service = _service; var selected = _selected.Id;
        await RunAsync(async ct =>
        {
            var query = await service.QueryAsync(new("impact", selected, MaxNodes: 200, MaxEdges: 500, MaxChars: 50_000), ct);
            if (service != _service || ct.IsCancellationRequested) return;
            _query = query; await DrawAsync();
        });
    }
    private void StartPath_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        _pathStart = _selected.Id; GraphCount.Text = "Path start: " + _selected.Name + ". Select a target node.";
    }
    private async void Path_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _service is null || _pathStart is null) { GraphCount.Text = "Choose a start node, then select a target."; return; }
        var service = _service; var from = _pathStart; var to = _selected.Id;
        await RunAsync(async ct =>
        {
            var query = await service.QueryAsync(new("path", From: from, To: to, MaxChars: 50_000), ct);
            if (service != _service || ct.IsCancellationRequested) return;
            _query = query; await DrawAsync();
        });
    }
    private void FillFilters()
    {
        _filtering = true;
        try
        {
            ProjectFilter.ItemsSource = new[] { new Choice("", ConversationMode ? "All runs / projects" : "All projects") }.Concat((_snapshot?.Nodes ?? []).Select(n => n.Project).Where(p => p.Length > 0).Distinct().Order().Select(p => new Choice(p, System.IO.Path.GetFileNameWithoutExtension(p))));
            NamespaceFilter.ItemsSource = new[] { new Choice("", ConversationMode ? "All roles / namespaces" : "All namespaces") }.Concat((_snapshot?.Nodes ?? []).Select(n => n.Namespace).Where(n => n.Length > 0).Distinct().Order().Select(n => new Choice(n, n)));
            CommunityFilter.ItemsSource = new[] { new Choice("", "All communities") }.Concat((_snapshot?.Communities ?? []).OrderByDescending(c => c.Nodes).Select(c => new Choice(c.Id, c.Label)));
            ProjectFilter.SelectedIndex = NamespaceFilter.SelectedIndex = CommunityFilter.SelectedIndex = 0;
        }
        finally { _filtering = false; }
    }
    private async void Filter_OnChanged(object sender, SelectionChangedEventArgs e) { if (!_filtering) await DrawAsync(); }
    private async Task DrawAsync()
    {
        if (_snapshot is null) return;
        _drawing?.Cancel();
        var cancellation = new CancellationTokenSource(); _drawing = cancellation;
        var project = (ProjectFilter.SelectedItem as Choice)?.Id ?? "";
        var space = (NamespaceFilter.SelectedItem as Choice)?.Id ?? "";
        var community = (CommunityFilter.SelectedItem as Choice)?.Id ?? "";
        var available = (_query is null ? _snapshot.Nodes : _query.Nodes.AddRange(_query.Candidates))
            .DistinctBy(n => n.Id).Where(n => (project.Length == 0 || n.Project == project) &&
                (space.Length == 0 || n.Namespace == space) && (community.Length == 0 || n.Community == community))
            .OrderByDescending(n => n.Degree).ThenBy(n => n.Id, StringComparer.Ordinal).ToArray();
        var visible = available.Take(200).ToArray();
        var ids = visible.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var edges = (_query?.Edges ?? _snapshot.Edges).Where(e => ids.Contains(e.From) && ids.Contains(e.To)).Take(500).ToArray();
        try
        {
            var positions = await Task.Run(() => KnowledgeGraphLayout.Calculate(visible, edges, cancellation.Token), cancellation.Token);
            if (_drawing != cancellation || cancellation.IsCancellationRequested) return;
            var minX = positions.Count == 0 ? 0 : positions.Values.Min(p => p.X);
            var minY = positions.Count == 0 ? 0 : positions.Values.Min(p => p.Y);
            Point Position(string id) => new(positions[id].X - minX + 90, positions[id].Y - minY + 40);
            GraphCanvas.Width = positions.Count == 0 ? 400 : Math.Max(400, positions.Values.Max(p => p.X) - minX + 180);
            GraphCanvas.Height = positions.Count == 0 ? 240 : Math.Max(240, positions.Values.Max(p => p.Y) - minY + 80);
            GraphCanvas.Children.Clear();
            foreach (var edge in edges)
            {
                var from = Position(edge.From); var to = Position(edge.To);
                var highlighted = _query is not null && _query.Edges.Any(e => e.Id == edge.Id) && _query.Message?.StartsWith("Shortest", StringComparison.Ordinal) == true;
                var color = highlighted ? Brushes.DarkOrange : edge.Provenance == KnowledgeProvenance.Inferred ? Brushes.DarkViolet : Brushes.SlateGray;
                var line = new System.Windows.Shapes.Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y, Stroke = color,
                    StrokeThickness = highlighted ? 3 : 1, Opacity = 0.7, ToolTip = $"{edge.Kind} · {edge.Provenance}\n{KnowledgePresentation.Citation(edge.Source)}\n{edge.Reason}" };
                if (edge.Provenance == KnowledgeProvenance.Inferred) line.StrokeDashArray = new DoubleCollection([4, 3]);
                GraphCanvas.Children.Add(line);
                var delta = to - from;
                if (delta.Length > 1)
                {
                    delta.Normalize(); var perpendicular = new Vector(-delta.Y, delta.X); var tip = to - delta * 72;
                    GraphCanvas.Children.Add(new Polygon { Points = new PointCollection([tip, tip - delta * 10 + perpendicular * 4, tip - delta * 10 - perpendicular * 4]), Fill = color });
                }
            }
            foreach (var node in visible)
            {
                var point = Position(node.Id);
                var color = new[] { "#DAEAFB", "#D8EEE2", "#EEE0F8", "#FBE8D3", "#F4DBE2", "#DCF0F0" }[Math.Abs(node.Community.Aggregate(0, (hash, c) => (hash * 31 + c) & 0x7fffffff)) % 6];
                var button = new Button { Width = 140, Height = 40, Padding = new Thickness(5), Margin = new Thickness(0),
                    Content = new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), Foreground = Brushes.Black,
                    ToolTip = node.QualifiedName + "\n" + node.Id, Tag = node };
                System.Windows.Automation.AutomationProperties.SetName(button, node.QualifiedName);
                button.Click += (_, _) => { GraphNodes.SelectedItem = node; GraphNodes.ScrollIntoView(node); };
                Canvas.SetLeft(button, point.X - 70); Canvas.SetTop(button, point.Y - 20); GraphCanvas.Children.Add(button);
            }
            GraphNodes.ItemsSource = visible;
            if (GraphScroll.ActualWidth > 0 && GraphScroll.ActualHeight > 0)
                GraphZoom.Value = Math.Clamp(Math.Min((GraphScroll.ActualWidth - 24) / GraphCanvas.Width,
                    (GraphScroll.ActualHeight - 24) / GraphCanvas.Height), GraphZoom.Minimum, 1);
            GraphCount.Text = $"{visible.Length}/{available.Length} nodes · {edges.Length} edges" +
                (available.Length > 200 || _query?.Truncated == true ? " · Limited view; narrow the search" : "") +
                (_query?.Message is { } message ? "\n" + message : "");
        }
        catch (OperationCanceledException) { }
        finally { if (_drawing == cancellation) _drawing = null; cancellation.Dispose(); }
    }
    private async void Node_OnSelected(object sender, SelectionChangedEventArgs e)
    {
        if (GraphNodes.SelectedItem is not KnowledgeNode node || _snapshot is null) return;
        _selected = node;
        var version = ++_selectionVersion;
        var details = new StringBuilder($"{node.QualifiedName}\n{node.Id}\n");
        foreach (var edge in _snapshot.Edges.Where(edge => edge.From == node.Id || edge.To == node.Id).Take(30))
            details.AppendLine($"{edge.From} --{edge.Kind}--> {edge.To} [{edge.Provenance}] {KnowledgePresentation.Citation(edge.Source)}");
        if (node.Sources.FirstOrDefault() is { Reference: not null } conversationSource && _service is IKnowledgeSourceResolver resolver)
        {
            try
            {
                var document = await resolver.ResolveSourceAsync(conversationSource, CancellationToken.None);
                details.AppendLine(document is null ? "\nThe saved source changed or is no longer available in this session." :
                    "\n" + document.Title + "\n\n" + document.Content + (document.Truncated ? "\n[Source preview truncated]" : ""));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or JsonException or TimeoutException)
            { details.AppendLine("Conversation source unavailable: " + error.Message); }
        }
        else if (node.Sources.FirstOrDefault() is { Reference: null } source && _root is not null)
        {
            try
            {
                var path = KnowledgePaths.Resolve(_root, KnowledgePaths.Relative(source.Path));
                if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new IOException("Source exceeds preview limit.");
                var bytes = await File.ReadAllBytesAsync(path);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (hash != source.Sha256) details.AppendLine("\nSource changed since indexing. Refresh to update the graph.");
                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
                var lines = (await reader.ReadToEndAsync()).Replace("\r\n", "\n").Split('\n');
                details.AppendLine($"\n{source.Path}:{source.Line}\n");
                for (var i = Math.Max(0, source.Line - 4); i < Math.Min(lines.Length, source.Line + 8); i++) details.AppendLine($"{i + 1,5} {lines[i]}");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            { details.AppendLine("Source preview unavailable: " + error.Message); }
        }
        if (version == _selectionVersion) GraphSource.Text = details.ToString()[..Math.Min(details.Length, 16_000)];
    }
    private void Zoom_OnChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    { if (GraphCanvas is not null) GraphCanvas.LayoutTransform = new ScaleTransform(e.NewValue, e.NewValue); }
    private void Pan_OnMouseDown(object sender, MouseButtonEventArgs e)
    { if (e.ChangedButton == MouseButton.Middle) { _pan = e.GetPosition(GraphScroll); _scrollOrigin = new(GraphScroll.HorizontalOffset, GraphScroll.VerticalOffset); GraphScroll.CaptureMouse(); e.Handled = true; } }
    private void Pan_OnMouseMove(object sender, MouseEventArgs e)
    { if (_pan is { } origin) { var delta = e.GetPosition(GraphScroll) - origin; GraphScroll.ScrollToHorizontalOffset(_scrollOrigin.X - delta.X); GraphScroll.ScrollToVerticalOffset(_scrollOrigin.Y - delta.Y); } }
    private void Pan_OnMouseUp(object sender, MouseButtonEventArgs e)
    { if (e.ChangedButton == MouseButton.Middle) { _pan = null; GraphScroll.ReleaseMouseCapture(); e.Handled = true; } }
}
