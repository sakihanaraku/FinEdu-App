using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

// 4B 原位增强：原版整理本内的可折叠目录 + 阅读布局。
// 与筛选栏共用同一组条件，经 /round2/refs/notebook/outline 由服务端按同一条件读取全部页；
// 阅读卡片默认只显示科目/知识点/正文，备注、掌握、标签按需展开；收起目录不重建阅读列表，阅读位置不丢失。
public partial class MainWindow
{
    private bool notebookReadingMode = true;
    private bool notebookDirectoryCollapsed;
    private bool notebookDirectoryCompact;
    private const double NotebookCompactDirectoryWidth = 520;
    private const double NotebookDirectoryWidth = 238;
    private readonly HashSet<string> notebookExtrasOpen = new();
    private ScrollViewer? notebookCardsScroll;
    private Grid? notebookReadingGrid;
    private ColumnDefinition? notebookDirectoryColumn;
    private Border? notebookReadingDirectoryHost;
    private StackPanel? notebookReadingDirectory;
    private StackPanel? notebookReadingList;
    private ScrollViewer? notebookReadingScroll;
    private TextBlock? notebookReadingCount;
    private TextBlock? notebookReadingStatus;
    private Button? notebookDirectoryToggleButton;
    private Button? notebookReadingModeButton;
    private int notebookReadingVersion;

    private FrameworkElement NotebookBuildReadingHost()
    {
        notebookReadingGrid = new Grid { Visibility = Visibility.Collapsed };
        notebookDirectoryColumn = new ColumnDefinition { Width = new GridLength(NotebookDirectoryWidth) };
        notebookReadingGrid.ColumnDefinitions.Add(notebookDirectoryColumn);
        notebookReadingGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        notebookReadingGrid.SizeChanged += NotebookReadingGridSizeChanged;

        notebookReadingDirectoryHost = new Border
        {
            Background = StudyNoteBrush("#F5FAF9"), BorderBrush = StudyNoteBrush("#D8E7E4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var dirStack = new StackPanel();
        dirStack.Children.Add(new TextBlock { Text = "目录", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#173A36") });
        dirStack.Children.Add(new TextBlock { Text = "与右侧正文同一筛选条件，统计自全部页", FontSize = 11.5, Foreground = StudyNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        notebookReadingDirectory = new StackPanel();
        dirStack.Children.Add(notebookReadingDirectory);
        var dirScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = dirStack };
        notebookReadingDirectoryHost.Child = dirScroll;
        Grid.SetColumn(notebookReadingDirectoryHost, 0);
        notebookReadingGrid.Children.Add(notebookReadingDirectoryHost);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var topBar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        notebookDirectoryToggleButton = StudyNoteButton("收起目录");
        AutomationProperties.SetAutomationId(notebookDirectoryToggleButton, "NotebookDirectoryToggle");
        AutomationProperties.SetName(notebookDirectoryToggleButton, "收起或展开整理本目录");
        notebookDirectoryToggleButton.Click += NotebookDirectoryToggleClick;
        DockPanel.SetDock(notebookDirectoryToggleButton, Dock.Left);
        notebookReadingCount = new TextBlock { FontSize = 12, Foreground = StudyNoteBrush("#5B706D"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
        topBar.Children.Add(notebookDirectoryToggleButton);
        topBar.Children.Add(notebookReadingCount);
        Grid.SetRow(topBar, 0);
        right.Children.Add(topBar);

        notebookReadingScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) };
        var body = new StackPanel();
        notebookReadingList = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        notebookReadingStatus = new TextBlock { FontSize = 12.5, Foreground = StudyNoteBrush("#8A4B2A"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8) };
        body.Children.Add(notebookReadingStatus);
        body.Children.Add(notebookReadingList);
        notebookReadingScroll.Content = body;
        Grid.SetRow(notebookReadingScroll, 1);
        right.Children.Add(notebookReadingScroll);
        Grid.SetColumn(right, 1);
        notebookReadingGrid.Children.Add(right);
        return notebookReadingGrid;
    }

    private void NotebookApplyReadingMode()
    {
        if (notebookCardsScroll != null) notebookCardsScroll.Visibility = notebookReadingMode ? Visibility.Collapsed : Visibility.Visible;
        if (notebookReadingGrid != null) notebookReadingGrid.Visibility = notebookReadingMode ? Visibility.Visible : Visibility.Collapsed;
        if (notebookReadingModeButton != null)
        {
            notebookReadingModeButton.Content = notebookReadingMode ? "卡片编辑" : "目录阅读";
            AutomationProperties.SetName(notebookReadingModeButton, notebookReadingMode ? "切换到卡片编辑视图" : "切换到目录阅读视图");
        }
        NotebookApplyDirectoryState();
    }

    private void NotebookApplyDirectoryState()
    {
        // At a narrow (about 300 DIP) view the fixed 238 directory left no room for the body, so
        // the directory auto-collapses; the expand button stays in the body's top bar and still
        // lets the student open the directory explicitly (capped so some body remains visible).
        var compactExpanded = notebookDirectoryCompact && !notebookDirectoryCollapsed;
        var width = notebookReadingGrid?.ActualWidth ?? 0;
        var directoryWidth = !compactExpanded ? NotebookDirectoryWidth
            : width > 0 ? Math.Min(NotebookDirectoryWidth, Math.Max(0, width - 130)) : NotebookDirectoryWidth;
        if (notebookDirectoryColumn != null)
            notebookDirectoryColumn.Width = notebookDirectoryCollapsed ? new GridLength(0) : new GridLength(directoryWidth);
        if (notebookReadingDirectoryHost != null) notebookReadingDirectoryHost.Visibility = notebookDirectoryCollapsed ? Visibility.Collapsed : Visibility.Visible;
        if (notebookDirectoryToggleButton != null) notebookDirectoryToggleButton.Content = notebookDirectoryCollapsed ? "展开目录" : "收起目录";
    }

    private void NotebookReadingGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width > 0 && e.NewSize.Width < NotebookCompactDirectoryWidth;
        if (compact == notebookDirectoryCompact) return;
        notebookDirectoryCompact = compact;
        // Entering compact width auto-collapses the directory; leaving it restores the normal
        // directory column. The reading list itself is never rebuilt and keeps its scroll offset.
        notebookDirectoryCollapsed = compact;
        NotebookApplyDirectoryState();
    }

    private async void NotebookReadingModeClick(object sender, RoutedEventArgs e)
    {
        if (!NotebookActive) return;
        notebookReadingMode = !notebookReadingMode;
        NotebookApplyReadingMode();
        if (notebookReadingMode) await NotebookRefreshReadingAsync();
        else NotebookRenderCards();
    }

    // 只切换目录列的宽度与可见性：不重建 notebookReadingList，也不触碰 notebookReadingScroll 的滚动偏移。
    private void NotebookDirectoryToggleClick(object sender, RoutedEventArgs e)
    {
        notebookDirectoryCollapsed = !notebookDirectoryCollapsed;
        NotebookApplyDirectoryState();
    }

    private void NotebookReadingReset()
    {
        notebookReadingVersion++;
        notebookLastOutline = null;
        notebookExtrasOpen.Clear();
        notebookReadingList?.Children.Clear();
        notebookReadingDirectory?.Children.Clear();
        if (notebookReadingCount != null) notebookReadingCount.Text = "";
        if (notebookReadingStatus != null) notebookReadingStatus.Text = "";
    }

    private static JsonElement? NrObj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private async Task NotebookRefreshReadingAsync()
    {
        if (!NotebookActive || !notebookReadingMode) return;
        var epoch = notebookEpoch;
        var version = ++notebookReadingVersion;
        var subject = (notebookSubject?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllSubjects;
        var mastery = (notebookMasteryFilter?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllMastery;
        var tag = (notebookTagFilter?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllTags;
        var sort = (notebookSort?.SelectedItem as StudyNoteChoice)?.Value ?? "subject";
        var query = notebookSearch?.Text?.Trim() ?? "";
        var path = "round2/refs/notebook/outline?subject=" + Uri.EscapeDataString(subject == StudyNoteAllSubjects ? "all" : subject)
            + "&mastery=" + Uri.EscapeDataString(mastery == StudyNoteAllMastery ? "all" : mastery)
            + "&tag=" + Uri.EscapeDataString(tag == StudyNoteAllTags ? "all" : tag)
            + "&sort=" + Uri.EscapeDataString(sort)
            + "&query=" + Uri.EscapeDataString(query);
        try
        {
            if (notebookReadingStatus != null) notebookReadingStatus.Text = "正在按当前筛选读取全部页的目录与正文…";
            var outline = await service.Round2Request(HttpMethod.Get, path, null, CancellationToken.None);
            if (epoch != notebookEpoch || version != notebookReadingVersion || !NotebookActive) return;
            NotebookRenderReading(outline);
        }
        catch (Exception ex)
        {
            if (epoch != notebookEpoch || version != notebookReadingVersion) return;
            if (notebookReadingStatus != null) notebookReadingStatus.Text = "读取目录与阅读列表失败：" + UiFailureText(ex);
            if (notebookReadingList != null) notebookReadingList.Children.Clear();
            if (notebookReadingDirectory != null) notebookReadingDirectory.Children.Clear();
        }
    }

    private void NotebookRenderReading(JsonElement outline)
    {
        if (notebookReadingList == null || notebookReadingDirectory == null) return;
        notebookLastOutline = outline.Clone();
        notebookBuilding = true;
        try
        {
            notebookReadingList.Children.Clear();
            notebookReadingDirectory.Children.Clear();
            var total = R2Num(outline, "total");
            var serverTotal = R2Num(outline, "serverTotal");
            var pages = R2Num(outline, "pagesScanned");
            var complete = R2Flag(outline, "complete");
            if (notebookReadingCount != null)
                notebookReadingCount.Text = $"目录与正文同条件读全部页：当前 {total} 条 · 整理本共 {serverTotal} 条 · 扫描 {pages} 页{(complete ? "" : "（未读完）")}";

            if (outline.ValueKind == JsonValueKind.Object && outline.TryGetProperty("directory", out var dirs) && dirs.ValueKind == JsonValueKind.Array)
            {
                foreach (var subj in dirs.EnumerateArray())
                {
                    var subject = R2Text(subj, "subject");
                    var subjCount = R2Num(subj, "count");
                    var row = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
                    var head = new DockPanel { LastChildFill = true };
                    var cnt = new TextBlock { Text = subjCount.ToString(), FontSize = 12, Foreground = StudyNoteBrush("#0B6B61"), FontWeight = FontWeights.SemiBold };
                    DockPanel.SetDock(cnt, Dock.Right);
                    head.Children.Add(cnt);
                    head.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(subject) ? "未分类" : subject, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#173A36"), TextTrimming = TextTrimming.CharacterEllipsis });
                    row.Children.Add(head);
                    if (subj.ValueKind == JsonValueKind.Object && subj.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var kid in kids.EnumerateArray())
                        {
                            var kname = R2Text(kid, "knowledge");
                            var kcount = R2Num(kid, "count");
                            var kp = new DockPanel { LastChildFill = true, Margin = new Thickness(10, 3, 0, 0) };
                            var kc = new TextBlock { Text = kcount.ToString(), FontSize = 11.5, Foreground = StudyNoteBrush("#5B706D") };
                            DockPanel.SetDock(kc, Dock.Right);
                            kp.Children.Add(kc);
                            kp.Children.Add(new TextBlock { Text = "· " + (string.IsNullOrEmpty(kname) ? "未分类" : kname), FontSize = 12.5, Foreground = StudyNoteBrush("#355E58"), TextTrimming = TextTrimming.CharacterEllipsis });
                            row.Children.Add(kp);
                        }
                    }
                    AutomationProperties.SetAutomationId(row, "NotebookDirectorySubject");
                    AutomationProperties.SetName(row, "目录：" + subject + " " + subjCount + " 条");
                    notebookReadingDirectory.Children.Add(row);
                }
            }

            if (notebookReadingStatus != null) notebookReadingStatus.Text = "";
            var count = 0;
            if (outline.ValueKind == JsonValueKind.Object && outline.TryGetProperty("reading", out var reading) && reading.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in reading.EnumerateArray())
                {
                    notebookReadingList.Children.Add(NotebookBuildReadingCard(item));
                    count++;
                }
            }
            if (count == 0)
            {
                if (notebookReadingStatus != null) notebookReadingStatus.Text = "当前筛选条件下没有摘录。可调整上方筛选或清除筛选。";
                return;
            }
            notebookReadingList!.Children.Add(new TextBlock
            {
                Text = $"已按当前条件读取全部页，共 {count} 条正文。备注、掌握状态与标签默认收起，需要时在每条右下角展开；切回「卡片编辑」可编辑摘录。",
                FontSize = 11.5, Foreground = StudyNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 6, 0, 4)
            });
        }
        finally { notebookBuilding = false; }
    }

    private Border NotebookBuildReadingCard(JsonElement item)
    {
        var id = R2Text(item, "id");
        var subject = R2Text(item, "subject");
        var knowledge = R2Text(item, "knowledge");
        var text = R2Text(item, "text");
        var extras = NrObj(item, "extras");
        var card = new Border
        {
            Background = StudyNoteBrush("#FCFEFE"), BorderBrush = StudyNoteBrush("#D8E7E4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 10), Margin = new Thickness(0, 0, 0, 11)
        };
        AutomationProperties.SetAutomationId(card, "NotebookReadingCard");
        AutomationProperties.SetName(card, "阅读条目：" + (string.IsNullOrEmpty(subject) ? "未分类" : subject) + " · " + (string.IsNullOrEmpty(knowledge) ? "未分类" : knowledge));
        var stack = new StackPanel();
        card.Child = stack;

        // 默认只显示：科目 · 知识点 + 正文。
        var head = new TextBlock
        {
            Text = (string.IsNullOrEmpty(subject) ? "未分类" : subject) + " · " + (string.IsNullOrEmpty(knowledge) ? "未分类" : knowledge),
            FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#173A36"), Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(text) ? "（这条摘录没有可显示的正文文本）" : text,
            TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 23, Foreground = StudyNoteBrush("#243B38"), Margin = new Thickness(0, 0, 0, 6)
        });

        var open = notebookExtrasOpen.Contains(id);
        var toggle = StudyNoteButton(open ? "收起备注 / 掌握 / 标签" : "展开备注 / 掌握 / 标签");
        toggle.FontSize = 11.5;
        AutomationProperties.SetAutomationId(toggle, "NotebookExtrasToggle");
        AutomationProperties.SetName(toggle, "备注、掌握状态与标签（默认收起）");
        toggle.Tag = id;
        toggle.Click += NotebookExtrasToggleClick;
        stack.Children.Add(toggle);

        if (open && extras is { } ex)
        {
            var box = new Border { Background = StudyNoteBrush("#F5FAF9"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 6, 0, 0) };
            var lines = new StackPanel();
            var note = R2Text(ex, "note");
            lines.Children.Add(new TextBlock { Text = "备注：" + (string.IsNullOrWhiteSpace(note) ? "无" : note), FontSize = 12.5, Foreground = StudyNoteBrush("#355E58"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) });
            var ml = R2Text(ex, "masteryLabel");
            var mc = R2Text(ex, "mastery");
            lines.Children.Add(new TextBlock { Text = "掌握：" + (!string.IsNullOrEmpty(ml) ? ml : string.IsNullOrEmpty(mc) ? "未标记" : mc), FontSize = 12.5, Foreground = StudyNoteBrush("#355E58"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) });
            var tags = new List<string>();
            if (ex.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array)
                foreach (var t in tg.EnumerateArray()) { var s = t.ValueKind == JsonValueKind.String ? t.GetString() : t.ValueKind == JsonValueKind.Object ? R2Text(t, "name") : null; if (!string.IsNullOrWhiteSpace(s)) tags.Add(s!); }
            lines.Children.Add(new TextBlock { Text = "标签：" + (tags.Count == 0 ? "无" : string.Join("、", tags)), FontSize = 12.5, Foreground = StudyNoteBrush("#355E58"), TextWrapping = TextWrapping.Wrap });
            box.Child = lines;
            stack.Children.Add(box);
        }
        return card;
    }

    private void NotebookExtrasToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || string.IsNullOrEmpty(id)) return;
        if (!notebookExtrasOpen.Add(id)) notebookExtrasOpen.Remove(id);
        // 展开/收起只重绘本条所在列表；若需保持滚动位置，先记录再恢复。
        var offset = notebookReadingScroll?.VerticalOffset ?? 0;
        if (notebookLastOutline is { } outline) NotebookRenderReading(outline);
        if (notebookReadingScroll != null) notebookReadingScroll.ScrollToVerticalOffset(offset);
    }

    private JsonElement? notebookLastOutline;
}
