using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FinEduApp;

public partial class StudentWorkspace : UserControl
{
    private const string MemoryEmptyHint = "尚未记录";
    private const string MemoryLoadedHint = "已自动记录";
    private const string MemoryDeletedHint = "已删除";
    private const string MemoryLoadError = "未能加载学习记忆，请检查本地数据。";
    private const string MemoryDeleteError = "未能删除，请检查本地数据后重试。";
    private const string MemoryZeroCount = "共 0 条 · 偏好 0 · 薄弱点 0 · 目标 0 · 笔记 0";

    private static readonly (string Key, string Label, SolidColorBrush Background, SolidColorBrush Foreground)[] KindStyles =
    [
        ("preference", "偏好", Tint(0xE2, 0xF2, 0xEE), Tint(0x00, 0x6C, 0x63)),
        ("weakness", "薄弱点", Tint(0xFA, 0xE9, 0xE3), Tint(0x9C, 0x3A, 0x27)),
        ("goal", "目标", Tint(0xE7, 0xEF, 0xFA), Tint(0x24, 0x55, 0x8C)),
        ("note", "笔记", Tint(0xEE, 0xF1, 0xF2), Tint(0x4E, 0x64, 0x6D)),
    ];
    private static readonly SolidColorBrush MemoryCardBrush = Tint(0xF8, 0xFB, 0xFC);

    private Backend? service;
    private string? owner;
    // A single Backend instance is reused across sign-ins. Bind reads and deletes to this connection's user.
    private bool Current => service is { IsStudent: true, AuthLost: false } && owner == service.Username;
    private CancellationToken token;
    private int session, request, pageEnd, selected, memoryRequest;
    private CancellationTokenSource? memoryLoad;
    private StudyRound[] rounds = [];
    private MemoryEntry[] memories = [];
    private bool busy;
    internal event Action<string>? PreviewChanged;
    internal event Action? Back;

    public StudentWorkspace() => InitializeComponent();

    internal void Connect(Backend? backend, CancellationToken ct)
    {
        session++;
        request++;
        memoryRequest++;
        memoryLoad?.Cancel();
        memoryLoad?.Dispose();
        memoryLoad = null;
        service = backend;
        owner = backend?.Username;
        token = ct;
        pageEnd = selected = 0;
        rounds = [];
        memories = [];
        busy = false;
        StudyCount.Text = TrendLabel.Text = ReportBody.Text = RoundTime.Text = RoundFeedback.Text = "";
        RoundTitle.Text = "本轮详情";
        ReportTitle.Text = "AI 阶段评价";
        RoundTopics.Text = RoundMistakes.Text = "暂无记录";
        ReportState.Text = "";
        MemoryList.Items.Clear();
        MemoryCount.Text = MemoryZeroCount;
        MemoryEmpty.Visibility = Visibility.Collapsed;
        SetMemoryStatus(MemoryEmptyHint);
        Older.IsEnabled = Newer.IsEnabled = false;
        FeedbackPanel.Visibility = Visibility.Collapsed;
        EmptyTrend.Visibility = Visibility.Visible;
        Trend.Children.Clear();
        PreviewChanged?.Invoke("每 5 次成绩生成阶段评价");
        if (backend != null) Refresh(0, reloadMemories: true);
    }

    internal async void Refresh(int end = 0, bool reloadMemories = false)
    {
        if (!Current || service is not { } api) return;
        var id = ++request;
        var ct = token;
        // Polling only watches the report job; reload memories only when the caller knows they changed.
        if (reloadMemories) _ = LoadMemoriesAsync();
        try
        {
            do
            {
                var data = await api.Workspace(end, ct);
                if (id != request || ct.IsCancellationRequested || !Current) return;
                if (pageEnd != end || rounds.LastOrDefault()?.Number != data.Rounds.LastOrDefault()?.Number)
                {
                    rounds = data.Rounds;
                    pageEnd = end;
                    if (rounds.Length > 0) SelectRound(rounds[^1]);
                }
                StudyCount.Text = $"共 {data.Total} 次成绩";
                Older.IsEnabled = rounds.FirstOrDefault()?.Number > 1;
                Newer.IsEnabled = rounds.LastOrDefault()?.Number < data.Total;
                EmptyTrend.Visibility = rounds.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (rounds.Length > 0)
                    TrendLabel.Text = $"均分 {rounds.Average(r => r.Score):0.#}   ·   点击分数查看该轮";

                var remaining = 5 - data.Total % 5;
                ReportState.Text = data.Generating ? "新评价生成中…" :
                    (data.Total / 5 * 5 > data.ReportEnd ? "上次未生成新评价。 " : "") + $"再记录 {remaining} 次生成下一份评价";
                if (data.ReportEnd > 0)
                {
                    ReportTitle.Text = $"AI 阶段评价  ·  第 {data.ReportEnd - 4}–{data.ReportEnd} 次";
                    if (ReportBody.Text != data.Report) ReportBody.Text = data.Report;
                }
                else ReportBody.Text = "每 5 次有效成绩，AI 会结合这 5 次的知识点和错题给出复习建议。";
                PreviewChanged?.Invoke(data.ReportEnd > 0 ? data.Report.ReplaceLineEndings(" ")
                    .Replace("**", "").Replace("`", "").TrimStart('#', '*', ' ') :
                    $"已记录 {data.Total} 次 · {ReportState.Text}");
                if (!data.Generating) return;
                await Task.Delay(1500, ct);
            } while (id == request && Current);
        }
        catch (Exception ex) when (id == request && !ct.IsCancellationRequested)
        {
            ReportState.Text = ex is ServiceError ? ex.Message : "暂时无法读取，请重新打开最近状态。";
        }
        catch (Exception) when (id != request || ct.IsCancellationRequested) { }
    }

    private void SelectRound(StudyRound row)
    {
        selected = row.Number;
        RoundTitle.Text = $"第 {row.Number} 次  ·  {row.Score:0.##} 分";
        RoundTime.Text = row.Time.LocalDateTime.ToString("yyyy.MM.dd   HH:mm");
        RoundTopics.Text = string.Join("   /   ", row.Topics);
        RoundMistakes.Text = row.Mistakes.Length == 0 ? "本轮没有错题" : string.Join("\n\n", row.Mistakes);
        FeedbackPanel.Visibility = Visibility.Visible;
        FeedbackPanel.IsExpanded = false;
        RoundFeedback.Text = row.Feedback;
        DetailScroll.ScrollToTop();
        DrawChart();
    }

    private void DrawChart()
    {
        Trend.Children.Clear();
        var width = Trend.ActualWidth;
        if (rounds.Length == 0 || width < 100) return;
        var teal = (Brush)FindResource("Teal");
        var muted = (Brush)FindResource("Muted");
        void Place(FrameworkElement child, double left, double top)
        {
            Canvas.SetLeft(child, left);
            Canvas.SetTop(child, top);
            Trend.Children.Add(child);
        }
        foreach (var mark in new[] { 0, 50, 100 })
        {
            var y = 130 - mark;
            Place(new Line { X2 = width - 44, Stroke = (Brush)FindResource("Line") }, 32, y);
            Place(new TextBlock { Text = $"{mark}", Foreground = muted, FontSize = 11 }, 0, y - 8);
        }
        var line = new Polyline { Stroke = teal, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
        Trend.Children.Add(line);
        for (var i = 0; i < rounds.Length; i++)
        {
            var row = rounds[i];
            var x = rounds.Length == 1 ? width / 2 : 54 + i * (width - 82) / (rounds.Length - 1);
            var y = 130 - row.Score;
            line.Points.Add(new Point(x, y));
            var active = selected == row.Number;
            var label = $"第 {row.Number} 次，{row.Score:0.##} 分";
            var dot = new Button { Width = 52, Height = 38, Background = Brushes.Transparent,
                BorderThickness = default, Padding = default, ToolTip = label };
            var group = new StackPanel();
            group.Children.Add(new TextBlock { Text = $"{row.Score:0.##}", FontSize = 12, Foreground = teal,
                FontWeight = active ? FontWeights.Bold : FontWeights.Normal, HorizontalAlignment = HorizontalAlignment.Center });
            group.Children.Add(new Ellipse { Width = 12, Height = 12, Stroke = teal, StrokeThickness = 2.5,
                Fill = active ? teal : Brushes.White });
            dot.Content = group;
            AutomationProperties.SetAutomationId(dot, $"Grade_{row.Number}");
            AutomationProperties.SetName(dot, label);
            dot.Click += (_, _) => { if (Current && rounds.Any(r => ReferenceEquals(r, row))) SelectRound(row); };
            Place(dot, x - 26, y - 27);
            Place(new TextBlock { Text = $"第{row.Number}次", FontSize = 11, Foreground = active ? teal : muted,
                Width = 54, TextAlignment = TextAlignment.Center }, x - 27, 142);
        }
    }

    private static SolidColorBrush Tint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Replaces any in-flight memory request and links the new one to the workspace lifetime.</summary>
    private CancellationToken BeginMemoryRequest()
    {
        memoryLoad?.Cancel();
        memoryLoad?.Dispose();
        memoryLoad = CancellationTokenSource.CreateLinkedTokenSource(token);
        return memoryLoad.Token;
    }

    private async Task LoadMemoriesAsync()
    {
        if (service is not { } api) return;
        var version = session;
        var id = ++memoryRequest;
        var ct = BeginMemoryRequest();
        try
        {
            var data = await api.Memories(ct);
            if (version != session || id != memoryRequest || ct.IsCancellationRequested || !Current) return;
            ApplyMemories(data);
            SetMemoryStatus(memories.Length == 0 ? MemoryEmptyHint : MemoryLoadedHint);
        }
        catch (Exception) when (version == session && id == memoryRequest && !ct.IsCancellationRequested)
        {
            ShowMemoryLoadFailure();
        }
        catch (Exception) { }
        finally
        {
            if (id == memoryRequest)
            {
                memoryLoad?.Dispose();
                memoryLoad = null;
            }
        }
    }

    /// <summary>Re-reads the memory list after a delete. Keeps the current status text when it succeeds.</summary>
    private async Task ReloadMemoriesAsync(int version)
    {
        if (version != session || !Current || service is not { } api) return;
        var id = ++memoryRequest;
        var ct = BeginMemoryRequest();
        try
        {
            var data = await api.Memories(ct);
            if (version != session || id != memoryRequest || ct.IsCancellationRequested || !Current) return;
            ApplyMemories(data);
        }
        catch (Exception) when (version == session && id == memoryRequest && !ct.IsCancellationRequested)
        {
            ShowMemoryLoadFailure();
        }
        catch (Exception) { }
        finally
        {
            if (id == memoryRequest)
            {
                memoryLoad?.Dispose();
                memoryLoad = null;
            }
        }
    }

    private void ShowMemoryLoadFailure()
    {
        memories = [];
        MemoryList.Items.Clear();
        MemoryCount.Text = "";
        MemoryEmpty.Visibility = Visibility.Collapsed;
        SetMemoryStatus(MemoryLoadError);
    }

    /// <summary>Sets the short status line; the full automatic-recording hint lives in MemoryHint.</summary>
    private void SetMemoryStatus(string text)
    {
        MemoryStatus.Text = text;
    }

    private void ApplyMemories(MemoryList data)
    {
        memories = data.Entries ?? [];
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (data.ByKind != null)
            foreach (var pair in data.ByKind) counts[pair.Key] = pair.Value;
        int Count(string key) => counts.TryGetValue(key, out var value) ? value : 0;
        var total = data.Total > 0 ? data.Total : memories.Length;
        MemoryCount.Text = $"共 {total} 条 · 偏好 {Count("preference")} · 薄弱点 {Count("weakness")} · 目标 {Count("goal")} · 笔记 {Count("note")}";
        RenderMemories();
        MemoryEmpty.Visibility = memories.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string DeleteName(string content)
    {
        var flat = string.Join(" ", (content ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flat.Length == 0) return "删除记忆";
        return "删除记忆：" + (flat.Length <= 16 ? flat : flat[..16] + "…");
    }

    private static (string Key, string Label, SolidColorBrush Background, SolidColorBrush Foreground) KindStyle(string? kind)
    {
        foreach (var style in KindStyles)
            if (string.Equals(style.Key, kind, StringComparison.OrdinalIgnoreCase)) return style;
        return KindStyles[3];
    }

    private static string MemoryMeta(MemoryEntry memory)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(memory.Source)) parts.Add(memory.Source.Trim());
        if (DateTimeOffset.TryParse(memory.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var when))
            parts.Add(when.ToLocalTime().ToString("MM-dd HH:mm"));
        return string.Join(" · ", parts);
    }

    private void RenderMemories()
    {
        MemoryList.Items.Clear();
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var line = (Brush)FindResource("Line");
        var teal = (Brush)FindResource("Teal");
        foreach (var memory in memories)
        {
            var style = KindStyle(memory.Kind);
            var label = string.IsNullOrWhiteSpace(memory.KindLabel) ? style.Label : memory.KindLabel.Trim();
            var header = new WrapPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 1, 7, 2),
                Background = style.Background, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = style.Foreground },
            });
            if (!string.IsNullOrWhiteSpace(memory.Subject))
                header.Children.Add(new TextBlock
                {
                    Text = memory.Subject.Trim(), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = teal,
                    Margin = new Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                });
            if (memory.Tags is { Length: > 0 })
            {
                var tags = string.Join("  ", memory.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => "#" + t.Trim()));
                if (tags.Length > 0)
                    header.Children.Add(new TextBlock
                    {
                        Text = tags, FontSize = 11, Foreground = muted, Margin = new Thickness(8, 2, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
            }
            var meta = MemoryMeta(memory);
            if (meta.Length > 0)
                header.Children.Add(new TextBlock
                {
                    Text = meta, FontSize = 11, Foreground = muted, Margin = new Thickness(10, 2, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });

            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(new TextBlock
            {
                Text = memory.Content, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 19, Foreground = ink,
                Margin = new Thickness(0, 4, 0, 0),
            });
            if (!string.IsNullOrWhiteSpace(memory.Evidence))
                body.Children.Add(new TextBlock
                {
                    Text = "依据：" + memory.Evidence.Trim(), FontSize = 11, TextWrapping = TextWrapping.Wrap, LineHeight = 16,
                    Foreground = muted, Margin = new Thickness(0, 2, 0, 0),
                });

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(body);
            var remove = new Button
            {
                Content = "删除", Style = (Style)FindResource("DangerCompact"), Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top, Tag = memory, ToolTip = "删除这条学习记忆",
            };
            AutomationProperties.SetAutomationId(remove, $"MemoryDelete_{memory.Id}");
            AutomationProperties.SetName(remove, DeleteName(memory.Content));
            remove.Click += DeleteMemory;
            Grid.SetColumn(remove, 1);
            if (service?.Offline != true) row.Children.Add(remove);
            MemoryList.Items.Add(new Border
            {
                Background = MemoryCardBrush, BorderBrush = line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 7, 11, 7),
                Margin = new Thickness(0, 0, 0, 4), Child = row,
            });
        }
    }

    private async void DeleteMemory(object sender, RoutedEventArgs e)
    {
        if (service is not { } api || busy || !Current) return;
        if (sender is not Button { Tag: MemoryEntry memory } || string.IsNullOrEmpty(memory.Id) ||
            !memories.Any(item => ReferenceEquals(item, memory))) return;
        var version = session;
        busy = true;
        try
        {
            await api.DeleteMemory(memory.Id, token);
            if (version != session || !Current) return;
            SetMemoryStatus(MemoryDeletedHint);
            await ReloadMemoriesAsync(version);
        }
        catch (Exception) when (version == session && !token.IsCancellationRequested)
        {
            SetMemoryStatus(MemoryDeleteError);
            await ReloadMemoriesAsync(version);
        }
        catch (Exception) { }
        finally
        {
            if (version == session) busy = false;
        }
    }

    private void ResizeChart(object sender, SizeChangedEventArgs e) => DrawChart();
    private void ShowOlder(object sender, RoutedEventArgs e) => Refresh(rounds[0].Number - 1);
    private void ShowNewer(object sender, RoutedEventArgs e) => Refresh(rounds[^1].Number + 10, reloadMemories: true);
    private void GoBack(object sender, RoutedEventArgs e) => Back?.Invoke();
    /// <summary>Back target label: 返回今日学习 for online students, 返回对话 for offline sessions.</summary>
    internal void SetBackLabel(string text)
    {
        BackToTasks.Content = text;
        System.Windows.Automation.AutomationProperties.SetName(BackToTasks, text);
    }
}
