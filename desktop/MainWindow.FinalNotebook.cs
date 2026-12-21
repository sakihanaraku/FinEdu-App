using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FinEduApp;

// Phase 5A: the student notebook lives inside the original MainWindow.  It is an explicit
// manager for excerpts only; opening or leaving it never rebuilds the chat, so draft, scroll,
// quote selection and the existing answer motion stay untouched.
public partial class MainWindow
{
    private sealed class FinalNoteChoice
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private const string FinalNoteAllSubjects = "all-subjects";
    private const string FinalNoteAllMastery = "all-mastery";
    private const string FinalNoteAllTags = "all-tags";
    private static readonly (string Code, string Label)[] FinalNoteMastery =
        { ("unfamiliar", "不熟"), ("fuzzy", "模糊"), ("understood", "懂了"), ("unmarked", "未标记") };

    private readonly List<StudioEntry> finalNotebookEntries = new();
    private readonly HashSet<string> finalNotebookMasked = new();
    private readonly Dictionary<string, BitmapImage> finalNotebookImageCache = new();
    private StudioMeta? finalNotebookMeta;
    private int finalNotebookEpoch;
    private int finalNotebookLoadVersion;
    private int finalNotebookPage;
    private int finalNotebookTotal;
    private bool finalNotebookHasMore;
    private bool finalNotebookBusy;
    private bool finalNotebookBuilding;
    private bool finalNotebookUiBuilt;
    private bool finalNotebookPopulatingFilters;
    private string finalNotebookStatus = "";
    private TextBlock? finalNotebookStatusText;
    private TextBlock? finalNotebookCountText;
    private TextBox? finalNotebookSearch;
    private ComboBox? finalNotebookSubject;
    private ComboBox? finalNotebookMasteryFilter;
    private ComboBox? finalNotebookTagFilter;
    private ComboBox? finalNotebookSort;
    private StackPanel? finalNotebookCards;
    private StackPanel? finalNotebookTagRows;
    private Button? finalNotebookLoadMore;

    private StudioApi FinalNoteApi => Phase2Studio;
    private static Brush FinalNoteBrush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    private static Thickness FinalNotePad(double h, double v) => new(h, v, h, v);

    private Button FinalNoteButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 7, 6),
            FontSize = 12,
            Cursor = Cursors.Hand,
            Focusable = true,
            Background = primary ? FinalNoteBrush("#0B6B61") : FinalNoteBrush("#F2FAF8"),
            Foreground = primary ? Brushes.White : FinalNoteBrush("#0B6B61"),
            BorderBrush = FinalNoteBrush("#B9D8D4"),
            BorderThickness = new Thickness(1),
            ToolTip = text
        };
        return button;
    }

    private static TextBlock FinalNoteLabel(string text, double size = 12, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = FinalNoteBrush("#516461"),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 4)
    };

    private StackPanel FinalNoteField(string label, FrameworkElement input)
    {
        input.Margin = new Thickness(0, 0, 10, 8);
        var field = new StackPanel { Orientation = Orientation.Vertical };
        field.Children.Add(FinalNoteLabel(label));
        field.Children.Add(input);
        return field;
    }

    private void FinalNotebookReset()
    {
        finalNotebookEpoch++;
        finalNotebookLoadVersion++;
        finalNotebookEntries.Clear();
        finalNotebookMasked.Clear();
        finalNotebookImageCache.Clear();
        finalNotebookMeta = null;
        finalNotebookTotal = 0;
        finalNotebookHasMore = false;
        finalNotebookBusy = false;
        finalNotebookEditState = null;
        finalNotebookStatus = "";
        finalNotebookCards?.Children.Clear();
        finalNotebookTagRows?.Children.Clear();
        FinalExportClose();
        if (finalNotebookHostReady) FinalNotebookHost.Visibility = Visibility.Collapsed;
    }

    // EnterPage calls this when leaving the notebook page.  Cancel only discards the inline edit;
    // list filter state is harmless and re-created on the next open.
    private void FinalNotebookLeave()
    {
        finalNotebookEpoch++;
        finalNotebookLoadVersion++;
        finalNotebookBusy = false;
        finalNotebookEditState = null;
        FinalExportClose();
    }

    private bool finalNotebookHostReady => FinalNotebookHost != null;
    private bool FinalNotebookActive => ActiveStudent && finalNotebookHostReady &&
                                        FinalNotebookHost.Visibility == Visibility.Visible;

    private void FinalNotebookOpenClick(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent || service.Offline || !AccountCurrent) return;
        if (FinalNotebookHost.Visibility == Visibility.Visible)
        {
            EnterPage(TaskArea);
            return;
        }
        FinalNotebookEnsureUi();
        EnterPage(FinalNotebookHost);
        _ = FinalNotebookRefreshAsync(true);
    }

    private void FinalNotebookBackClick(object sender, RoutedEventArgs e)
    {
        if (FinalNotebookHost.Visibility == Visibility.Visible) EnterPage(TaskArea);
    }

    private void FinalNotebookSetStatus(string text)
    {
        finalNotebookStatus = text;
        if (finalNotebookStatusText != null) finalNotebookStatusText.Text = text;
    }

    private void FinalNotebookEnsureUi()
    {
        if (finalNotebookUiBuilt) return;
        finalNotebookUiBuilt = true;
        var shell = new Border
        {
            Background = Brushes.White,
            BorderBrush = FinalNoteBrush("#D6E4E2"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(22, 18, 22, 18)
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        var back = FinalNoteButton("← 返回对话");
        back.Click += FinalNotebookBackClick;
        DockPanel.SetDock(back, Dock.Left);
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var refresh = FinalNoteButton("刷新整理本");
        refresh.Click += async (_, _) => await FinalNotebookRefreshAsync(true);
        headerActions.Children.Add(refresh);
        DockPanel.SetDock(headerActions, Dock.Right);
        var titleStack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = "我的整理本", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = FinalNoteBrush("#173A36") });
        finalNotebookCountText = new TextBlock { Text = "仅显示你主动摘录的内容；学生专属，教师不可访问。", FontSize = 12, Foreground = FinalNoteBrush("#5B706D"), Margin = new Thickness(0, 3, 0, 0) };
        titleStack.Children.Add(finalNotebookCountText);
        header.Children.Add(back);
        header.Children.Add(titleStack);
        header.Children.Add(headerActions);
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var filters = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        finalNotebookSearch = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 190, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "搜索摘录内容、备注、科目或知识点" };
        finalNotebookSearch.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            await FinalNotebookRefreshAsync(true);
        };
        var searchButton = FinalNoteButton("搜索");
        searchButton.Click += async (_, _) => await FinalNotebookRefreshAsync(true);
        var searchRow = new StackPanel { Orientation = Orientation.Horizontal };
        searchRow.Children.Add(finalNotebookSearch);
        searchRow.Children.Add(searchButton);
        filters.Children.Add(FinalNoteField("搜索", searchRow));
        var fieldCombo = (Style)FindResource("FieldComboBox");
        finalNotebookSubject = new ComboBox { Style = fieldCombo, Width = 126, FontSize = 12.5 };
        finalNotebookMasteryFilter = new ComboBox { Style = fieldCombo, Width = 116, FontSize = 12.5 };
        finalNotebookTagFilter = new ComboBox { Style = fieldCombo, Width = 124, FontSize = 12.5 };
        finalNotebookSort = new ComboBox { Style = fieldCombo, Width = 146, FontSize = 12.5 };
        finalNotebookSubject.SelectionChanged += FinalNotebookFilterChanged;
        finalNotebookMasteryFilter.SelectionChanged += FinalNotebookFilterChanged;
        finalNotebookTagFilter.SelectionChanged += FinalNotebookFilterChanged;
        finalNotebookSort.SelectionChanged += FinalNotebookFilterChanged;
        filters.Children.Add(FinalNoteField("科目", finalNotebookSubject));
        filters.Children.Add(FinalNoteField("掌握状态", finalNotebookMasteryFilter));
        filters.Children.Add(FinalNoteField("标签", finalNotebookTagFilter));
        filters.Children.Add(FinalNoteField("排序", finalNotebookSort));
        var reset = FinalNoteButton("清除筛选");
        reset.Click += async (_, _) => await FinalNotebookResetFiltersAsync();
        filters.Children.Add(FinalNoteField(" ", reset));
        Grid.SetRow(filters, 1);
        grid.Children.Add(filters);

        var tagExpander = new Expander
        {
            Header = "标签管理（新增 / 重命名 / 删除；重名会被拒绝）",
            FontSize = 12.5,
            Foreground = FinalNoteBrush("#355E58"),
            Margin = new Thickness(0, 2, 0, 8)
        };
        var tagBody = new StackPanel { Margin = new Thickness(4, 8, 0, 2) };
        var newTagRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var newTagBox = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 170, MaxLength = 20, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "新标签名（最多20字）" };
        var addTag = FinalNoteButton("新建标签", true);
        addTag.Click += async (_, _) =>
        {
            if (!FinalNotebookCanMutate()) return;
            var name = newTagBox.Text.Trim();
            if (name.Length == 0) { FinalNotebookSetStatus("请输入标签名。"); return; }
            finalNotebookBusy = true;
            try
            {
                var result = await FinalNoteApi.CreateTagAsync(name, lifetime.Token);
                newTagBox.Text = "";
                FinalNotebookSetStatus("已新建标签：" + result.Tag.Name);
                await FinalNotebookRefreshAsync(false);
            }
            catch (Exception ex) { FinalNotebookSetStatus("新建标签失败：" + FinalFailureText(ex)); }
            finally { finalNotebookBusy = false; }
        };
        newTagBox.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            addTag.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        newTagRow.Children.Add(newTagBox);
        newTagRow.Children.Add(addTag);
        tagBody.Children.Add(newTagRow);
        finalNotebookTagRows = new StackPanel();
        tagBody.Children.Add(finalNotebookTagRows);
        tagExpander.Content = tagBody;
        Grid.SetRow(tagExpander, 2);
        grid.Children.Add(tagExpander);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) };
        finalNotebookCards = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        scroll.Content = finalNotebookCards;
        Grid.SetRow(scroll, 3);
        grid.Children.Add(scroll);

        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        finalNotebookStatusText = new TextBlock { Text = finalNotebookStatus, FontSize = 12, Foreground = FinalNoteBrush("#516461"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        finalNotebookLoadMore = FinalNoteButton("加载更多（更早保存的摘录）");
        finalNotebookLoadMore.Click += async (_, _) => await FinalNotebookLoadMoreAsync();
        finalNotebookLoadMore.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(finalNotebookLoadMore, Dock.Right);
        footer.Children.Add(finalNotebookLoadMore);
        footer.Children.Add(finalNotebookStatusText);
        Grid.SetRow(footer, 4);
        grid.Children.Add(footer);
        shell.Child = grid;
        FinalNotebookHost.Children.Clear();
        FinalNotebookHost.Children.Add(shell);
        finalNotebookStatusText.Text = finalNotebookStatus;
    }

    private bool FinalNotebookCanMutate()
    {
        if (!FinalNotebookActive) return false;
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return false; }
        if (finalNotebookEditState != null)
        {
            FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。");
            return false;
        }
        return true;
    }

    private async Task FinalNotebookResetFiltersAsync()
    {
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        finalNotebookPopulatingFilters = true;
        try
        {
            if (finalNotebookSearch != null) finalNotebookSearch.Text = "";
            FinalNotebookSelectFirst(finalNotebookSubject);
            FinalNotebookSelectFirst(finalNotebookMasteryFilter);
            FinalNotebookSelectFirst(finalNotebookTagFilter);
            if (finalNotebookSort != null) finalNotebookSort.SelectedIndex = 0;
        }
        finally { finalNotebookPopulatingFilters = false; }
        await FinalNotebookRefreshAsync(true);
    }

    private static void FinalNotebookSelectFirst(ComboBox? box)
    {
        if (box != null && box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private async void FinalNotebookFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (finalNotebookBuilding || finalNotebookPopulatingFilters || !FinalNotebookActive) return;
        if (finalNotebookEditState != null)
        {
            FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。");
            return;
        }
        await FinalNotebookRefreshAsync(true);
    }

    private void FinalNotebookPopulateFilters()
    {
        if (finalNotebookSubject == null || finalNotebookMasteryFilter == null || finalNotebookTagFilter == null || finalNotebookSort == null) return;
        finalNotebookPopulatingFilters = true;
        finalNotebookBuilding = true;
        try
        {
            var subjectChoices = new[] { new FinalNoteChoice { Value = FinalNoteAllSubjects, Label = "全部科目" } }
                .Concat((finalNotebookMeta?.Subjects ?? new List<string>()).Select(s => new FinalNoteChoice { Value = s, Label = s }))
                .Append(new FinalNoteChoice { Value = "未分类", Label = "未分类" })
                .GroupBy(x => x.Value).Select(g => g.First());
            FinalNotebookSetChoices(finalNotebookSubject, subjectChoices);
            FinalNotebookSetChoices(finalNotebookMasteryFilter, new[] { new FinalNoteChoice { Value = FinalNoteAllMastery, Label = "全部状态" } }
                .Concat(FinalNoteMastery.Select(x => new FinalNoteChoice { Value = x.Code, Label = x.Label })));
            FinalNotebookSetChoices(finalNotebookTagFilter, new[] { new FinalNoteChoice { Value = FinalNoteAllTags, Label = "全部标签" } }
                .Concat((finalNotebookMeta?.Tags ?? new List<StudioTag>()).Select(t => new FinalNoteChoice { Value = t.Id, Label = t.Name })));
            FinalNotebookSetChoices(finalNotebookSort, new[]
            {
                new FinalNoteChoice { Value = "subject", Label = "按科目/知识点" },
                new FinalNoteChoice { Value = "time", Label = "按最近更新" },
                new FinalNoteChoice { Value = "mastery", Label = "按掌握状态" },
                new FinalNoteChoice { Value = "category", Label = "按知识分类" }
            });
        }
        finally
        {
            finalNotebookPopulatingFilters = false;
            finalNotebookBuilding = false;
        }
        FinalNotebookRenderTagManager();
    }

    private static void FinalNotebookSetChoices(ComboBox box, IEnumerable<FinalNoteChoice> choices)
    {
        var previous = (box.SelectedItem as FinalNoteChoice)?.Value ?? "";
        var list = choices.ToList();
        box.ItemsSource = list;
        box.SelectedItem = list.FirstOrDefault(x => x.Value == previous) ?? list.FirstOrDefault();
    }

    private async Task FinalNotebookRefreshAsync(bool resetPage)
    {
        if (!FinalNotebookActive) return;
        var epoch = finalNotebookEpoch;
        var version = ++finalNotebookLoadVersion;
        var api = FinalNoteApi;
        if (resetPage) finalNotebookPage = 1;
        var targetPage = Math.Max(1, finalNotebookPage);
        try
        {
            if (resetPage) FinalNotebookSetStatus("正在读取整理本…");
            var meta = await api.GetNotebookMetaAsync(lifetime.Token);
            if (epoch != finalNotebookEpoch || version != finalNotebookLoadVersion) return;
            finalNotebookMeta = meta;
            var subject = (finalNotebookSubject?.SelectedItem as FinalNoteChoice)?.Value ?? FinalNoteAllSubjects;
            var mastery = (finalNotebookMasteryFilter?.SelectedItem as FinalNoteChoice)?.Value ?? FinalNoteAllMastery;
            var tag = (finalNotebookTagFilter?.SelectedItem as FinalNoteChoice)?.Value ?? FinalNoteAllTags;
            var sort = (finalNotebookSort?.SelectedItem as FinalNoteChoice)?.Value ?? "subject";
            var list = await api.ListEntriesAsync(targetPage, 50, finalNotebookSearch?.Text?.Trim(),
                subject == FinalNoteAllSubjects ? null : subject == "未分类" ? "未分类" : subject,
                mastery == FinalNoteAllMastery ? "all" : mastery,
                tag == FinalNoteAllTags ? null : tag, sort, lifetime.Token);
            if (epoch != finalNotebookEpoch || version != finalNotebookLoadVersion) return;
            if (resetPage) finalNotebookEntries.Clear();
            var ids = new HashSet<string>(finalNotebookEntries.Select(x => x.Id));
            foreach (var entry in list.Items) if (ids.Add(entry.Id)) finalNotebookEntries.Add(entry);
            finalNotebookTotal = list.Total;
            finalNotebookHasMore = list.HasMore;
            finalNotebookPage = targetPage;
            FinalNotebookPopulateFilters();
            FinalNotebookRenderCards();
            if (string.IsNullOrEmpty(finalNotebookStatus) || finalNotebookStatus.StartsWith("正在读取")) FinalNotebookSetStatus("");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == finalNotebookEpoch && version == finalNotebookLoadVersion)
                FinalNotebookSetStatus("读取整理本失败：" + FinalFailureText(ex));
        }
    }

    private async Task FinalNotebookLoadMoreAsync()
    {
        if (!FinalNotebookActive || finalNotebookBusy || finalNotebookEditState != null || !finalNotebookHasMore) return;
        finalNotebookPage++;
        await FinalNotebookRefreshAsync(false);
    }

    private void FinalNotebookRenderTagManager()
    {
        if (finalNotebookTagRows == null) return;
        finalNotebookTagRows.Children.Clear();
        var tags = finalNotebookMeta?.Tags ?? new List<StudioTag>();
        if (tags.Count == 0)
        {
            finalNotebookTagRows.Children.Add(FinalNoteLabel("还没有标签，可在上方新建。", 12));
            return;
        }
        foreach (var tag in tags)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            var name = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = tag.Name, Width = 160, MaxLength = 20, Padding = new Thickness(8, 5, 8, 5), FontSize = 12.5, ToolTip = "标签名" };
            var save = FinalNoteButton("重命名");
            save.Click += async (_, _) => await FinalNotebookRenameTagAsync(tag, name.Text);
            var delete = FinalNoteButton("删除");
            delete.Click += async (_, _) => await FinalNotebookDeleteTagAsync(tag);
            row.Children.Add(name);
            row.Children.Add(save);
            row.Children.Add(delete);
            if (tag.Builtin) row.Children.Add(FinalNoteLabel("内置", 11));
            finalNotebookTagRows.Children.Add(row);
        }
    }

    private async Task FinalNotebookRenameTagAsync(StudioTag tag, string newName)
    {
        if (!FinalNotebookCanMutate()) return;
        var name = (newName ?? "").Trim();
        if (name.Length == 0) { FinalNotebookSetStatus("标签名不能为空。"); return; }
        if (name == tag.Name) { FinalNotebookSetStatus("标签名没有变化。"); return; }
        finalNotebookBusy = true;
        try
        {
            await FinalNoteApi.RenameTagAsync(tag.Id, name, lifetime.Token);
            FinalNotebookSetStatus("已重命名标签。");
            await FinalNotebookRefreshAsync(false);
        }
        catch (Exception ex) { FinalNotebookSetStatus("重命名失败：" + FinalFailureText(ex)); }
        finally { finalNotebookBusy = false; }
    }

    private async Task FinalNotebookDeleteTagAsync(StudioTag tag)
    {
        if (!FinalNotebookCanMutate()) return;
        var confirm = MessageBox.Show(this, $"确定删除标签「{tag.Name}」吗？摘录本身不会被删除，只会移除这个标签。", "删除标签",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        finalNotebookBusy = true;
        try
        {
            await FinalNoteApi.DeleteTagAsync(tag.Id, lifetime.Token);
            if ((finalNotebookTagFilter?.SelectedItem as FinalNoteChoice)?.Value == tag.Id) FinalNotebookSelectFirst(finalNotebookTagFilter);
            FinalNotebookSetStatus("已删除标签，相关摘录仍保留。");
            await FinalNotebookRefreshAsync(false);
        }
        catch (Exception ex) { FinalNotebookSetStatus("删除标签失败：" + FinalFailureText(ex)); }
        finally { finalNotebookBusy = false; }
    }

    private static string FinalNoteWhen(string? iso)
    {
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            return when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(iso) ? "" : iso!;
    }

    private static string FinalNoteMasteryLabel(string? code) =>
        FinalNoteMastery.FirstOrDefault(x => x.Code == code).Label ?? "未标记";

    private static string FinalNoteEsc(string? text) => (text ?? "").Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>");

    private static string FinalNotebookMarkdown(IEnumerable<StudioBlock> blocks)
    {
        var parts = new List<string>();
        foreach (var block in blocks)
        {
            switch ((block.Type ?? "").ToLowerInvariant())
            {
                case "text":
                    if (!string.IsNullOrWhiteSpace(block.Text)) parts.Add(block.Text!.TrimEnd());
                    break;
                case "formula":
                    if (!string.IsNullOrWhiteSpace(block.Latex)) parts.Add("$$\n" + block.Latex!.Trim() + "\n$$");
                    else if (!string.IsNullOrWhiteSpace(block.Fallback)) parts.Add(block.Fallback!);
                    break;
                case "code":
                    var fence = string.IsNullOrWhiteSpace(block.Text) || !block.Text!.Contains("```") ? "```" : "~~~~";
                    parts.Add(fence + (block.Language ?? "") + "\n" + (block.Text ?? "") + "\n" + (fence == "```" ? "```" : "~~~~"));
                    break;
                case "list":
                    var items = block.Items ?? new List<string>();
                    var lines = items.Select((item, i) => (block.Ordered == true ? $"{i + 1}. " : "- ") + (item ?? "").Trim());
                    parts.Add(string.Join("\n", lines));
                    break;
                case "quote":
                    if (!string.IsNullOrWhiteSpace(block.Text))
                        parts.Add(string.Join("\n", block.Text!.Replace("\r\n", "\n").Split('\n').Select(line => "> " + line)));
                    break;
                case "table":
                    var rows = (block.Rows ?? new List<List<string>>()).Where(r => r != null && r.Count > 0).ToList();
                    if (rows.Count > 0)
                    {
                        var columns = rows.Max(r => r.Count);
                        string Row(List<string> cells) => "| " + string.Join(" | ", Enumerable.Range(0, columns).Select(i => FinalNoteEsc(i < cells.Count ? cells[i] : ""))) + " |";
                        var table = new List<string> { Row(rows[0]), "| " + string.Join(" | ", Enumerable.Repeat("---", columns)) + " |" };
                        table.AddRange(rows.Skip(1).Select(Row));
                        parts.Add(string.Join("\n", table));
                    }
                    break;
                case "image":
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(block.Text)) parts.Add(block.Text!);
                    break;
            }
        }
        return string.Join("\n\n", parts);
    }

    private static string FinalNotebookCopyText(StudioEntry entry)
    {
        var md = FinalNotebookMarkdown(entry.Blocks);
        var images = entry.Blocks.Where(x => x.Type == "image").Select(x => $"[图片：{x.Alt ?? x.Name ?? "图片"}]").ToList();
        var all = new List<string>();
        if (md.Length > 0) all.Add(md);
        all.AddRange(images);
        if (all.Count == 0 && !string.IsNullOrWhiteSpace(entry.PlainText)) all.Add(entry.PlainText);
        if (!string.IsNullOrWhiteSpace(entry.Note)) all.Add("备注：" + entry.Note);
        return string.Join("\n\n", all);
    }

    private void FinalNotebookRenderCards()
    {
        if (finalNotebookCards == null) return;
        finalNotebookBuilding = true;
        try
        {
            finalNotebookCards.Children.Clear();
            if (finalNotebookCountText != null)
                finalNotebookCountText.Text = finalNotebookMeta == null
                    ? "仅显示你主动摘录的内容；学生专属，教师不可访问。"
                    : $"共 {finalNotebookMeta.Total} 条摘录 · 未分类 {finalNotebookMeta.Uncategorized} 条 · 当前筛选 {finalNotebookTotal} 条";
            if (finalNotebookLoadMore != null)
                finalNotebookLoadMore.Visibility = finalNotebookHasMore ? Visibility.Visible : Visibility.Collapsed;
            if (finalNotebookEntries.Count == 0)
            {
                var empty = new Border { Background = FinalNoteBrush("#F5FAF9"), CornerRadius = new CornerRadius(12), Padding = new Thickness(18), Margin = new Thickness(0, 8, 0, 8) };
                empty.Child = new TextBlock
                {
                    Text = "还没有符合条件的摘录。\n在 AI 回答、练习或点评中，用鼠标左键精确选取想要保留的半句或一小段，再点击浮动条上的「加入整理本」。只保存你选中的内容。",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = FinalNoteBrush("#516461"), LineHeight = 22
                };
                finalNotebookCards.Children.Add(empty);
                return;
            }
            foreach (var entry in finalNotebookEntries)
            {
                if (finalNotebookEditState?.EntryId == entry.Id) finalNotebookCards.Children.Add(FinalNotebookBuildEditCard(entry));
                else finalNotebookCards.Children.Add(FinalNotebookBuildCard(entry));
            }
        }
        finally { finalNotebookBuilding = false; }
    }

    private Border FinalNotebookBuildCard(StudioEntry entry)
    {
        var card = new Border
        {
            Background = FinalNoteBrush("#FCFEFE"), BorderBrush = FinalNoteBrush("#D8E7E4"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 10), Margin = new Thickness(0, 0, 0, 11)
        };
        var stack = new StackPanel();
        card.Child = stack;
        var title = $"{(string.IsNullOrWhiteSpace(entry.Subject) ? "未分类" : entry.Subject)} · {(string.IsNullOrWhiteSpace(entry.Topic) ? "未分类" : entry.Topic)}";
        var head = new WrapPanel();
        head.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = FinalNoteBrush("#173A36"), Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new Border
        {
            Background = FinalNoteBrush("#E8F5F2"), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "掌握：" + FinalNoteMasteryLabel(entry.Mastery), FontSize = 12, Foreground = FinalNoteBrush("#0B6B61") }
        });
        if (entry.Tags.Count > 0)
            head.Children.Add(new TextBlock { Text = "标签：" + string.Join("、", entry.Tags.Select(t => t.Name)), FontSize = 12, Foreground = FinalNoteBrush("#516461"), Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(FinalNoteWhen(entry.UpdatedAt))) metaParts.Add("更新 " + FinalNoteWhen(entry.UpdatedAt));
        metaParts.Add(entry.SourceState switch { "valid" => "来源可跳转", "invalid" => "来源已失效", "cleared" => "来源已清除", _ => "无来源" });
        stack.Children.Add(FinalNoteLabel(string.Join(" · ", metaParts), 11.5));
        if (entry.Source != null && !string.IsNullOrWhiteSpace(entry.Source.SessionId))
        {
            var question = string.IsNullOrWhiteSpace(entry.Source.Question) ? "（未保留原问题）" : entry.Source.Question!;
            if (question.Length > 100) question = question[..100] + "…";
            var source = new TextBlock { Text = "来源问题：" + question, FontSize = 12, Foreground = FinalNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), ToolTip = $"原会话：{entry.Source.SessionId}\n原轮次：{entry.Source.TurnId}" };
            stack.Children.Add(source);
        }
        var masked = finalNotebookMasked.Contains(entry.Id);
        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var edit = FinalNoteButton("编辑");
        edit.Click += (_, _) => FinalNotebookBeginEdit(entry);
        var copy = FinalNoteButton("复制");
        copy.Click += (_, _) => FinalNotebookCopy(entry);
        var delete = FinalNoteButton("删除");
        delete.Click += async (_, _) => await FinalNotebookDeleteEntryAsync(entry);
        var mask = FinalNoteButton(masked ? "显示答案" : "遮住复现");
        mask.Click += (_, _) => FinalNotebookToggleMask(entry);
        actions.Children.Add(edit);
        actions.Children.Add(copy);
        actions.Children.Add(delete);
        actions.Children.Add(mask);
        stack.Children.Add(actions);
        if (masked)
        {
            var cover = new Border { Background = FinalNoteBrush("#EAF4F2"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Margin = new Thickness(0, 4, 0, 6) };
            cover.Child = new TextBlock { Text = "内容已遮挡 · 先独立回忆，再点击「显示答案」核对。", FontSize = 12.5, Foreground = FinalNoteBrush("#355E58"), TextWrapping = TextWrapping.Wrap };
            stack.Children.Add(cover);
            return card;
        }
        if (!string.IsNullOrWhiteSpace(entry.Note))
        {
            var note = new Border { Background = FinalNoteBrush("#FFF8E8"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 3, 0, 6) };
            note.Child = new TextBlock { Text = "我的备注：" + entry.Note, FontSize = 12.5, Foreground = FinalNoteBrush("#6B4B16"), TextWrapping = TextWrapping.Wrap };
            stack.Children.Add(note);
        }
        var markdown = FinalNotebookMarkdown(entry.Blocks);
        if (markdown.Length > 0)
        {
            var view = new MarkdownView { Text = markdown, Compact = true, Selectable = true, FontSize = 13.5, Margin = new Thickness(0, 4, 0, 4) };
            stack.Children.Add(view);
        }
        else if (string.IsNullOrWhiteSpace(string.Join("", entry.Blocks.Where(b => b.Type == "image").Select(b => b.AssetId))) && !string.IsNullOrWhiteSpace(entry.PlainText))
        {
            stack.Children.Add(new TextBlock { Text = entry.PlainText, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Margin = new Thickness(0, 4, 0, 4) });
        }
        var epoch = finalNotebookEpoch;
        foreach (var block in entry.Blocks.Where(b => b.Type == "image" && !string.IsNullOrWhiteSpace(b.AssetId)))
        {
            var image = new Image { MaxWidth = 520, MaxHeight = 320, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 2), ToolTip = block.Alt ?? block.Name };
            var holder = new StackPanel { Margin = new Thickness(0, 2, 0, 6) };
            holder.Children.Add(image);
            var caption = new TextBlock { Text = "本地加密图片：" + (block.Name ?? block.Alt ?? "图片"), FontSize = 11.5, Foreground = FinalNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap };
            holder.Children.Add(caption);
            stack.Children.Add(holder);
            _ = FinalNotebookLoadImageAsync(epoch, entry.Id, block.AssetId!, image, caption);
        }
        var quick = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        quick.Children.Add(FinalNoteLabel("快速标记掌握：", 11.5));
        foreach (var (code, label) in FinalNoteMastery)
        {
            var current = entry.Mastery == code;
            var button = FinalNoteButton(label);
            if (current)
            {
                button.Background = FinalNoteBrush("#DDF3EE");
                button.FontWeight = FontWeights.SemiBold;
                button.BorderBrush = FinalNoteBrush("#5CAFA4");
                button.ToolTip = "当前掌握状态：" + label;
            }
            button.Click += async (_, _) => await FinalNotebookQuickMasteryAsync(entry, code);
            quick.Children.Add(button);
        }
        stack.Children.Add(quick);
        if (entry.Source != null && !string.IsNullOrWhiteSpace(entry.Source.SessionId))
        {
            var sourceActions = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            var jump = FinalNoteButton("回到原对话这一轮");
            jump.Click += async (_, _) => await FinalNotebookJumpToSourceAsync(entry);
            sourceActions.Children.Add(jump);
            if (entry.SourceState != "cleared")
            {
                var clear = FinalNoteButton("清除来源关联");
                clear.Click += async (_, _) => await FinalNotebookClearSourceAsync(entry);
                sourceActions.Children.Add(clear);
            }
            stack.Children.Add(sourceActions);
        }
        return card;
    }

    private void FinalNotebookToggleMask(StudioEntry entry)
    {
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (!finalNotebookMasked.Add(entry.Id)) finalNotebookMasked.Remove(entry.Id);
        FinalNotebookRenderCards();
    }

    private void FinalNotebookCopy(StudioEntry entry)
    {
        try
        {
            var text = FinalNotebookCopyText(entry);
            if (text.Length == 0) { FinalNotebookSetStatus("这条摘录没有可复制的文字。"); return; }
            Clipboard.SetText(text);
            FinalNotebookSetStatus("已复制摘录内容（不含其他摘录或对话旁文）。");
        }
        catch (Exception ex) { FinalNotebookSetStatus("复制失败：" + ex.Message); }
    }

    private async Task FinalNotebookLoadImageAsync(int epoch, string entryId, string assetId, Image image, TextBlock caption)
    {
        try
        {
            if (finalNotebookImageCache.TryGetValue(assetId, out var cached))
            {
                if (epoch == finalNotebookEpoch) { FinalNotebookFitImage(image, cached); image.Source = cached; }
                return;
            }
            var bytes = await FinalNoteApi.DownloadAssetAsync(assetId, lifetime.Token);
            if (epoch != finalNotebookEpoch || bytes.Length == 0) return;
            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(bytes))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
            }
            finalNotebookImageCache[assetId] = bitmap;
            if (epoch == finalNotebookEpoch) { FinalNotebookFitImage(image, bitmap); image.Source = bitmap; }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (epoch == finalNotebookEpoch) caption.Text = "本地图片暂不可用（摘录文字仍保留）。";
        }
    }

    private static void FinalNotebookFitImage(Image image, BitmapImage bitmap)
    {
        // Never upscale a tiny thumbnail to the card's full maximum; keep the stored aspect ratio.
        var pixelWidth = Math.Max(1, bitmap.PixelWidth);
        var pixelHeight = Math.Max(1, bitmap.PixelHeight);
        var scale = Math.Min(1, Math.Min(520.0 / pixelWidth, 320.0 / pixelHeight));
        image.Width = Math.Max(1, pixelWidth * scale);
        image.Height = Math.Max(1, pixelHeight * scale);
    }
}
