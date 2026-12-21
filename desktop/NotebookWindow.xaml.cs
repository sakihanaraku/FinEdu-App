using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>我的整理本：学生私有整理条目的浏览、筛选、复习、来源回跳与标签管理入口。</summary>
public partial class NotebookWindow : Window
{
    private const int PageSize = 20;

    private static readonly Brush InkBrush = NotebookShared.Brush("#172F39");
    private static readonly Brush MutedBrush = NotebookShared.Brush("#5B727B");
    private static readonly Brush TealBrush = NotebookShared.Brush("#006C63");
    private static readonly Brush LineBrush = NotebookShared.Brush("#DCE5E6");
    private static readonly Brush SurfaceBrush = NotebookShared.Brush("#F3F6F6");
    private static readonly Brush NoteBrush = NotebookShared.Brush("#F7FAFA");
    private static readonly Brush DangerBrush = NotebookShared.Brush("#A23B2A");
    private static readonly Brush DangerLineBrush = NotebookShared.Brush("#F0D5CE");
    private static readonly Brush NoticeOkBg = NotebookShared.Brush("#EAF6F3");
    private static readonly Brush NoticeOkLine = NotebookShared.Brush("#BFE3DC");
    private static readonly Brush NoticeOkInk = NotebookShared.Brush("#00564F");
    private static readonly Brush NoticeErrBg = NotebookShared.Brush("#FDF0EC");
    private static readonly Brush NoticeErrLine = NotebookShared.Brush("#F2C9BF");
    private static readonly Brush NoticeErrInk = NotebookShared.Brush("#8F2F1E");

    private static readonly List<FilterOption> MasteryFilters = new()
    {
        new FilterOption("全部掌握状态", "all"),
        new FilterOption("不熟", "unfamiliar"),
        new FilterOption("模糊", "fuzzy"),
        new FilterOption("懂了", "understood"),
        new FilterOption("未标记", "unmarked"),
    };

    private static readonly List<FilterOption> SortOptions = new()
    {
        new FilterOption("按科目", "subject"),
        new FilterOption("按时间", "time"),
        new FilterOption("按掌握度", "mastery"),
        new FilterOption("按分类", "category"),
    };

    private readonly StudioApi _api;
    private readonly Func<string, string, string?, Task<bool>> _navigateToSource;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private readonly List<StudioEntry> _entries = new();
    private readonly List<StudioTag> _tags = new();
    private readonly HashSet<string> _revealed = new();
    private readonly HashSet<string> _masteryBusy = new();
    private readonly Dictionary<string, BitmapSource> _imageCache = new(StringComparer.Ordinal);

    private DispatcherTimer? _noticeTimer;
    private int _noticeSeq;

    private StudioMeta? _meta;
    private string _query = "";
    private string _subject = "all";
    private string _mastery = "all";
    private string _tag = "all";
    private string _sort = "subject";
    private string _appliedSignature = "\u0000";
    private int _page = 1;
    private int _total;
    private bool _hasMore;
    private bool _loadingMore;
    private bool _reviewMode;
    private bool _syncingFilterUi;
    private bool _suppressMastery;
    private bool _closingForApp;
    private bool _closed;
    private bool _loadedOnce;
    private int _listVersion;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _renderCts;
    private Task? _initialLoadTask;

    /// <summary>Creates the notebook window. MainWindow owns showing/activating it.</summary>
    /// <exception cref="InvalidOperationException">Thrown for non-student accounts.</exception>
    internal NotebookWindow(StudioApi api, Func<string, string, string?, Task<bool>> navigateToSource)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _navigateToSource = navigateToSource ?? throw new ArgumentNullException(nameof(navigateToSource));
        if (!api.IsStudent) throw new InvalidOperationException("教师无权访问学生整理本。");

        InitializeComponent();

        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await RunSafe(ApplyFiltersAsync);
        };

        SearchBox.GotKeyboardFocus += (_, _) => UpdateSearchHint();
        SearchBox.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateSearchHint), DispatcherPriority.Input);

        Loaded += OnLoaded;
        UpdateSearchHint();
    }

    // ------------------------------------------------------------------
    // Lifecycle / entry points used by MainWindow and StudioWindow
    // ------------------------------------------------------------------

    /// <summary>
    /// Opens the new-entry editor prefilled with an excerpt draft. Shows the window and loads the
    /// first page when needed. Returns true only when a brand-new, non-duplicate entry was saved.
    /// </summary>
    internal async Task<bool> OpenDraftAsync(IReadOnlyList<StudioBlock> blocks, StudioSource? source, string? question)
    {
        if (_closed) return false;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        try { Activate(); } catch { /* activation is best effort */ }
        try { await EnsureLoadedAsync(); } catch { /* editor still works if the list failed to load */ }
        if (_closed) return false;

        var initial = new List<StudioBlock>();
        if (blocks is not null)
        {
            foreach (var block in blocks)
            {
                if (block is not null) initial.Add(block.Clone());
            }
        }

        var editor = new EntryEditorWindow(_api, initialBlocks: initial, entry: null, source: source, question: question, tags: _tags)
        {
            Owner = this,
        };
        var saved = editor.ShowDialog() == true && editor.SavedEntry is not null;
        if (!saved) return false;

        var ok = await RefreshAfterMutationAsync();
        if (ok) SetNotice("已保存到整理本。", false);
        return true;
    }

    /// <summary>Really closes the window when the application is shutting down (bypasses hide-on-close).</summary>
    internal void CloseForApp()
    {
        if (_closed) return;
        _closingForApp = true;
        _searchTimer.Stop();
        _noticeTimer?.Stop();
        CancelAllRequests();
        try { Close(); } catch { /* already gone */ }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingForApp)
        {
            // User close (X / Alt+F4 / "关闭/返回") only hides; MainWindow reuses the instance.
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CancelAllRequests();
        _searchTimer.Stop();
        _noticeTimer?.Stop();
        base.OnClosed(e);
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        try { await EnsureLoadedAsync(); }
        catch { /* EnsureLoadedAsync already surfaces friendly errors */ }
    }

    private Task EnsureLoadedAsync()
    {
        _initialLoadTask ??= RunInitialAsync();
        return _initialLoadTask;
    }

    private async Task RunInitialAsync()
    {
        try
        {
            await FetchFirstPageAsync(reloadFilters: true, resetReveal: true);
        }
        catch (Exception ex)
        {
            if (!_closed) ShowError(NotebookShared.ErrorText(ex, "无法读取整理本，请稍后重试。"));
        }
    }

    private async Task StartInitialLoadAsync()
    {
        _initialLoadTask = RunInitialAsync();
        await _initialLoadTask;
    }

    private void CancelAllRequests()
    {
        try { _listCts?.Cancel(); } catch { }
        try { _renderCts?.Cancel(); } catch { }
    }

    private async Task RunSafe(Func<Task> action, string fallback = "操作失败，请稍后重试。")
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            SetNotice(NotebookShared.ErrorText(ex, fallback), true, autoHide: false);
        }
    }

    // ------------------------------------------------------------------
    // Data loading
    // ------------------------------------------------------------------

    private string FilterSignature() => string.Join("\u001f", _query, _subject, _mastery, _tag, _sort);

    private static string? QueryOrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NullIfAll(string value) => string.IsNullOrEmpty(value) || value == "all" ? null : value;

    private async Task<bool> FetchFirstPageAsync(bool reloadFilters, bool resetReveal)
    {
        if (_closed) return false;

        var cts = new CancellationTokenSource();
        var old = _listCts;
        _listCts = cts;
        try { old?.Cancel(); } catch { }
        old?.Dispose();
        var version = ++_listVersion;

        _loadingMore = false;
        LoadMoreBar.Visibility = Visibility.Collapsed;
        LoadMoreButton.IsEnabled = true;
        LoadMoreButton.Content = "加载更多";
        if (resetReveal) _revealed.Clear();
        var signature = FilterSignature();
        _appliedSignature = signature;

        SetListState(ListState.Loading);
        CountText.Text = "正在加载…";

        try
        {
            if (reloadFilters)
            {
                var tagsTask = _api.ListTagsAsync(cts.Token);
                var metaTask = _api.GetNotebookMetaAsync(cts.Token);
                await Task.WhenAll(tagsTask, metaTask);
                if (version != _listVersion || cts.IsCancellationRequested || _closed) return false;

                var tagList = tagsTask.Result;
                var meta = metaTask.Result;
                _tags.Clear();
                var incoming = tagList?.Items is { Count: > 0 } ? tagList.Items : (meta?.Tags ?? new List<StudioTag>());
                foreach (var tag in incoming)
                {
                    if (tag is not null && !string.IsNullOrWhiteSpace(tag.Id)) _tags.Add(tag);
                }
                _meta = meta;
                SyncFilterOptions();
                signature = FilterSignature();
                _appliedSignature = signature;
            }

            var page = await _api.ListEntriesAsync(1, PageSize, QueryOrNull(_query), NullIfAll(_subject), NullIfAll(_mastery),
                NullIfAll(_tag), _sort, cts.Token);
            if (version != _listVersion || cts.IsCancellationRequested || _closed) return false;

            _entries.Clear();
            if (page?.Items is not null)
            {
                foreach (var entry in page.Items)
                {
                    if (entry is not null) _entries.Add(entry);
                }
            }
            _total = Math.Max(page?.Total ?? 0, _entries.Count);
            _hasMore = page?.HasMore == true;
            _page = 1;

            RenderCards();
            UpdateListMeta();
            if (_entries.Count == 0)
            {
                UpdateEmptyState();
                SetListState(ListState.Empty);
            }
            else
            {
                SetListState(ListState.Ready);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            // Our own cancellation (a newer request superseded this one) is silent; a request
            // timeout with a live token is a real error and must leave the loading state.
            if (version != _listVersion || _closed || cts.IsCancellationRequested) return false;
            _appliedSignature = "\u0000";
            ShowError("请求超时，请稍后重试。");
            return false;
        }
        catch (Exception ex)
        {
            if (version != _listVersion || _closed || cts.IsCancellationRequested) return false;
            _appliedSignature = "\u0000";
            ShowError(NotebookShared.ErrorText(ex, "无法读取整理本，请稍后重试。"));
            return false;
        }
    }

    private async Task ApplyFiltersAsync()
    {
        _searchTimer.Stop();
        _query = (SearchBox.Text ?? "").Trim();
        if (_meta is null)
        {
            await StartInitialLoadAsync();
            return;
        }
        if (_appliedSignature == FilterSignature()) return;
        _revealed.Clear();
        await FetchFirstPageAsync(reloadFilters: false, resetReveal: true);
    }

    private async Task<bool> RefreshAfterMutationAsync()
    {
        _searchTimer.Stop();
        _query = (SearchBox.Text ?? "").Trim();
        _revealed.Clear();
        return await FetchFirstPageAsync(reloadFilters: true, resetReveal: true);
    }

    private async Task RefreshAsync()
    {
        if (_closed) return;
        _searchTimer.Stop();
        _query = (SearchBox.Text ?? "").Trim();
        _revealed.Clear();
        if (_meta is null)
        {
            await StartInitialLoadAsync();
            return;
        }
        await FetchFirstPageAsync(reloadFilters: true, resetReveal: true);
    }

    private async Task LoadMoreAsync()
    {
        if (_closed || _loadingMore || !_hasMore) return;
        var nextPage = _page + 1;

        var cts = new CancellationTokenSource();
        var old = _listCts;
        _listCts = cts;
        try { old?.Cancel(); } catch { }
        old?.Dispose();
        var version = ++_listVersion;
        _appliedSignature = FilterSignature();

        _loadingMore = true;
        LoadMoreButton.IsEnabled = false;
        LoadMoreButton.Content = "加载中…";
        try
        {
            var page = await _api.ListEntriesAsync(nextPage, PageSize, QueryOrNull(_query), NullIfAll(_subject),
                NullIfAll(_mastery), NullIfAll(_tag), _sort, cts.Token);
            if (version != _listVersion || cts.IsCancellationRequested || _closed) return;

            var existing = new HashSet<string>(_entries.Select(e => e.Id), StringComparer.Ordinal);
            var added = new List<StudioEntry>();
            if (page?.Items is not null)
            {
                foreach (var entry in page.Items)
                {
                    if (entry is not null && existing.Add(entry.Id)) added.Add(entry);
                }
            }
            _entries.AddRange(added);
            _page = nextPage;
            _total = page?.Total ?? _total;
            _hasMore = page?.HasMore == true && added.Count > 0;
            AppendCards(added);
            if (added.Count == 0 && !_hasMore) SetNotice("没有更多条目了。", false);
        }
        catch (OperationCanceledException)
        {
            if (version == _listVersion && !_closed && !cts.IsCancellationRequested)
            {
                _appliedSignature = "\u0000";
                SetNotice("加载更多超时，请稍后重试。", true, autoHide: false);
            }
        }
        catch (Exception ex)
        {
            if (version == _listVersion && !_closed && !cts.IsCancellationRequested)
            {
                SetNotice("加载更多失败：" + NotebookShared.ErrorText(ex, "请稍后重试。"), true, autoHide: false);
            }
        }
        finally
        {
            if (version == _listVersion)
            {
                _loadingMore = false;
                if (!_closed) UpdateListMeta();
                if (_entries.Count == 0 && !_closed) { UpdateEmptyState(); SetListState(ListState.Empty); }
            }
        }
    }

    // ------------------------------------------------------------------
    // Filter UI
    // ------------------------------------------------------------------

    private void SyncFilterOptions()
    {
        _syncingFilterUi = true;
        try
        {
            var subjects = new List<FilterOption> { new("全部科目", "all") };
            if (_meta?.Subjects is not null)
            {
                foreach (var s in _meta.Subjects)
                {
                    if (!string.IsNullOrWhiteSpace(s) && subjects.All(o => o.Value != s)) subjects.Add(new FilterOption(s, s));
                }
            }
            if (subjects.All(o => o.Value != _subject)) _subject = "all";
            SetOptions(SubjectFilter, subjects, _subject);

            if (MasteryFilters.All(o => o.Value != _mastery)) _mastery = "all";
            SetOptions(MasteryFilter, MasteryFilters, _mastery);

            var tags = new List<FilterOption> { new("全部标签", "all"), new("未分类", "uncategorized") };
            foreach (var t in _tags)
            {
                if (!string.IsNullOrWhiteSpace(t.Id) && tags.All(o => o.Value != t.Id))
                    tags.Add(new FilterOption(string.IsNullOrWhiteSpace(t.Name) ? "（未命名标签）" : t.Name, t.Id));
            }
            if (tags.All(o => o.Value != _tag)) _tag = "all";
            SetOptions(TagFilter, tags, _tag);

            if (SortOptions.All(o => o.Value != _sort)) _sort = "subject";
            SetOptions(SortFilter, SortOptions, _sort);
        }
        finally
        {
            _syncingFilterUi = false;
        }
    }

    private static void SetOptions(ComboBox box, List<FilterOption> options, string selectedValue)
    {
        box.Items.Clear();
        foreach (var option in options) box.Items.Add(option);
        var index = options.FindIndex(o => o.Value == selectedValue);
        box.SelectedIndex = index >= 0 ? index : 0;
    }

    private void UpdateSearchHint()
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) && !SearchBox.IsKeyboardFocused
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SearchTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchHint();
        _query = (SearchBox.Text ?? "").Trim();
        if (_syncingFilterUi) return;
        if (_meta is null) return; // initial load is still running; it will read _query
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await RunSafe(ApplyFiltersAsync);
    }

    private void SubjectFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterUi) return;
        if (SubjectFilter.SelectedItem is not FilterOption option) return;
        _subject = option.Value;
        _ = RunSafe(ApplyFiltersAsync);
    }

    private void MasteryFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterUi) return;
        if (MasteryFilter.SelectedItem is not FilterOption option) return;
        _mastery = option.Value;
        _ = RunSafe(ApplyFiltersAsync);
    }

    private void TagFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterUi) return;
        if (TagFilter.SelectedItem is not FilterOption option) return;
        _tag = option.Value;
        _ = RunSafe(ApplyFiltersAsync);
    }

    private void SortFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterUi) return;
        if (SortFilter.SelectedItem is not FilterOption option) return;
        _sort = option.Value;
        _ = RunSafe(ApplyFiltersAsync);
    }

    private async Task ClearFiltersAsync()
    {
        _searchTimer.Stop();
        _syncingFilterUi = true;
        try
        {
            SearchBox.Text = "";
            _query = "";
            _subject = "all";
            _mastery = "all";
            _tag = "all";
            _appliedSignature = "\u0000";
            SyncFilterOptions();
        }
        finally
        {
            _syncingFilterUi = false;
        }
        UpdateSearchHint();
        _revealed.Clear();
        if (_meta is null)
        {
            await StartInitialLoadAsync();
            return;
        }
        await FetchFirstPageAsync(reloadFilters: false, resetReveal: true);
    }

    // ------------------------------------------------------------------
    // Event handlers
    // ------------------------------------------------------------------

    private async void NewEntryClick(object sender, RoutedEventArgs e) => await RunSafe(NewEntryAsync);

    private async void TagsClick(object sender, RoutedEventArgs e) => await RunSafe(OpenTagsAsync);

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RunSafe(RefreshAsync);

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private async void RetryClick(object sender, RoutedEventArgs e) => await RunSafe(StartInitialLoadAsync);

    private async void LoadMoreClick(object sender, RoutedEventArgs e) => await RunSafe(LoadMoreAsync);

    private async void ClearFiltersClick(object sender, RoutedEventArgs e) => await RunSafe(ClearFiltersAsync);

    private void NoticeDismissClick(object sender, RoutedEventArgs e) => SetNotice("", false);

    private void ReviewToggleChanged(object sender, RoutedEventArgs e)
    {
        var on = ReviewToggle.IsChecked == true;
        if (on == _reviewMode) return;
        _reviewMode = on;
        _revealed.Clear();
        RenderCards();
    }

    private async Task NewEntryAsync()
    {
        if (_closed) return;
        if (_meta is null) await StartInitialLoadAsync();
        if (_closed) return;

        var editor = new EntryEditorWindow(_api, initialBlocks: null, entry: null, source: null, question: null, tags: _tags)
        {
            Owner = this,
        };
        if (editor.ShowDialog() == true && editor.SavedEntry is not null)
        {
            var ok = await RefreshAfterMutationAsync();
            if (ok) SetNotice("已保存到整理本。", false);
        }
    }

    private async Task EditEntryAsync(CardView card)
    {
        if (_closed) return;
        var editor = new EntryEditorWindow(_api, initialBlocks: null, entry: card.Entry, source: null, question: null, tags: _tags)
        {
            Owner = this,
        };
        if (editor.ShowDialog() == true && editor.SavedEntry is not null)
        {
            var ok = await RefreshAfterMutationAsync();
            if (ok) SetNotice("已保存修改。", false);
        }
    }

    private async Task OpenTagsAsync()
    {
        if (_closed) return;
        var dialog = new NotebookTagsWindow(_api, _tags) { Owner = this };
        dialog.ShowDialog();
        if (!_closed && dialog.Changed)
        {
            var ok = await RefreshAfterMutationAsync();
            if (ok) SetNotice("标签已更新，筛选与列表已刷新。", false);
        }
    }

    // ------------------------------------------------------------------
    // List state / counts / notices
    // ------------------------------------------------------------------

    private enum ListState { Loading, Ready, Empty, Error }

    private void SetListState(ListState state)
    {
        LoadingPanel.Visibility = state == ListState.Loading ? Visibility.Visible : Visibility.Collapsed;
        ListScroll.Visibility = state == ListState.Ready ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = state == ListState.Empty ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = state == ListState.Error ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        CountText.Text = "读取失败";
        LoadMoreBar.Visibility = Visibility.Collapsed;
        SetListState(ListState.Error);
    }

    private bool HasActiveFilters()
        => !string.IsNullOrEmpty(_query) || _subject != "all" || _mastery != "all" || _tag != "all";

    private void UpdateEmptyState()
    {
        if (HasActiveFilters())
        {
            EmptyTitle.Text = "没有符合条件的整理内容";
            EmptyBody.Text = "可以调整搜索或筛选条件，或清空筛选查看全部；也可以直接新建条目。";
            EmptyClearButton.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyTitle.Text = "还没有整理内容";
            EmptyBody.Text = "还没有整理内容，可在 AI 回答中摘录，或点击新建条目。";
            EmptyClearButton.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateListMeta()
    {
        var totalPages = Math.Max(1, (int)Math.Ceiling(_total / (double)PageSize));
        CountText.Text = _entries.Count == 0
            ? $"共 {_total} 条"
            : $"共 {_total} 条 · 第 {_page} / {totalPages} 页 · 已显示 {_entries.Count} 条";
        LoadMoreBar.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreButton.IsEnabled = !_loadingMore;
        LoadMoreButton.Content = _loadingMore ? "加载中…" : "加载更多";
        LoadMoreHint.Text = _hasMore ? $"还有 {Math.Max(0, _total - _entries.Count)} 条未显示" : "";
        LoadMoreHint.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetNotice(string? message, bool error, bool autoHide = true)
    {
        _noticeSeq++;
        _noticeTimer?.Stop();
        _noticeTimer = null;
        if (string.IsNullOrWhiteSpace(message))
        {
            NoticeText.Text = "";
            NoticeBar.Visibility = Visibility.Collapsed;
            return;
        }
        NoticeText.Text = message;
        NoticeBar.Background = error ? NoticeErrBg : NoticeOkBg;
        NoticeBar.BorderBrush = error ? NoticeErrLine : NoticeOkLine;
        NoticeText.Foreground = error ? NoticeErrInk : NoticeOkInk;
        NoticeBar.Visibility = Visibility.Visible;
        if (autoHide && !error)
        {
            var seq = _noticeSeq;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (seq == _noticeSeq) NoticeBar.Visibility = Visibility.Collapsed;
            };
            _noticeTimer = timer;
            timer.Start();
        }
    }

    // ------------------------------------------------------------------
    // Card rendering
    // ------------------------------------------------------------------

    private void RenderCards()
    {
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        CardsPanel.Children.Clear();
        PruneImageCache();
        foreach (var entry in _entries)
        {
            var card = BuildCard(entry);
            CardsPanel.Children.Add(card.Root);
            ApplyMaskState(card);
        }
    }

    private void AppendCards(IEnumerable<StudioEntry> entries)
    {
        if (_renderCts is null || _renderCts.IsCancellationRequested) _renderCts = new CancellationTokenSource();
        foreach (var entry in entries)
        {
            var card = BuildCard(entry);
            CardsPanel.Children.Add(card.Root);
            ApplyMaskState(card);
        }
    }

    private void PruneImageCache()
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            foreach (var block in entry.Blocks)
            {
                if (block?.Type == "image" && !string.IsNullOrEmpty(block.AssetId)) keep.Add(block.AssetId);
            }
        }
        foreach (var key in _imageCache.Keys.ToList())
        {
            if (!keep.Contains(key)) _imageCache.Remove(key);
        }
    }

    private CardView BuildCard(StudioEntry entry)
    {
        var card = new CardView { Entry = entry };
        var root = new Border
        {
            Background = Brushes.White,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 12),
        };
        AutomationProperties.SetAutomationId(root, "NotebookCard");
        AutomationProperties.SetName(root, "整理条目");
        card.Root = root;

        var outer = new StackPanel();
        root.Child = outer;

        // ---- header: subject / topic / tags + actions ----
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chips = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        chips.Children.Add(Chip(string.IsNullOrWhiteSpace(entry.Subject) ? "未分类" : entry.Subject, SurfaceBrush, InkBrush, bold: true));
        chips.Children.Add(Chip("知识点：" + (string.IsNullOrWhiteSpace(entry.Topic) ? "未分类" : entry.Topic), Brushes.White, MutedBrush, border: LineBrush));
        if (entry.Tags is { Count: > 0 })
        {
            foreach (var tag in entry.Tags)
            {
                if (tag is null || string.IsNullOrWhiteSpace(tag.Name)) continue;
                chips.Children.Add(Chip("#" + tag.Name, NoticeOkBg, TealBrush));
            }
        }
        else
        {
            chips.Children.Add(Chip("未分类", Brushes.White, MutedBrush, border: LineBrush));
        }
        header.Children.Add(chips);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) };
        actions.Children.Add(SmallButton("编辑", "NotebookEdit", () => EditEntryAsync(card)));
        actions.Children.Add(SmallButton("复制", "NotebookCopy", () => { CopyEntry(card); return Task.CompletedTask; }));
        Button? deleteButton = null;
        deleteButton = SmallButton("删除", "NotebookDelete", () => DeleteEntryAsync(card, deleteButton!), danger: true);
        actions.Children.Add(deleteButton);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        outer.Children.Add(header);

        // ---- review mask + content body ----
        var bodyHost = new StackPanel();
        var mask = new Border
        {
            Background = NoteBrush,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 18, 16, 18),
            Visibility = Visibility.Collapsed,
        };
        var maskStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var reveal = new Button
        {
            Content = "先在心里回忆，再点击显示内容",
            FontSize = 13,
            Padding = new Thickness(20, 9, 20, 9),
            HorizontalAlignment = HorizontalAlignment.Center,
            MinHeight = 36,
        };
        AutomationProperties.SetAutomationId(reveal, "NotebookReveal");
        AutomationProperties.SetName(reveal, "先在心里回忆，再点击显示内容");
        ToolTipService.SetToolTip(reveal, "只显示这一张卡片的内容，其他卡片仍保持遮住");
        reveal.Click += (_, _) => RevealCard(card);
        maskStack.Children.Add(reveal);
        maskStack.Children.Add(new TextBlock
        {
            Text = "点击后仅显示本卡片内容，备注与图片也会一起显示。",
            FontSize = 11.5,
            Foreground = MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 9, 0, 0),
        });
        mask.Child = maskStack;
        card.Mask = mask;

        var content = new StackPanel();
        card.Content = content;
        var first = true;
        var blocks = entry.Blocks ?? new List<StudioBlock>();
        foreach (var block in blocks)
        {
            if (block is null) continue;
            if (block.Type == "image")
            {
                content.Children.Add(BuildImageBlock(card, block));
                first = false;
                continue;
            }
            var markdown = StudioExcerpt.ToMarkdown(block);
            if (string.IsNullOrWhiteSpace(markdown)) continue;
            var view = new MarkdownView
            {
                Compact = true,
                Text = markdown,
                FontSize = 14,
                Foreground = InkBrush,
                Margin = new Thickness(0, first ? 0 : 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            content.Children.Add(view);
            first = false;
        }
        if (!string.IsNullOrWhiteSpace(entry.Note))
        {
            var noteBorder = new Border
            {
                Background = NoteBrush,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 8, 11, 9),
                Margin = new Thickness(0, first ? 0 : 10, 0, 0),
            };
            var noteStack = new StackPanel();
            noteStack.Children.Add(new TextBlock
            {
                Text = "备注",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = MutedBrush,
                Margin = new Thickness(0, 0, 0, 3),
            });
            noteStack.Children.Add(new TextBlock
            {
                Text = entry.Note,
                FontSize = 13.5,
                Foreground = InkBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 21,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            });
            noteBorder.Child = noteStack;
            content.Children.Add(noteBorder);
            first = false;
        }
        if (first)
        {
            content.Children.Add(new TextBlock { Text = "（此条目暂无可显示内容）", FontSize = 13, Foreground = MutedBrush });
        }
        bodyHost.Children.Add(mask);
        bodyHost.Children.Add(content);
        outer.Children.Add(bodyHost);

        // ---- mastery + updated time ----
        outer.Children.Add(new Border { Height = 1, Background = LineBrush, Margin = new Thickness(0, 12, 0, 10) });
        var metaRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        metaRow.Children.Add(new TextBlock
        {
            Text = "掌握度",
            FontSize = 12,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        var masteryBox = new ComboBox
        {
            MinWidth = 94,
            MinHeight = 30,
            FontSize = 12.5,
            Padding = new Thickness(6, 3, 6, 3),
            VerticalContentAlignment = VerticalAlignment.Center,
            ItemsSource = NotebookShared.MasteryChoices,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "切换后立即保存掌握状态",
        };
        AutomationProperties.SetAutomationId(masteryBox, "NotebookMastery");
        AutomationProperties.SetName(masteryBox, "掌握状态");
        var masteryIndex = 3;
        for (var i = 0; i < NotebookShared.MasteryChoices.Count; i++)
        {
            if (NotebookShared.MasteryChoices[i].Value == entry.Mastery) { masteryIndex = i; break; }
        }
        masteryBox.SelectedIndex = masteryIndex;
        masteryBox.SelectionChanged += (_, _) => { _ = RunSafe(() => MasteryChangedAsync(card, masteryBox), "更新掌握状态失败，请稍后重试。"); };
        metaRow.Children.Add(masteryBox);

        var updatedText = new TextBlock
        {
            Text = "更新于 " + NotebookShared.FormatTime(entry.UpdatedAt),
            FontSize = 12,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        card.UpdatedText = updatedText;
        metaRow.Children.Add(updatedText);
        outer.Children.Add(metaRow);

        // ---- source ----
        AddSourceSection(outer, card);

        return card;
    }

    private FrameworkElement BuildImageBlock(CardView card, StudioBlock block)
    {
        var name = string.IsNullOrWhiteSpace(block.Name) ? "图片" : block.Name.Trim();
        var alt = (block.Alt ?? "").Trim();
        var wrapper = new Border
        {
            Background = NoteBrush,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 8, 0, 0),
        };
        var stack = new StackPanel();
        var image = new Image
        {
            MaxHeight = 340,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var status = new TextBlock
        {
            Text = "正在加载图片…",
            Foreground = MutedBrush,
            FontSize = 12.5,
            Margin = new Thickness(6, 6, 6, 6),
            TextWrapping = TextWrapping.Wrap,
        };
        stack.Children.Add(image);
        stack.Children.Add(status);
        var caption = "图片：" + (alt.Length > 0 ? alt + " · " + name : name);
        stack.Children.Add(new TextBlock
        {
            Text = caption,
            Foreground = MutedBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 4, 4, 2),
        });
        wrapper.Child = stack;

        if (!string.IsNullOrEmpty(block.AssetId))
        {
            card.ImageSlots.Add(new ImageSlot { AssetId = block.AssetId!, Name = name, View = image, Status = status });
        }
        else
        {
            status.Text = "图片加载失败：缺少图片资产信息。";
        }
        return wrapper;
    }

    private void AddSourceSection(StackPanel outer, CardView card)
    {
        var entry = card.Entry;
        var source = entry.Source;
        var state = entry.SourceState ?? "none";

        if (state == "valid" && source is not null)
        {
            var bar = new Border
            {
                Background = NotebookShared.Brush("#F1F8F7"),
                BorderBrush = NotebookShared.Brush("#CFE7E3"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 10, 0, 0),
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = "来源 · 原回答可定位", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = TealBrush });
            text.Children.Add(new TextBlock
            {
                Text = "问题：" + NotebookShared.QuestionSummary(source.Question, 70),
                FontSize = 12.5,
                Foreground = InkBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Margin = new Thickness(0, 3, 10, 0),
            });
            var when = NotebookShared.FormatTime(source.At);
            if (when.Length > 0)
            {
                text.Children.Add(new TextBlock { Text = "摘录于 " + when, FontSize = 11.5, Foreground = MutedBrush, Margin = new Thickness(0, 3, 0, 0) });
            }
            grid.Children.Add(text);

            Button? returnButton = null;
            returnButton = SmallButton("返回原回答", "NotebookReturnSource", () => ReturnToSourceAsync(card, returnButton!));
            returnButton.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(returnButton, 1);
            grid.Children.Add(returnButton);
            bar.Child = grid;
            outer.Children.Add(bar);
            return;
        }

        if (state == "invalid" || (source is not null && state != "valid"))
        {
            var bar = new Border
            {
                Background = NotebookShared.Brush("#FDF3EF"),
                BorderBrush = NotebookShared.Brush("#F2D2C7"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 9, 12, 10),
                Margin = new Thickness(0, 10, 0, 0),
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = "原回答已失效", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = DangerBrush });
            if (source is not null)
            {
                var summary = NotebookShared.QuestionSummary(source.Question, 60);
                if (summary.Length > 0)
                {
                    text.Children.Add(new TextBlock
                    {
                        Text = "来源问题：" + summary,
                        FontSize = 12,
                        Foreground = NotebookShared.Brush("#7A4A3A"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 3, 10, 0),
                    });
                }
                var when = NotebookShared.FormatTime(source.At);
                if (when.Length > 0)
                {
                    text.Children.Add(new TextBlock { Text = "摘录于 " + when, FontSize = 11.5, Foreground = NotebookShared.Brush("#8B6257"), Margin = new Thickness(0, 2, 0, 0) });
                }
            }
            text.Children.Add(new TextBlock
            {
                Text = "原回答已删除、清空或当前不存在；条目、备注、分类与掌握状态继续保留，可清除失效来源。",
                FontSize = 12.5,
                Foreground = NotebookShared.Brush("#7A3A2A"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Margin = new Thickness(0, 5, 10, 0),
            });
            grid.Children.Add(text);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (source is not null)
            {
                Button? retryButton = null;
                retryButton = SmallButton("重试定位", "NotebookRetrySource", () => RetrySourceAsync(card, retryButton!));
                buttons.Children.Add(retryButton);
            }
            Button? clearButton = null;
            clearButton = SmallButton("清除失效来源", "NotebookClearSource", () => ClearSourceAsync(card, clearButton!), danger: true);
            buttons.Children.Add(clearButton);
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);
            bar.Child = grid;
            outer.Children.Add(bar);
            return;
        }

        if (state == "cleared")
        {
            outer.Children.Add(new TextBlock
            {
                Text = "来源已清除 · 条目内容、备注、标签与掌握状态继续保留",
                FontSize = 11.5,
                Foreground = MutedBrush,
                Margin = new Thickness(0, 10, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    private static Border Chip(string text, Brush background, Brush foreground, bool bold = false, Brush? border = null)
    {
        return new Border
        {
            Background = background,
            BorderBrush = border ?? Brushes.Transparent,
            BorderThickness = new Thickness(border is null ? 0 : 1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 0, 6, 4),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = foreground,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300,
            },
        };
    }

    private Button SmallButton(string text, string autoId, Func<Task> click, bool danger = false, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12.5,
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            Margin = margin ?? new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(button, autoId);
        AutomationProperties.SetName(button, text);
        if (danger)
        {
            button.Foreground = DangerBrush;
            button.BorderBrush = DangerLineBrush;
        }
        button.Click += async (_, _) => await RunSafe(click);
        return button;
    }

    // ------------------------------------------------------------------
    // Review mode
    // ------------------------------------------------------------------

    private void RevealCard(CardView card)
    {
        if (!_reviewMode) return;
        if (_revealed.Add(card.Entry.Id)) ApplyMaskState(card);
    }

    private void ApplyMaskState(CardView card)
    {
        var masked = _reviewMode && !_revealed.Contains(card.Entry.Id);
        card.Mask.Visibility = masked ? Visibility.Visible : Visibility.Collapsed;
        card.Content.Visibility = masked ? Visibility.Collapsed : Visibility.Visible;
        if (!masked) EnsureImages(card);
    }

    private void EnsureImages(CardView card)
    {
        if (card.ImagesRequested) return;
        card.ImagesRequested = true;
        if (card.ImageSlots.Count == 0) return;
        var token = _renderCts?.Token ?? CancellationToken.None;
        _ = LoadCardImagesAsync(card, token);
    }

    private async Task LoadCardImagesAsync(CardView card, CancellationToken token)
    {
        foreach (var slot in card.ImageSlots)
        {
            if (token.IsCancellationRequested || _closed) return;
            if (_imageCache.TryGetValue(slot.AssetId, out var cached))
            {
                slot.View.Source = cached;
                slot.View.Visibility = Visibility.Visible;
                slot.Status.Visibility = Visibility.Collapsed;
                continue;
            }
            slot.Status.Text = "正在加载图片…";
            slot.Status.Visibility = Visibility.Visible;
            slot.View.Visibility = Visibility.Collapsed;
            try
            {
                var bytes = await _api.DownloadAssetAsync(slot.AssetId, token);
                if (token.IsCancellationRequested || _closed) return;
                if (bytes is null || bytes.Length == 0) throw new InvalidDataException("图片资产为空。");
                var bitmap = NotebookShared.DecodeImage(bytes);
                _imageCache[slot.AssetId] = bitmap;
                slot.View.Source = bitmap;
                slot.View.Visibility = Visibility.Visible;
                slot.Status.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || _closed) return;
                slot.View.Visibility = Visibility.Collapsed;
                slot.Status.Text = "图片加载失败：" + slot.Name + "（" + NotebookShared.ErrorText(ex, "请稍后重试。") + "）";
                slot.Status.Visibility = Visibility.Visible;
                AutomationProperties.SetName(slot.Status, "图片加载失败：" + slot.Name);
            }
        }
    }

    // ------------------------------------------------------------------
    // Card actions
    // ------------------------------------------------------------------

    private void CopyEntry(CardView card)
    {
        var entry = card.Entry;
        var text = StudioExcerpt.PlainText(entry.Blocks);
        if (!string.IsNullOrWhiteSpace(entry.Note)) text += "\n\n备注：" + entry.Note;
        try
        {
            Clipboard.SetText(text);
            SetNotice("已复制到剪贴板。", false);
        }
        catch (Exception)
        {
            SetNotice("复制失败：无法写入剪贴板，请检查剪贴板是否被其他程序占用后重试。", true, autoHide: false);
            try
            {
                MessageBox.Show(this, "无法复制到剪贴板，请稍后重试或检查剪贴板是否被其他程序占用。", "复制失败",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { }
        }
    }

    private async Task MasteryChangedAsync(CardView card, ComboBox combo)
    {
        if (_suppressMastery || _closed) return;
        if (combo.SelectedItem is not MasteryChoice choice) return;
        var entry = card.Entry;
        var oldValue = entry.Mastery;
        if (choice.Value == oldValue) return;
        if (!_masteryBusy.Add(entry.Id)) return;

        combo.IsEnabled = false;
        try
        {
            var envelope = await _api.SetMasteryAsync(entry.Id, choice.Value);
            if (_closed) return;
            var updated = envelope?.Entry;
            if (updated is null || string.IsNullOrEmpty(updated.Id))
            {
                RollbackMastery(combo, oldValue);
                SetNotice("更新掌握状态失败：服务未返回更新后的条目，请稍后重试。", true, autoHide: false);
                return;
            }
            var target = FindEntry(entry.Id) ?? entry;
            target.Mastery = updated.Mastery;
            target.MasteryLabel = updated.MasteryLabel;
            if (!string.IsNullOrWhiteSpace(updated.UpdatedAt)) target.UpdatedAt = updated.UpdatedAt;
            if (card.UpdatedText is not null) card.UpdatedText.Text = "更新于 " + NotebookShared.FormatTime(target.UpdatedAt);

            var serverIndex = -1;
            for (var i = 0; i < NotebookShared.MasteryChoices.Count; i++)
            {
                if (NotebookShared.MasteryChoices[i].Value == target.Mastery) { serverIndex = i; break; }
            }
            if (serverIndex >= 0 && combo.SelectedIndex != serverIndex)
            {
                _suppressMastery = true;
                try { combo.SelectedIndex = serverIndex; }
                finally { _suppressMastery = false; }
            }
            SetNotice("掌握状态已更新为“" + NotebookShared.MasteryLabel(target.Mastery) + "”。", false);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            RollbackMastery(combo, oldValue);
            SetNotice("更新掌握状态失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 已恢复为原来的状态。", true, autoHide: false);
        }
        finally
        {
            _masteryBusy.Remove(entry.Id);
            if (!_closed) combo.IsEnabled = true;
        }
    }

    private void RollbackMastery(ComboBox combo, string oldValue)
    {
        var oldIndex = -1;
        for (var i = 0; i < NotebookShared.MasteryChoices.Count; i++)
        {
            if (NotebookShared.MasteryChoices[i].Value == oldValue) { oldIndex = i; break; }
        }
        if (oldIndex < 0) return;
        _suppressMastery = true;
        try { combo.SelectedIndex = oldIndex; }
        finally { _suppressMastery = false; }
    }

    private async Task DeleteEntryAsync(CardView card, Button button)
    {
        var entry = card.Entry;
        var confirm = MessageBox.Show(this,
            "删除后不可恢复，确定删除这条整理内容吗？\n\n条目中的图片如在其他条目中未被引用，也会一并清理。",
            "删除整理条目", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        button.IsEnabled = false;
        try
        {
            await _api.DeleteEntryAsync(entry.Id);
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                button.IsEnabled = true;
                SetNotice("删除失败：" + NotebookShared.ErrorText(ex, "请稍后重试。"), true, autoHide: false);
            }
            return;
        }
        if (_closed) return;

        _revealed.Remove(entry.Id);
        var ok = await RefreshAfterMutationAsync();
        if (ok) SetNotice("已删除该条整理内容，列表、标签与统计已刷新。", false);
    }

    private async Task<bool> SafeNavigateAsync(StudioSource source)
    {
        try
        {
            var task = _navigateToSource(source.SessionId, source.TurnId, source.MessageId);
            return task is not null && await task;
        }
        catch
        {
            return false;
        }
    }

    private StudioEntry? FindEntry(string id) => _entries.FirstOrDefault(e => e.Id == id);

    private void ReplaceEntry(string id, StudioEntry updated)
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Id == id)
            {
                _entries[i] = updated;
                return;
            }
        }
    }

    private async Task ReturnToSourceAsync(CardView card, Button button)
    {
        var source = card.Entry.Source;
        if (source is null) return;
        button.IsEnabled = false;
        var located = await SafeNavigateAsync(source);
        if (_closed) return;
        if (located)
        {
            button.IsEnabled = true;
            SetNotice("已定位到原回答。", false);
            return;
        }

        // Navigation failed: ask the backend for the current state and mark the card invalid.
        StudioEntry? refreshed = null;
        try
        {
            var envelope = await _api.CheckSourceAsync(card.Entry.Id);
            if (envelope?.Entry is not null && !string.IsNullOrEmpty(envelope.Entry.Id)) refreshed = envelope.Entry;
        }
        catch
        {
            // Keep the local entry; it is still marked invalid below so the user can clear it.
        }
        if (_closed) return;

        if (refreshed is not null) ReplaceEntry(card.Entry.Id, refreshed);
        var target = FindEntry(card.Entry.Id) ?? card.Entry;
        target.SourceState = "invalid";
        RenderCards();
        UpdateListMeta();
        SetNotice("原回答已删除、清空或当前不存在；条目、备注、分类与掌握状态继续保留，可清除失效来源。", true, autoHide: false);
    }

    private async Task RetrySourceAsync(CardView card, Button button)
    {
        var source = card.Entry.Source;
        if (source is null) return;
        button.IsEnabled = false;
        var located = await SafeNavigateAsync(source);
        if (_closed) return;
        if (located)
        {
            button.IsEnabled = true;
            SetNotice("已定位到原回答。", false);
            return;
        }

        // Still unavailable: keep it invalid, but pull the current source snapshot if the backend has one.
        try
        {
            var envelope = await _api.CheckSourceAsync(card.Entry.Id);
            if (!_closed && envelope?.Entry is not null && !string.IsNullOrEmpty(envelope.Entry.Id))
            {
                var refreshed = envelope.Entry;
                refreshed.SourceState = "invalid";
                ReplaceEntry(card.Entry.Id, refreshed);
                RenderCards();
                UpdateListMeta();
            }
        }
        catch
        {
            // Keep the existing local invalid card.
        }
        if (_closed) return;
        button.IsEnabled = true;
        SetNotice("原回答仍不可用：原回答已删除、清空或当前不存在；条目、备注、分类与掌握状态继续保留，可清除失效来源。", true, autoHide: false);
    }

    private async Task ClearSourceAsync(CardView card, Button button)
    {
        var entry = card.Entry;
        var confirm = MessageBox.Show(this,
            "清除后，该条目将不再关联原回答；条目内容、备注、标签与掌握状态都会继续保留。\n\n确定清除失效来源吗？",
            "清除失效来源", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        button.IsEnabled = false;
        try
        {
            var envelope = await _api.ClearSourceAsync(entry.Id);
            if (_closed) return;
            if (envelope?.Entry is not null && !string.IsNullOrEmpty(envelope.Entry.Id))
            {
                ReplaceEntry(entry.Id, envelope.Entry);
            }
            else
            {
                var target = FindEntry(entry.Id) ?? entry;
                target.Source = null;
                target.SourceState = "cleared";
            }
            RenderCards();
            UpdateListMeta();
            SetNotice("已清除失效来源；条目内容、备注、标签与掌握状态均已保留。", false);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            button.IsEnabled = true;
            SetNotice("清除失效来源失败：" + NotebookShared.ErrorText(ex, "请稍后重试。"), true, autoHide: false);
        }
    }

    // ------------------------------------------------------------------
    // Nested view models
    // ------------------------------------------------------------------

    private sealed class FilterOption
    {
        public string Label { get; }
        public string Value { get; }
        public FilterOption(string label, string value)
        {
            Label = label;
            Value = value;
        }
        public override string ToString() => Label;
    }

    private sealed class ImageSlot
    {
        public string AssetId = "";
        public string Name = "";
        public Image View = null!;
        public TextBlock Status = null!;
    }

    private sealed class CardView
    {
        public StudioEntry Entry = null!;
        public Border Root = null!;
        public Border Mask = null!;
        public StackPanel Content = null!;
        public TextBlock? UpdatedText;
        public bool ImagesRequested;
        public readonly List<ImageSlot> ImageSlots = new();
    }
}

/// <summary>One choice for the mastery dropdowns.</summary>
internal sealed class MasteryChoice
{
    public string Value { get; }
    public string Label { get; }
    public MasteryChoice(string value, string label)
    {
        Value = value;
        Label = label;
    }
    public override string ToString() => Label;
}

/// <summary>Small helpers shared by the notebook windows (validation, labels, safe error text, image decoding).</summary>
internal static class NotebookShared
{
    public const int MaxBlocks = 40;
    public const int MaxTextLength = 20000;
    public const int MaxNoteLength = 2000;
    public const int MaxMetaLength = 40;
    public const int MaxTagNameLength = 20;
    public const int MaxImageNameLength = 120;
    public const int MaxImageBytes = 6 * 1024 * 1024;

    public static readonly IReadOnlyList<MasteryChoice> MasteryChoices = new List<MasteryChoice>
    {
        new("unfamiliar", "不熟"),
        new("fuzzy", "模糊"),
        new("understood", "懂了"),
        new("unmarked", "未标记"),
    };

    public static string MasteryLabel(string? value)
    {
        foreach (var choice in MasteryChoices)
        {
            if (choice.Value == value) return choice.Label;
        }
        return "未标记";
    }

    public static SolidColorBrush Brush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Safe Chinese message for the UI: server-provided messages pass through; transport errors get a fixed hint.</summary>
    public static string ErrorText(Exception ex, string fallback)
    {
        switch (ex)
        {
            case AuthRequired auth:
                return string.IsNullOrWhiteSpace(auth.Message) ? "登录已失效，请重新登录后再试。" : auth.Message;
            case ServiceError service:
                return string.IsNullOrWhiteSpace(service.Message) ? fallback : service.Message;
            case StudioRuleException rule:
                return string.IsNullOrWhiteSpace(rule.Message) ? fallback : rule.Message;
            case OperationCanceledException:
                return "请求超时，请稍后重试。";
            case HttpRequestException:
                return "无法连接本地服务，请稍后重试。";
            case IOException:
                return "读取本地文件失败，请稍后重试。";
            default:
                return fallback;
        }
    }

    public static string FormatTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return text.Length > 32 ? text[..32] : text;
    }

    public static string QuestionSummary(string? question, int max = 60)
        => string.IsNullOrWhiteSpace(question) ? "" : StudioExcerpt.SingleLine(question, max);

    /// <summary>Returns null when valid, otherwise a Chinese message. Input is trimmed before validation.</summary>
    public static string? ValidateTagName(string? raw)
    {
        var name = (raw ?? "").Trim();
        if (name.Length == 0) return "标签名不能为空。";
        if (name.Length > MaxTagNameLength) return "标签名不能超过 20 个字符。";
        return null;
    }

    /// <summary>Validates a file name (never a path) for the image asset rules: non-empty, &lt;= 120 chars, no path components.</summary>
    public static string? ValidateImageName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "图片文件名不能为空。";
        var name = fileName.Trim();
        if (name.Length > MaxImageNameLength) return "图片文件名不能超过 120 个字符。";
        if (name == "." || name == "..") return "图片文件名无效。";
        if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "图片文件名包含非法字符。";
        return null;
    }

    public static string? ImageMime(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => null,
        };
    }

    /// <summary>Decodes image bytes for preview/display, bounding the decoded size for very large photos.</summary>
    public static BitmapSource DecodeImage(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0) throw new InvalidDataException("图片数据为空。");
        int width;
        int height;
        using (var probe = new MemoryStream(bytes))
        {
            var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("图片数据无效。");
            var frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
        }
        if (width <= 0 || height <= 0) throw new InvalidDataException("图片尺寸无效。");

        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (width > 1400) bitmap.DecodePixelWidth = 1400;
        else if (height > 1400) bitmap.DecodePixelHeight = 1400;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
