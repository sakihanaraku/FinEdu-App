using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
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
    private sealed class StudyNoteChoice
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private const string StudyNoteAllSubjects = "all-subjects";
    private const string StudyNoteAllMastery = "all-mastery";
    private const string StudyNoteAllTags = "all-tags";
    private const int NotebookPageSize = 50;
    private const string NotebookLoadMoreLabel = "加载更多（更早保存的摘录）";
    private static readonly (string Code, string Label)[] StudyNoteMastery =
        { ("unfamiliar", "不熟"), ("fuzzy", "模糊"), ("understood", "懂了"), ("unmarked", "未标记") };

    private readonly List<StudioEntry> notebookEntries = new();
    private readonly HashSet<string> notebookMasked = new();
    private readonly Dictionary<string, BitmapImage> notebookImageCache = new();
    private StudioMeta? notebookMeta;
    private int notebookEpoch;
    private int notebookLoadVersion;
    private int notebookPage;
    private int notebookTotal;
    private bool notebookHasMore;
    private bool notebookBusy;
    // Paging is request-local: a page is only committed after its own response succeeds.
    // Appends are single-flight; one extra click may be queued, never an unbounded pile.
    private bool notebookListRefreshing;
    private bool notebookLoadMoreInFlight;
    private bool notebookLoadMoreQueued;
    private bool notebookLoadMoreFailed;
    private int notebookLoadMoreFailedPage;
    private string notebookCommittedFilterKey = "";
    private bool notebookBuilding;
    private bool notebookUiBuilt;
    private bool notebookPopulatingFilters;
    private string notebookStatus = "";
    private TextBlock? notebookStatusText;
    private TextBlock? notebookCountText;
    private TextBox? notebookSearch;
    private ComboBox? notebookSubject;
    private ComboBox? notebookMasteryFilter;
    private ComboBox? notebookTagFilter;
    private ComboBox? notebookSort;
    private StackPanel? notebookCards;
    private StackPanel? notebookTagRows;
    private Button? notebookLoadMore;
    private StackPanel? notebookDraftBar;
    private TextBlock? notebookDraftText;
    private Button? notebookDraftResume;
    private Button? notebookDraftSave;
    private Button? notebookDraftDiscard;

    private StudioApi StudyNoteApi => ChatStudio;
    private static Brush StudyNoteBrush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
    private static Thickness StudyNotePad(double h, double v) => new(h, v, h, v);

    private Button StudyNoteButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            Margin = new Thickness(0, 0, 7, 6),
            Style = (Style)FindResource(primary ? "PrimaryCompact" : "QuietCompact"),
            Cursor = Cursors.Hand,
            Focusable = true,
            ToolTip = text
        };
        return button;
    }

    private static TextBlock StudyNoteLabel(string text, double size = 12, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = StudyNoteBrush("#516461"),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 4)
    };

    private StackPanel StudyNoteField(string label, FrameworkElement input)
    {
        input.Margin = new Thickness(0, 0, 10, 8);
        var field = new StackPanel { Orientation = Orientation.Vertical };
        field.Children.Add(StudyNoteLabel(label));
        field.Children.Add(input);
        return field;
    }

    private void NotebookReset()
    {
        notebookEpoch++;
        notebookLoadVersion++;
        notebookListRefreshing = false;
        notebookLoadMoreInFlight = false;
        notebookLoadMoreQueued = false;
        notebookLoadMoreFailed = false;
        notebookEntries.Clear();
        notebookMasked.Clear();
        notebookImageCache.Clear();
        notebookMeta = null;
        notebookCommittedFilterKey = "";
        notebookPage = 1;
        notebookTotal = 0;
        notebookHasMore = false;
        // A pending draft (or a save still in flight) belongs to the student, not to the list.
        // NotebookReset is an account boundary: keep the draft in memory but never let another
        // account see it (NotebookDropForeignDraft drops drafts owned by another account on open).
        notebookBusy = notebookSaveInFlight;
        notebookStatus = "";
        notebookCards?.Children.Clear();
        notebookTagRows?.Children.Clear();
        NotebookReadingReset();
        ConversationExportClose();
        NotebookUpdateLoadMoreButton();
        NotebookUpdateDraftUi();
        if (notebookHostReady) NotebookHost.Visibility = Visibility.Collapsed;
    }

    // EnterPage calls this when leaving the notebook page. It NEVER clears the inline edit:
    // pending edits (including a save that is still in flight) are kept as a draft, the draft
    // bar shows the unsaved state, and the edit card is restored when the notebook is reopened.
    // List reads/filters/append queues are page-scoped and are invalidated instead.
    private void NotebookLeave()
    {
        notebookEpoch++;
        notebookLoadVersion++;
        notebookListRefreshing = false;
        notebookLoadMoreInFlight = false;
        notebookLoadMoreQueued = false;
        notebookLoadMoreFailed = false;
        // Page-scoped mutations (tag / mastery / delete) become stale with the epoch; a save is
        // the one operation that keeps running and must keep its busy/single-flight state.
        notebookBusy = notebookSaveInFlight;
        ConversationExportClose();
        NotebookUpdateLoadMoreButton();
        NotebookUpdateDraftUi();
    }

    private bool notebookHostReady => NotebookHost != null;
    private bool NotebookActive => ActiveStudent && notebookHostReady &&
                                        NotebookHost.Visibility == Visibility.Visible;

    private void NotebookOpenClick(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent || service.Offline || !AccountCurrent) return;
        NotebookDropForeignDraft();
        if (NotebookHost.Visibility == Visibility.Visible)
        {
            EnterPage(TaskArea);
            return;
        }
        NotebookEnsureUi();
        EnterPage(NotebookHost);
        _ = NotebookRefreshAsync(true);
    }

    private void NotebookBackClick(object sender, RoutedEventArgs e)
    {
        if (NotebookHost.Visibility == Visibility.Visible) EnterPage(TaskArea);
    }

    private void NotebookSetStatus(string text)
    {
        notebookStatus = text;
        if (notebookStatusText != null) notebookStatusText.Text = text;
    }

    private void NotebookEnsureUi()
    {
        if (notebookUiBuilt) return;
        notebookUiBuilt = true;
        var shell = new Border
        {
            Background = Brushes.White,
            BorderBrush = StudyNoteBrush("#D6E4E2"),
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
        var back = StudyNoteButton("← 返回对话");
        back.Click += NotebookBackClick;
        DockPanel.SetDock(back, Dock.Left);
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        notebookReadingModeButton = StudyNoteButton("卡片编辑");
        AutomationProperties.SetAutomationId(notebookReadingModeButton, "NotebookReadingModeToggle");
        notebookReadingModeButton.Click += NotebookReadingModeClick;
        headerActions.Children.Add(notebookReadingModeButton);
        var refresh = StudyNoteButton("刷新整理本");
        refresh.Click += async (_, _) => await NotebookRefreshAsync(true);
        headerActions.Children.Add(refresh);
        DockPanel.SetDock(headerActions, Dock.Right);
        var titleStack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = "我的整理本", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = StudyNoteBrush("#173A36") });
        notebookCountText = new TextBlock { Text = "仅显示你主动摘录的内容；学生专属，教师不可访问。", FontSize = 12, Foreground = StudyNoteBrush("#5B706D"), Margin = new Thickness(0, 3, 0, 0) };
        titleStack.Children.Add(notebookCountText);
        notebookDraftBar = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        notebookDraftText = new TextBlock
        {
            Text = "", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#9A4B17"),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 4)
        };
        AutomationProperties.SetAutomationId(notebookDraftText, "NotebookDraftIndicator");
        notebookDraftBar.Children.Add(notebookDraftText);
        notebookDraftResume = StudyNoteButton("继续编辑");
        AutomationProperties.SetAutomationId(notebookDraftResume, "NotebookDraftResume");
        notebookDraftResume.Click += (_, _) => NotebookResumePendingEdit();
        notebookDraftBar.Children.Add(notebookDraftResume);
        notebookDraftSave = StudyNoteButton("保存修改", true);
        AutomationProperties.SetAutomationId(notebookDraftSave, "NotebookDraftSave");
        notebookDraftSave.Click += async (_, _) => await NotebookSaveEditAsync();
        notebookDraftBar.Children.Add(notebookDraftSave);
        notebookDraftDiscard = StudyNoteButton("放弃修改");
        AutomationProperties.SetAutomationId(notebookDraftDiscard, "NotebookDraftDiscard");
        notebookDraftDiscard.Click += (_, _) => NotebookDiscardPendingEdit();
        notebookDraftBar.Children.Add(notebookDraftDiscard);
        titleStack.Children.Add(notebookDraftBar);
        header.Children.Add(back);
        header.Children.Add(titleStack);
        header.Children.Add(headerActions);
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var filters = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        notebookSearch = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 190, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "搜索摘录内容、备注、科目或知识点" };
        notebookSearch.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            await NotebookRefreshAsync(true);
        };
        var searchButton = StudyNoteButton("搜索");
        searchButton.Click += async (_, _) => await NotebookRefreshAsync(true);
        var searchRow = new StackPanel { Orientation = Orientation.Horizontal };
        searchRow.Children.Add(notebookSearch);
        searchRow.Children.Add(searchButton);
        filters.Children.Add(StudyNoteField("搜索", searchRow));
        var fieldCombo = (Style)FindResource("FieldComboBox");
        notebookSubject = new ComboBox { Style = fieldCombo, Width = 126, FontSize = 12.5 };
        notebookMasteryFilter = new ComboBox { Style = fieldCombo, Width = 116, FontSize = 12.5 };
        notebookTagFilter = new ComboBox { Style = fieldCombo, Width = 124, FontSize = 12.5 };
        notebookSort = new ComboBox { Style = fieldCombo, Width = 146, FontSize = 12.5 };
        notebookSubject.SelectionChanged += NotebookFilterChanged;
        notebookMasteryFilter.SelectionChanged += NotebookFilterChanged;
        notebookTagFilter.SelectionChanged += NotebookFilterChanged;
        notebookSort.SelectionChanged += NotebookFilterChanged;
        filters.Children.Add(StudyNoteField("科目", notebookSubject));
        filters.Children.Add(StudyNoteField("掌握状态", notebookMasteryFilter));
        filters.Children.Add(StudyNoteField("标签", notebookTagFilter));
        filters.Children.Add(StudyNoteField("排序", notebookSort));
        var reset = StudyNoteButton("清除筛选");
        reset.Click += async (_, _) => await NotebookResetFiltersAsync();
        filters.Children.Add(StudyNoteField(" ", reset));
        Grid.SetRow(filters, 1);
        grid.Children.Add(filters);

        var tagExpander = new Expander
        {
            Header = "标签管理（新增 / 重命名 / 删除；重名会被拒绝）",
            FontSize = 12.5,
            Foreground = StudyNoteBrush("#355E58"),
            Margin = new Thickness(0, 2, 0, 8)
        };
        var tagBody = new StackPanel { Margin = new Thickness(4, 8, 0, 2) };
        var newTagRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var newTagBox = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 170, MaxLength = 20, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "新标签名（最多20字）" };
        var addTag = StudyNoteButton("新建标签", true);
        addTag.Click += async (_, _) =>
        {
            if (!NotebookCanMutate()) return;
            var name = newTagBox.Text.Trim();
            if (name.Length == 0) { NotebookSetStatus("请输入标签名。"); return; }
            notebookBusy = true;
            var epoch = notebookEpoch;
            try
            {
                var result = await StudyNoteApi.CreateTagAsync(name, lifetime.Token);
                if (epoch != notebookEpoch || !NotebookActive) return;
                newTagBox.Text = "";
                // New tag immediately joins the tag filter choices (and the tag manager).
                NotebookApplyTagCreatedLocally(result.Tag);
                NotebookSetStatus("已新建标签：" + result.Tag.Name);
                await NotebookRefreshAsync(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("新建标签失败：" + UiFailureText(ex)); }
            finally { if (epoch == notebookEpoch) notebookBusy = false; }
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
        notebookTagRows = new StackPanel();
        tagBody.Children.Add(notebookTagRows);
        tagExpander.Content = tagBody;
        Grid.SetRow(tagExpander, 2);
        grid.Children.Add(tagExpander);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) };
        notebookCards = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        scroll.Content = notebookCards;
        Grid.SetRow(scroll, 3);
        grid.Children.Add(scroll);
        notebookCardsScroll = scroll;
        var readingHost = NotebookBuildReadingHost();
        Grid.SetRow(readingHost, 3);
        grid.Children.Add(readingHost);

        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        notebookStatusText = new TextBlock { Text = notebookStatus, FontSize = 12, Foreground = StudyNoteBrush("#516461"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        notebookLoadMore = StudyNoteButton("加载更多（更早保存的摘录）");
        notebookLoadMore.Click += async (_, _) => await NotebookLoadMoreAsync();
        notebookLoadMore.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(notebookLoadMore, Dock.Right);
        footer.Children.Add(notebookLoadMore);
        footer.Children.Add(notebookStatusText);
        Grid.SetRow(footer, 4);
        grid.Children.Add(footer);
        shell.Child = grid;
        NotebookHost.Children.Clear();
        NotebookHost.Children.Add(shell);
        notebookStatusText.Text = notebookStatus;
        NotebookApplyReadingMode();
    }

    private bool NotebookCanMutate()
    {
        if (!NotebookActive) return false;
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return false; }
        if (notebookEditState != null)
        {
            NotebookSetStatus("请先保存或取消正在编辑的摘录。");
            return false;
        }
        return true;
    }

    private async Task NotebookResetFiltersAsync()
    {
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        notebookPopulatingFilters = true;
        try
        {
            if (notebookSearch != null) notebookSearch.Text = "";
            NotebookSelectFirst(notebookSubject);
            NotebookSelectFirst(notebookMasteryFilter);
            NotebookSelectFirst(notebookTagFilter);
            if (notebookSort != null) notebookSort.SelectedIndex = 0;
        }
        finally { notebookPopulatingFilters = false; }
        await NotebookRefreshAsync(true);
    }

    private static void NotebookSelectFirst(ComboBox? box)
    {
        if (box != null && box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private async void NotebookFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (notebookBuilding || notebookPopulatingFilters || !NotebookActive) return;
        if (notebookEditState != null)
        {
            NotebookSetStatus("请先保存或取消正在编辑的摘录。");
            return;
        }
        await NotebookRefreshAsync(true);
    }

    private void NotebookPopulateFilters()
    {
        if (notebookSubject == null || notebookMasteryFilter == null || notebookTagFilter == null || notebookSort == null) return;
        notebookPopulatingFilters = true;
        notebookBuilding = true;
        try
        {
            var subjectChoices = new[] { new StudyNoteChoice { Value = StudyNoteAllSubjects, Label = "全部科目" } }
                .Concat((notebookMeta?.Subjects ?? new List<string>()).Select(s => new StudyNoteChoice { Value = s, Label = s }))
                .Append(new StudyNoteChoice { Value = "未分类", Label = "未分类" })
                .GroupBy(x => x.Value).Select(g => g.First());
            NotebookSetChoices(notebookSubject, subjectChoices);
            NotebookSetChoices(notebookMasteryFilter, new[] { new StudyNoteChoice { Value = StudyNoteAllMastery, Label = "全部状态" } }
                .Concat(StudyNoteMastery.Select(x => new StudyNoteChoice { Value = x.Code, Label = x.Label })));
            NotebookSetChoices(notebookTagFilter, new[] { new StudyNoteChoice { Value = StudyNoteAllTags, Label = "全部标签" } }
                .Concat((notebookMeta?.Tags ?? new List<StudioTag>()).Select(t => new StudyNoteChoice { Value = t.Id, Label = t.Name })));
            NotebookSetChoices(notebookSort, new[]
            {
                new StudyNoteChoice { Value = "subject", Label = "按科目/知识点" },
                new StudyNoteChoice { Value = "time", Label = "按最近更新" },
                new StudyNoteChoice { Value = "mastery", Label = "按掌握状态" },
                new StudyNoteChoice { Value = "category", Label = "按知识分类" }
            });
        }
        finally
        {
            notebookPopulatingFilters = false;
            notebookBuilding = false;
        }
        NotebookRenderTagManager();
    }

    private static void NotebookSetChoices(ComboBox box, IEnumerable<StudyNoteChoice> choices)
    {
        var previous = (box.SelectedItem as StudyNoteChoice)?.Value ?? "";
        var list = choices.ToList();
        box.ItemsSource = list;
        box.SelectedItem = list.FirstOrDefault(x => x.Value == previous) ?? list.FirstOrDefault();
    }

    private (string? Query, string? Subject, string? Mastery, string? Tag, string Sort) NotebookReadFilter()
    {
        var subject = (notebookSubject?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllSubjects;
        var mastery = (notebookMasteryFilter?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllMastery;
        var tag = (notebookTagFilter?.SelectedItem as StudyNoteChoice)?.Value ?? StudyNoteAllTags;
        var sort = (notebookSort?.SelectedItem as StudyNoteChoice)?.Value ?? "subject";
        return (notebookSearch?.Text?.Trim(), subject == StudyNoteAllSubjects ? null : subject,
            mastery == StudyNoteAllMastery ? "all" : mastery, tag == StudyNoteAllTags ? null : tag, sort);
    }

    private static string NotebookFilterKey((string? Query, string? Subject, string? Mastery, string? Tag, string Sort) filter) =>
        string.Join("\u001f", filter.Query ?? "", filter.Subject ?? "", filter.Mastery ?? "", filter.Tag ?? "", filter.Sort ?? "");

    private void NotebookUpdateLoadMoreButton()
    {
        if (notebookLoadMore == null) return;
        var filterMatches = notebookCommittedFilterKey == NotebookFilterKey(NotebookReadFilter());
        var visible = notebookHasMore && !notebookListRefreshing && notebookEditState == null && filterMatches;
        notebookLoadMore.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        notebookLoadMore.IsEnabled = visible && !notebookLoadMoreInFlight;
        notebookLoadMore.Content = notebookLoadMoreFailed
            ? $"加载第 {Math.Max(1, notebookLoadMoreFailedPage)} 页失败，点击重试"
            : notebookLoadMoreInFlight ? "正在加载…" : NotebookLoadMoreLabel;
    }

    // Authoritative read used for reset/search/filter (pagesToLoad=1 unless a pending draft must be
    // restored) and for tag/create mutations (reload every page already shown). Nothing is
    // committed until every requested page succeeded, and a stale version can never mix in.
    private async Task NotebookRefreshAsync(bool resetPage)
    {
        if (!NotebookActive) return;
        NotebookDropForeignDraft();
        var epoch = notebookEpoch;
        var version = ++notebookLoadVersion;
        var api = StudyNoteApi;
        var loadedPages = Math.Max(1, notebookPage);
        if (notebookEditState != null)
            loadedPages = Math.Max(loadedPages, Math.Max(1, notebookEditState.LoadedPage));
        var pagesToLoad = resetPage && notebookEditState == null ? 1 : loadedPages;
        notebookListRefreshing = true;
        notebookLoadMoreInFlight = false;
        notebookLoadMoreQueued = false;
        notebookLoadMoreFailed = false;
        NotebookUpdateLoadMoreButton();
        try
        {
            if (resetPage) NotebookSetStatus("正在读取整理本…");
            var meta = await api.GetNotebookMetaAsync(lifetime.Token);
            if (epoch != notebookEpoch || version != notebookLoadVersion) return;
            var filter = NotebookReadFilter();
            // A tag (or subject/mastery) that vanished between the previous meta and this one
            // must not silently query an empty list while the dropdown shows "all".
            if (filter.Tag is { Length: > 0 } tagFilter && meta.Tags.All(t => t.Id != tagFilter)) filter.Tag = null;
            if (filter.Subject is { Length: > 0 } subjectFilter && subjectFilter != "未分类" && !meta.Subjects.Contains(subjectFilter)) filter.Subject = null;
            if (filter.Mastery is { Length: > 0 } masteryFilter && masteryFilter != "all" && !meta.ByMastery.ContainsKey(masteryFilter)) filter.Mastery = "all";
            var items = new List<StudioEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var total = 0;
            var hasMore = false;
            var lastPage = 0;
            var gotAny = false;
            for (var page = 1; page <= pagesToLoad; page++)
            {
                var list = await api.ListEntriesAsync(page, NotebookPageSize, filter.Query, filter.Subject,
                    filter.Mastery, filter.Tag, filter.Sort, lifetime.Token);
                if (epoch != notebookEpoch || version != notebookLoadVersion) return;
                gotAny = true;
                total = list.Total;
                hasMore = list.HasMore;
                lastPage = page;
                var got = 0;
                foreach (var entry in list.Items ?? new List<StudioEntry>())
                {
                    got++;
                    if (ids.Add(entry.Id)) items.Add(entry);
                }
                if (!list.HasMore || got == 0) break;
            }
            if (!gotAny) return;
            notebookMeta = meta;
            notebookEntries.Clear();
            notebookEntries.AddRange(items);
            notebookTotal = total;
            notebookHasMore = hasMore;
            notebookPage = Math.Max(1, lastPage);
            notebookCommittedFilterKey = NotebookFilterKey(filter);
            notebookLoadMoreFailed = false;
            NotebookPopulateFilters();
            NotebookRenderCards(resetPage);
            if (string.IsNullOrEmpty(notebookStatus) || notebookStatus.StartsWith("正在读取")) NotebookSetStatus("");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == notebookEpoch && version == notebookLoadVersion)
                NotebookSetStatus("读取整理本失败：" + UiFailureText(ex));
        }
        finally
        {
            if (epoch == notebookEpoch && version == notebookLoadVersion)
            {
                notebookListRefreshing = false;
                NotebookUpdateLoadMoreButton();
            }
        }
    }

    private async Task NotebookLoadMoreAsync()
    {
        if (!NotebookActive) return;
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (notebookBusy || notebookListRefreshing) return;
        if (notebookLoadMoreInFlight)
        {
            // Single-flight: only one extra click may wait for the in-flight page.
            notebookLoadMoreQueued = true;
            return;
        }
        if (!notebookHasMore) { NotebookUpdateLoadMoreButton(); return; }
        await NotebookAppendNextPageAsync();
    }

    private async Task NotebookAppendNextPageAsync()
    {
        if (!NotebookActive || notebookBusy || notebookListRefreshing || notebookEditState != null) return;
        if (notebookLoadMoreInFlight) { notebookLoadMoreQueued = true; return; }
        if (!notebookHasMore) return;
        var filter = NotebookReadFilter();
        var filterKey = NotebookFilterKey(filter);
        if (filterKey != notebookCommittedFilterKey) return;
        var epoch = notebookEpoch;
        var version = notebookLoadVersion;
        var api = StudyNoteApi;
        // The target page is request-local. notebookPage is committed only from a successful
        // response, so a failure (or a reset that changes the epoch/version) leaves it untouched.
        var targetPage = Math.Max(1, notebookPage) + 1;
        notebookLoadMoreInFlight = true;
        notebookLoadMoreQueued = false;
        notebookLoadMoreFailed = false;
        NotebookUpdateLoadMoreButton();
        NotebookSetStatus($"正在加载第 {targetPage} 页…");
        try
        {
            var list = await api.ListEntriesAsync(targetPage, NotebookPageSize, filter.Query, filter.Subject,
                filter.Mastery, filter.Tag, filter.Sort, lifetime.Token);
            if (epoch != notebookEpoch || version != notebookLoadVersion || !NotebookActive) return;
            if (NotebookFilterKey(NotebookReadFilter()) != filterKey) return;
            var ids = new HashSet<string>(notebookEntries.Select(x => x.Id), StringComparer.Ordinal);
            var got = 0;
            foreach (var entry in list.Items ?? new List<StudioEntry>())
            {
                got++;
                if (ids.Add(entry.Id)) notebookEntries.Add(entry);
            }
            notebookTotal = list.Total;
            notebookHasMore = list.HasMore;
            notebookPage = list.Page > 0 ? list.Page : targetPage;
            notebookLoadMoreFailed = false;
            NotebookRenderCards();
            NotebookSetStatus(got == 0 ? "没有更多摘录了。" : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == notebookEpoch && version == notebookLoadVersion)
            {
                notebookLoadMoreFailed = true;
                notebookLoadMoreFailedPage = targetPage;
                NotebookSetStatus($"加载第 {targetPage} 页失败，已保留已加载的 {notebookEntries.Count} 条：{UiFailureText(ex)}");
            }
        }
        finally
        {
            if (epoch == notebookEpoch && version == notebookLoadVersion)
            {
                notebookLoadMoreInFlight = false;
                NotebookUpdateLoadMoreButton();
                if (notebookLoadMoreQueued && !notebookLoadMoreFailed && notebookHasMore)
                {
                    notebookLoadMoreQueued = false;
                    _ = NotebookAppendNextPageAsync();
                }
                else
                {
                    notebookLoadMoreQueued = false;
                }
            }
        }
    }

    private void NotebookRenderTagManager()
    {
        if (notebookTagRows == null) return;
        notebookTagRows.Children.Clear();
        var tags = notebookMeta?.Tags ?? new List<StudioTag>();
        if (tags.Count == 0)
        {
            notebookTagRows.Children.Add(StudyNoteLabel("还没有标签，可在上方新建。", 12));
            return;
        }
        foreach (var tag in tags)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            var name = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = tag.Name, Width = 160, MaxLength = 20, Padding = new Thickness(8, 5, 8, 5), FontSize = 12.5, ToolTip = "标签名" };
            var save = StudyNoteButton("重命名");
            save.Click += async (_, _) => await NotebookRenameTagAsync(tag, name.Text);
            var delete = StudyNoteButton("删除");
            delete.Click += async (_, _) => await NotebookDeleteTagAsync(tag);
            row.Children.Add(name);
            row.Children.Add(save);
            row.Children.Add(delete);
            if (tag.Builtin) row.Children.Add(StudyNoteLabel("内置", 11));
            notebookTagRows.Children.Add(row);
        }
    }

    private async Task NotebookRenameTagAsync(StudioTag tag, string newName)
    {
        if (!NotebookCanMutate()) return;
        var name = (newName ?? "").Trim();
        if (name.Length == 0) { NotebookSetStatus("标签名不能为空。"); return; }
        if (name == tag.Name) { NotebookSetStatus("标签名没有变化。"); return; }
        notebookBusy = true;
        var epoch = notebookEpoch;
        var api = StudyNoteApi;
        try
        {
            var result = await api.RenameTagAsync(tag.Id, name, lifetime.Token);
            if (epoch != notebookEpoch || !NotebookActive) return;
            var freshName = string.IsNullOrWhiteSpace(result?.Tag?.Name) ? name : result!.Tag.Name;
            // Local authority first: every already-loaded page, the tag filter labels and the tag
            // manager immediately show the new name; the stale outline can no longer repaint.
            NotebookApplyTagRenameLocally(tag.Id, freshName);
            NotebookSetStatus("已重命名标签。");
            if (notebookReadingMode) await NotebookRefreshReadingAsync();
            if (epoch != notebookEpoch || !NotebookActive) return;
            await NotebookRefreshAsync(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("重命名失败：" + UiFailureText(ex)); }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookDeleteTagAsync(StudioTag tag)
    {
        if (!NotebookCanMutate()) return;
        var confirm = MessageBox.Show(this, $"确定删除标签「{tag.Name}」吗？摘录本身不会被删除，只会移除这个标签。", "删除标签",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        notebookBusy = true;
        var epoch = notebookEpoch;
        var api = StudyNoteApi;
        try
        {
            await api.DeleteTagAsync(tag.Id, lifetime.Token);
            if (epoch != notebookEpoch || !NotebookActive) return;
            // Removes the tag from meta + every loaded entry and, when it was the selected tag
            // filter, falls back to "全部标签" without firing a second refresh. Other filters stay.
            NotebookApplyTagDeletedLocally(tag.Id);
            NotebookSetStatus("已删除标签，相关摘录仍保留。");
            if (notebookReadingMode) await NotebookRefreshReadingAsync();
            if (epoch != notebookEpoch || !NotebookActive) return;
            await NotebookRefreshAsync(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("删除标签失败：" + UiFailureText(ex)); }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    // Local authority after a successful tag rename: meta.Tags, every loaded entry tag and the
    // generated filter/tag-manager labels all point at the same tag instances and show the new
    // name immediately. The cached outline is cleared and its version bumped so a late reading
    // response (or the extras toggle replaying notebookLastOutline) cannot repaint the old name.
    private void NotebookApplyTagRenameLocally(string tagId, string newName)
    {
        notebookReadingVersion++;
        notebookLastOutline = null;
        var seen = new HashSet<StudioTag>(ReferenceEqualityComparer.Instance);
        void Rename(IEnumerable<StudioTag> tags)
        {
            foreach (var candidate in tags)
                if (candidate.Id == tagId && seen.Add(candidate)) candidate.Name = newName;
        }
        Rename(notebookMeta?.Tags ?? new List<StudioTag>());
        foreach (var entry in notebookEntries) Rename(entry.Tags);
        NotebookPopulateFilters();
        NotebookRenderCards(false);
    }

    private void NotebookApplyTagDeletedLocally(string tagId)
    {
        notebookReadingVersion++;
        notebookLastOutline = null;
        notebookMeta?.Tags.RemoveAll(t => t.Id == tagId);
        foreach (var entry in notebookEntries) entry.Tags.RemoveAll(t => t.Id == tagId);
        notebookEditState?.TagIds.Remove(tagId);
        NotebookPopulateFilters();
        NotebookRenderCards(false);
    }

    private void NotebookApplyTagCreatedLocally(StudioTag tag)
    {
        notebookMeta ??= new StudioMeta();
        if (notebookMeta.Tags.All(t => t.Id != tag.Id)) notebookMeta.Tags.Add(tag);
        NotebookPopulateFilters();
    }

    private static string StudyNoteWhen(string? iso)
    {
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            return when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(iso) ? "" : iso!;
    }

    private static string StudyNoteMasteryLabel(string? code) =>
        StudyNoteMastery.FirstOrDefault(x => x.Code == code).Label ?? "未标记";

    private static string StudyNoteEsc(string? text) => (text ?? "").Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>");

    private static string NotebookMarkdown(IEnumerable<StudioBlock> blocks)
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
                        string Row(List<string> cells) => "| " + string.Join(" | ", Enumerable.Range(0, columns).Select(i => StudyNoteEsc(i < cells.Count ? cells[i] : ""))) + " |";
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

    private static string NotebookCopyText(StudioEntry entry)
    {
        var md = NotebookMarkdown(entry.Blocks);
        var images = entry.Blocks.Where(x => x.Type == "image").Select(x => $"[图片：{x.Alt ?? x.Name ?? "图片"}]").ToList();
        var all = new List<string>();
        if (md.Length > 0) all.Add(md);
        all.AddRange(images);
        if (all.Count == 0 && !string.IsNullOrWhiteSpace(entry.PlainText)) all.Add(entry.PlainText);
        if (!string.IsNullOrWhiteSpace(entry.Note)) all.Add("备注：" + entry.Note);
        return string.Join("\n\n", all);
    }

    private void NotebookRenderCards(bool syncReading = true)
    {
        if (notebookCards == null) return;
        NotebookCaptureEdit();
        notebookBuilding = true;
        try
        {
            notebookCards.Children.Clear();
            if (notebookCountText != null)
                notebookCountText.Text = notebookMeta == null
                    ? "仅显示你主动摘录的内容；学生专属，教师不可访问。"
                    : $"共 {notebookMeta.Total} 条摘录 · 未分类 {notebookMeta.Uncategorized} 条 · 当前筛选 {notebookTotal} 条";
            NotebookUpdateLoadMoreButton();
            if (notebookEntries.Count == 0)
            {
                var empty = new Border { Background = StudyNoteBrush("#F5FAF9"), CornerRadius = new CornerRadius(12), Padding = new Thickness(18), Margin = new Thickness(0, 8, 0, 8) };
                empty.Child = new TextBlock
                {
                    Text = "还没有符合条件的摘录。\n在 AI 回答、练习或点评中，用鼠标左键精确选取想要保留的半句或一小段，再点击浮动条上的「加入整理本」。只保存你选中的内容。",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = StudyNoteBrush("#516461"), LineHeight = 22
                };
                notebookCards.Children.Add(empty);
                return;
            }
            foreach (var entry in notebookEntries)
            {
                if (notebookEditState?.EntryId == entry.Id) notebookCards.Children.Add(NotebookBuildEditCard(entry));
                else notebookCards.Children.Add(NotebookBuildCard(entry));
            }
        }
        finally { notebookBuilding = false; }
        NotebookApplyReadingMode();
        if (notebookReadingMode && syncReading) _ = NotebookRefreshReadingAsync();
    }

    private Border NotebookBuildCard(StudioEntry entry)
    {
        var card = new Border
        {
            Background = StudyNoteBrush("#FCFEFE"), BorderBrush = StudyNoteBrush("#D8E7E4"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 10), Margin = new Thickness(0, 0, 0, 11)
        };
        var stack = new StackPanel();
        card.Child = stack;
        var title = $"{(string.IsNullOrWhiteSpace(entry.Subject) ? "未分类" : entry.Subject)} · {(string.IsNullOrWhiteSpace(entry.Topic) ? "未分类" : entry.Topic)}";
        var head = new WrapPanel();
        head.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#173A36"), Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new Border
        {
            Background = StudyNoteBrush("#E8F5F2"), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "掌握：" + StudyNoteMasteryLabel(entry.Mastery), FontSize = 12, Foreground = StudyNoteBrush("#0B6B61") }
        });
        if (entry.Tags.Count > 0)
            head.Children.Add(new TextBlock { Text = "标签：" + string.Join("、", entry.Tags.Select(t => t.Name)), FontSize = 12, Foreground = StudyNoteBrush("#516461"), Margin = new Thickness(0, 0, 10, 4), VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(head);
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(StudyNoteWhen(entry.UpdatedAt))) metaParts.Add("更新 " + StudyNoteWhen(entry.UpdatedAt));
        metaParts.Add(entry.SourceState switch { "valid" => "来源可跳转", "invalid" => "来源已失效", "cleared" => "来源已清除", _ => "无来源" });
        stack.Children.Add(StudyNoteLabel(string.Join(" · ", metaParts), 11.5));
        if (entry.Source != null && !string.IsNullOrWhiteSpace(entry.Source.SessionId))
        {
            var question = string.IsNullOrWhiteSpace(entry.Source.Question) ? "（未保留原问题）" : entry.Source.Question!;
            if (question.Length > 100) question = question[..100] + "…";
            var source = new TextBlock { Text = "来源问题：" + question, FontSize = 12, Foreground = StudyNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), ToolTip = $"原会话：{entry.Source.SessionId}\n原轮次：{entry.Source.TurnId}" };
            stack.Children.Add(source);
        }
        var masked = notebookMasked.Contains(entry.Id);
        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var edit = StudyNoteButton("编辑");
        edit.Click += (_, _) => NotebookBeginEdit(entry);
        var copy = StudyNoteButton("复制");
        copy.Click += (_, _) => NotebookCopy(entry);
        var delete = StudyNoteButton("删除");
        delete.Click += async (_, _) => await NotebookDeleteEntryAsync(entry);
        var mask = StudyNoteButton(masked ? "显示答案" : "遮住复现");
        mask.Click += (_, _) => NotebookToggleMask(entry);
        actions.Children.Add(edit);
        actions.Children.Add(copy);
        actions.Children.Add(delete);
        actions.Children.Add(mask);
        stack.Children.Add(actions);
        if (masked)
        {
            var cover = new Border { Background = StudyNoteBrush("#EAF4F2"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Margin = new Thickness(0, 4, 0, 6) };
            cover.Child = new TextBlock { Text = "内容已遮挡 · 先独立回忆，再点击「显示答案」核对。", FontSize = 12.5, Foreground = StudyNoteBrush("#355E58"), TextWrapping = TextWrapping.Wrap };
            stack.Children.Add(cover);
            return card;
        }
        if (!string.IsNullOrWhiteSpace(entry.Note))
        {
            var note = new Border { Background = StudyNoteBrush("#FFF8E8"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 3, 0, 6) };
            note.Child = new TextBlock { Text = "我的备注：" + entry.Note, FontSize = 12.5, Foreground = StudyNoteBrush("#6B4B16"), TextWrapping = TextWrapping.Wrap };
            stack.Children.Add(note);
        }
        var markdown = NotebookMarkdown(entry.Blocks);
        if (markdown.Length > 0)
        {
            var view = new MarkdownView { Text = markdown, Compact = true, Selectable = true, FontSize = 13.5, Margin = new Thickness(0, 4, 0, 4) };
            stack.Children.Add(view);
        }
        else if (string.IsNullOrWhiteSpace(string.Join("", entry.Blocks.Where(b => b.Type == "image").Select(b => b.AssetId))) && !string.IsNullOrWhiteSpace(entry.PlainText))
        {
            stack.Children.Add(new TextBlock { Text = entry.PlainText, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Margin = new Thickness(0, 4, 0, 4) });
        }
        var epoch = notebookEpoch;
        foreach (var block in entry.Blocks.Where(b => b.Type == "image" && !string.IsNullOrWhiteSpace(b.AssetId)))
        {
            var image = new Image { MaxWidth = 520, MaxHeight = 320, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 2), ToolTip = block.Alt ?? block.Name };
            var holder = new StackPanel { Margin = new Thickness(0, 2, 0, 6) };
            holder.Children.Add(image);
            var caption = new TextBlock { Text = "本地加密图片：" + (block.Name ?? block.Alt ?? "图片"), FontSize = 11.5, Foreground = StudyNoteBrush("#5B706D"), TextWrapping = TextWrapping.Wrap };
            holder.Children.Add(caption);
            stack.Children.Add(holder);
            _ = NotebookLoadImageAsync(epoch, entry.Id, block.AssetId!, image, caption);
        }
        var quick = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        quick.Children.Add(StudyNoteLabel("快速标记掌握：", 11.5));
        foreach (var (code, label) in StudyNoteMastery)
        {
            var current = entry.Mastery == code;
            var button = StudyNoteButton(label);
            if (current)
            {
                button.Background = StudyNoteBrush("#DDF3EE");
                button.FontWeight = FontWeights.SemiBold;
                button.BorderBrush = StudyNoteBrush("#5CAFA4");
                button.ToolTip = "当前掌握状态：" + label;
            }
            button.Click += async (_, _) => await NotebookQuickMasteryAsync(entry, code);
            quick.Children.Add(button);
        }
        stack.Children.Add(quick);
        if (entry.Source != null && !string.IsNullOrWhiteSpace(entry.Source.SessionId))
        {
            var sourceActions = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            var jump = StudyNoteButton("回到原对话这一轮");
            jump.Click += async (_, _) => await NotebookJumpToSourceAsync(entry);
            sourceActions.Children.Add(jump);
            if (entry.SourceState != "cleared")
            {
                var clear = StudyNoteButton("清除来源关联");
                clear.Click += async (_, _) => await NotebookClearSourceAsync(entry);
                sourceActions.Children.Add(clear);
            }
            stack.Children.Add(sourceActions);
        }
        return card;
    }

    private void NotebookToggleMask(StudioEntry entry)
    {
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (!notebookMasked.Add(entry.Id)) notebookMasked.Remove(entry.Id);
        NotebookRenderCards();
    }

    private void NotebookCopy(StudioEntry entry)
    {
        try
        {
            var text = NotebookCopyText(entry);
            if (text.Length == 0) { NotebookSetStatus("这条摘录没有可复制的文字。"); return; }
            Clipboard.SetText(text);
            NotebookSetStatus("已复制摘录内容（不含其他摘录或对话旁文）。");
        }
        catch (Exception ex) { NotebookSetStatus("复制失败：" + ex.Message); }
    }

    private async Task NotebookLoadImageAsync(int epoch, string entryId, string assetId, Image image, TextBlock caption)
    {
        try
        {
            if (notebookImageCache.TryGetValue(assetId, out var cached))
            {
                if (epoch == notebookEpoch) { NotebookFitImage(image, cached); image.Source = cached; }
                return;
            }
            var bytes = await StudyNoteApi.DownloadAssetAsync(assetId, lifetime.Token);
            if (epoch != notebookEpoch || bytes.Length == 0) return;
            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(bytes))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
            }
            notebookImageCache[assetId] = bitmap;
            if (epoch == notebookEpoch) { NotebookFitImage(image, bitmap); image.Source = bitmap; }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (epoch == notebookEpoch) caption.Text = "本地图片暂不可用（摘录文字仍保留）。";
        }
    }

    private static void NotebookFitImage(Image image, BitmapImage bitmap)
    {
        // Never upscale a tiny thumbnail to the card's full maximum; keep the stored aspect ratio.
        var pixelWidth = Math.Max(1, bitmap.PixelWidth);
        var pixelHeight = Math.Max(1, bitmap.PixelHeight);
        var scale = Math.Min(1, Math.Min(520.0 / pixelWidth, 320.0 / pixelHeight));
        image.Width = Math.Max(1, pixelWidth * scale);
        image.Height = Math.Max(1, pixelHeight * scale);
    }
}
