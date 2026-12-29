using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FinEduApp;

/// <summary>State of one drawer tab: its folder scope, search, history and open preview.</summary>
internal sealed class FileTab
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "产物";
    public string Folder { get; set; } = "";
    public string RootFolder { get; set; } = "";
    public bool Fresh { get; set; }
    public bool ShowingRecent { get; set; }
    public string Search { get; set; } = "";
    public string? SelectedPath { get; set; }
    public string? PreviewPath { get; set; }
    public List<string> BackStack { get; } = new();
    /// <summary>Dedicated hand-off tab reused by delivery previews so they never pile up.</summary>
    public bool DeliveryPreview { get; set; }
}

/// <summary>
/// Right-side collapsible file drawer: tabbed folder exploration, recursive search,
/// recent changes, inline preview (Markdown / Word / text / images / PDF), browser preview
/// and local file management (new folder, import, rename, copy path, recycle-bin delete).
/// </summary>
public partial class FileDrawer : UserControl
{
    private static readonly Brush DangerBrush = Freeze(168, 71, 37);
    private const string RecentBadgeText = "最近变更";

    private string root = "";
    private bool connected;
    private List<FileTab> tabs = [];
    private int activeIndex = -1;
    private bool updatingUi;
    private FileEntry? selectedEntry;
    private FileEntry? previewEntry;
    private FileEntry? contextEntry;
    private FilePreview? currentPreview;
    private bool showingSource;
    private Action<string>? inputConfirm;
    private Brush mutedBrush = Brushes.Gray;
    private readonly DispatcherTimer searchDebounceTimer;
    private CancellationTokenSource? listLoadCancellation;
    private int listLoadVersion;

    // Test seams: production uses the real Windows shell launchers.
    internal static Action<string>? TerminalLauncherOverride;
    internal static Action<string>? RevealLauncherOverride;
    internal static Action<string>? ExternalLauncherOverride;
    internal Func<string, string, bool>? ConfirmDeleteOverride;

    internal bool IsConnected => connected;
    internal string AccountRoot => root;
    internal IReadOnlyList<FileTab> Tabs => tabs;
    internal FileTab? ActiveTab => Active;
    internal FileEntry? SelectedEntry => selectedEntry;
    internal FilePreview? CurrentPreview => currentPreview;
    internal bool IsPreviewOpen => PreviewPane.Visibility == Visibility.Visible;
    internal bool IsInputOpen => InputOverlay.Visibility == Visibility.Visible;
    internal bool ShowingRecent => Active?.ShowingRecent == true;

    /// <summary>Raised when the student clicks the in-drawer "收起文件栏" entry. The host may subscribe;
    /// when nobody subscribes the drawer asks its MainWindow directly so the entry always works.</summary>
    internal event Action? CollapseRequested;

    public FileDrawer()
    {
        InitializeComponent();
        mutedBrush = (Brush)FindResource("Muted");
        FileList.ContextMenu = BuildContextMenu();
        FileList.ContextMenuOpening += OnListContextMenuOpening;
        searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        searchDebounceTimer.Tick += (_, _) =>
        {
            searchDebounceTimer.Stop();
            if (Active is { } tab) StartAsyncListLoad(tab, listLoadVersion);
        };
        PreviewKeyDown += OnDrawerPreviewKeyDown;
        QuickActions.SizeChanged += (_, _) => ApplyQuickActionLayout();
    }

    private void DrawerCollapseClick(object sender, RoutedEventArgs e)
    {
        // Collapse the drawer only: tabs, previews and files stay exactly as they are.
        if (CollapseRequested != null)
        {
            CollapseRequested.Invoke();
            return;
        }
        if (Window.GetWindow(this) is MainWindow main) main.CloseFileDrawer();
    }

    /// <summary>Keeps the three quick actions equal-width when there is room and wraps them when narrow.</summary>
    private void ApplyQuickActionLayout()
    {
        var width = QuickActions.ActualWidth;
        if (width <= 0) return;
        var columns = width >= 273 ? 3 : width >= 182 ? 2 : 1;
        var buttonWidth = Math.Floor((width - 3 * (columns - 1)) / columns);
        if (buttonWidth < 60) return;
        var buttons = new[] { RevealButton, ChangesButton, TerminalButton };
        for (var i = 0; i < buttons.Length; i++)
        {
            var row = i / columns;
            var col = i % columns;
            buttons[i].Width = buttonWidth;
            buttons[i].Margin = new Thickness(
                col == 0 ? 0 : 3,
                row == 0 ? 0 : 3,
                0,
                0);
        }
    }

    private FileTab? Active => activeIndex >= 0 && activeIndex < tabs.Count ? tabs[activeIndex] : null;

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // ---------------------------------------------------------------- lifecycle

    /// <summary>Binds the drawer to an account data directory; same root keeps existing tabs.</summary>
    internal void Connect(string? accountRoot)
    {
        if (string.IsNullOrWhiteSpace(accountRoot))
        {
            Disconnect();
            return;
        }
        var full = Path.GetFullPath(accountRoot);
        if (connected && string.Equals(root, full, StringComparison.OrdinalIgnoreCase)) return;
        root = full;
        try { Directory.CreateDirectory(root); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        connected = true;
        tabs = [new FileTab { Folder = root, RootFolder = root, Title = "产物" }];
        activeIndex = 0;
        ResetPreviewState();
        NoTabsPanel.Visibility = Visibility.Collapsed;
        HideInput();
        RootHint.Text = root;
        RootHint.ToolTip = root;
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        SetStatus("正在浏览当前账户的本机文件与产物。");
    }

    internal void Disconnect()
    {
        CancelPendingListLoad();
        connected = false;
        root = "";
        tabs = [];
        activeIndex = -1;
        ResetPreviewState();
        NoTabsPanel.Visibility = Visibility.Collapsed;
        HideInput();
        updatingUi = true;
        try { FileList.ItemsSource = null; SearchBox.Text = ""; } finally { updatingUi = false; }
        UpdateSearchVisual();
        TabStrip.Children.Clear();
        QuickChips.Children.Clear();
        BreadcrumbPanel.Children.Clear();
        StatusText.Text = "";
        CountText.Text = "";
        RootHint.Text = "";
    }

    /// <summary>Re-reads the disk for the active tab, keeping an open preview when the file still exists.</summary>
    internal void RefreshView()
    {
        if (!connected || Active is not { } tab) return;
        if (!Directory.Exists(tab.Folder))
        {
            if (Directory.Exists(tab.RootFolder))
            {
                tab.Folder = tab.RootFolder;
                tab.ShowingRecent = false;
                tab.BackStack.Clear();
                tab.PreviewPath = null;
                UpdateTabTitle(tab);
            }
            else
            {
                CancelPendingListLoad();
                ResetPreviewState();
                updatingUi = true;
                FileList.ItemsSource = null;
                updatingUi = false;
                EmptyText.Text = "文件夹不存在或已被移除";
                EmptyPanel.Visibility = Visibility.Visible;
                FileList.Visibility = Visibility.Collapsed;
                CountText.Text = "0 项";
                SetStatus("当前文件夹不存在或已被移除。", true);
                return;
            }
        }
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        if (tab.PreviewPath is { Length: > 0 } path && File.Exists(path))
        {
            var entry = Entries().FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)) ?? BuildEntry(path);
            ShowPreview(entry, silent: true);
        }
        else
        {
            tab.PreviewPath = null;
            ResetPreviewState();
        }
    }

    // ---------------------------------------------------------------- tabs

    private void RenderTabs()
    {
        TabStrip.Children.Clear();
        for (var i = 0; i < tabs.Count; i++)
        {
            var index = i;
            var tab = tabs[i];
            var active = i == activeIndex;
            var border = new Border
            {
                Background = active ? Brushes.White : Brushes.Transparent,
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(0, 0, 2, 0),
            };
            if (active)
                border.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.08, Color = Colors.Black };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var main = new Button
            {
                Content = tab.Title,
                Style = (Style)FindResource("GhostCompact"),
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Padding = new Thickness(8, 4, 5, 4),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = tab.ShowingRecent ? "最近变更" : tab.Folder,
            };
            AutomationProperties.SetAutomationId(main, $"DrawerTab_{index}");
            AutomationProperties.SetName(main, "分页 " + tab.Title);
            main.Click += (_, _) => SelectTab(index);
            grid.Children.Add(main);

            var close = new Button
            {
                Content = "×",
                Style = (Style)FindResource("GhostCompact"),
                FontSize = 11,
                Padding = new Thickness(4, 2, 4, 2),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Opacity = 0.75,
                ToolTip = "关闭此分页（不收起文件栏，不删除文件）",
            };
            AutomationProperties.SetAutomationId(close, $"DrawerTabClose_{index}");
            AutomationProperties.SetName(close, "关闭分页 " + tab.Title);
            AutomationProperties.SetHelpText(close, "只关闭这个分页；右侧文件栏保持展开，磁盘文件不会被删除。");
            Grid.SetColumn(close, 1);
            close.Click += (_, _) => CloseTab(index);
            grid.Children.Add(close);

            border.Child = grid;
            TabStrip.Children.Add(border);
        }
    }

    private void NewTabClick(object sender, RoutedEventArgs e)
    {
        if (!connected) return;
        var tab = new FileTab { Folder = root, RootFolder = root, Fresh = true, Title = "新分页" };
        tabs.Add(tab);
        activeIndex = tabs.Count - 1;
        ActivateTab("已新建分页，浏览当前账户目录。");
    }

    private void SelectTab(int index)
    {
        if (index < 0 || index >= tabs.Count || index == activeIndex) return;
        activeIndex = index;
        ActivateTab("已切换到分页：" + Active?.Title);
    }

    /// <summary>
    /// Shared "show the active tab" path used by SelectTab, CloseTab and ShowWorkspaceFolder. It restores
    /// the tab's own search, folder/list and selection, and reopens its saved inline preview when the file
    /// still exists. With no active tab it shows the explicit zero-tab hint instead.
    /// </summary>
    private void ActivateTab(string? status = null)
    {
        var tab = Active;
        HideInput();
        ResetPreviewState();
        updatingUi = true;
        try { SearchBox.Text = tab?.Search ?? ""; } finally { updatingUi = false; }
        UpdateSearchVisual();
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        if (tab == null)
        {
            ShowNoTabsState();
            return;
        }
        NoTabsPanel.Visibility = Visibility.Collapsed;
        RefreshList();
        if (tab.PreviewPath is { Length: > 0 } path && File.Exists(path))
        {
            var entry = Entries().FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)) ?? BuildEntry(path);
            ShowPreview(entry, silent: true);
        }
        if (status != null) SetStatus(status);
    }

    private void CloseTab(int index)
    {
        if (index < 0 || index >= tabs.Count) return;
        var wasActive = index == activeIndex;
        tabs.RemoveAt(index);
        if (tabs.Count == 0)
        {
            // Closing the last tab only empties the drawer: the drawer stays open, no file is deleted.
            activeIndex = -1;
            RenderTabs();
            ShowNoTabsState();
            return;
        }
        if (wasActive)
        {
            activeIndex = Math.Min(index, tabs.Count - 1);
            ActivateTab("已关闭分页。");
            return;
        }
        if (index < activeIndex) activeIndex--;
        RenderTabs();
        // Closing an inactive tab must not disturb the active tab's list, search, selection or preview.
        SetStatus("已关闭分页。");
    }

    private void ShowNoTabsState()
    {
        CancelPendingListLoad();
        ResetPreviewState();
        updatingUi = true;
        try
        {
            FileList.ItemsSource = null;
            FileList.SelectedItem = null;
            SearchBox.Text = "";
        }
        finally { updatingUi = false; }
        selectedEntry = null;
        previewEntry = null;
        currentPreview = null;
        UpdateSearchVisual();
        EmptyPanel.Visibility = Visibility.Collapsed;
        FileList.Visibility = Visibility.Collapsed;
        NoTabsPanel.Visibility = Visibility.Visible;
        QuickChips.Children.Clear();
        BreadcrumbPanel.Children.Clear();
        CountText.Text = "0 个分页";
        UpdateViewBadge();
        UpdateNavState();
        SetStatus("当前没有打开的分页。点击「新建分页」或「打开文件夹」继续；已有文件均未被删除。");
    }

    private void UpdateTabTitle(FileTab tab)
    {
        if (tab.Folder.Equals(root, StringComparison.OrdinalIgnoreCase))
            tab.Title = tab.Fresh ? "新分页" : "产物";
        else if (tab.Folder.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase))
            tab.Title = tab.Fresh ? "新分页" : FolderLabel(tab.Folder);
        else
            tab.Title = FolderLabel(tab.Folder);
    }

    private static string FolderLabel(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return name.Length == 0 ? path : name;
    }

    // ---------------------------------------------------------------- navigation & breadcrumb

    private void NavigateTo(string folder, bool pushHistory = true)
    {
        if (!connected || Active is not { } tab) return;
        string full;
        try { full = Path.GetFullPath(folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SetStatus("路径无效。", true);
            return;
        }
        if (!Directory.Exists(full))
        {
            SetStatus("文件夹不存在或已被移除。", true);
            RefreshView();
            return;
        }
        if (pushHistory && !string.Equals(tab.Folder, full, StringComparison.OrdinalIgnoreCase))
        {
            tab.BackStack.Add(tab.Folder);
            if (tab.BackStack.Count > 40) tab.BackStack.RemoveAt(0);
        }
        tab.Folder = full;
        tab.ShowingRecent = false;
        tab.Fresh = false;
        tab.Search = "";
        tab.SelectedPath = null;
        tab.PreviewPath = null;
        ResetPreviewState();
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        UpdateTabTitle(tab);
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        if (FileList.Items.Count > 0) FileList.ScrollIntoView(FileList.Items[0]);
        SetStatus("已进入：" + ShortPath(full));
    }

    private void NavBackClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab) return;
        if (tab.ShowingRecent)
        {
            ExitRecent();
            return;
        }
        if (tab.BackStack.Count > 0)
        {
            var previous = tab.BackStack[^1];
            tab.BackStack.RemoveAt(tab.BackStack.Count - 1);
            NavigateTo(previous, pushHistory: false);
            return;
        }
        if (!string.Equals(tab.Folder, tab.RootFolder, StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(tab.RootFolder, pushHistory: false);
            return;
        }
        SetStatus("已在起始位置。");
    }

    private void NavUpClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab) return;
        if (tab.ShowingRecent)
        {
            ExitRecent();
            return;
        }
        var trimmed = tab.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        if (parent == null || !IsInsideOrEqual(parent, tab.RootFolder) || string.Equals(parent, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("已到达起始文件夹。");
            return;
        }
        NavigateTo(parent, pushHistory: true);
    }

    private void RenderBreadcrumb()
    {
        BreadcrumbPanel.Children.Clear();
        if (Active is not { } tab) return;
        if (tab.ShowingRecent)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = RecentBadgeText + " · 近 30 天", FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = tab.RootFolder,
            });
            return;
        }
        var rootLabel = tab.RootFolder.Equals(root, StringComparison.OrdinalIgnoreCase) ? "产物" : FolderLabel(tab.RootFolder);
        if (!IsInsideOrEqual(tab.Folder, tab.RootFolder))
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = Shorten(tab.Folder, 46), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, ToolTip = tab.Folder,
            });
            return;
        }
        AddCrumb(rootLabel, tab.RootFolder, isCurrent: tab.Folder.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase), tip: tab.RootFolder);
        if (tab.Folder.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase)) return;
        var relative = Path.GetRelativePath(tab.RootFolder, tab.Folder);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var cursor = tab.RootFolder;
        for (var i = 0; i < parts.Length; i++)
        {
            cursor = Path.Combine(cursor, parts[i]);
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = " / ", FontSize = 11.5, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center,
            });
            var isCurrent = i == parts.Length - 1;
            AddCrumb(parts[i], cursor, isCurrent, tip: cursor);
        }
        Dispatcher.BeginInvoke(new Action(() => BreadcrumbScroll.ScrollToRightEnd()), DispatcherPriority.Loaded);
    }

    private void AddCrumb(string label, string path, bool isCurrent, string tip)
    {
        if (isCurrent)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = tip, Margin = new Thickness(3, 0, 3, 0),
            });
            return;
        }
        var button = new Button
        {
            Content = label,
            Style = (Style)FindResource("GhostCompact"),
            FontSize = 11.5,
            Padding = new Thickness(5, 2, 5, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("Teal"),
            ToolTip = "前往 " + tip,
        };
        button.Click += (_, _) => NavigateTo(path);
        BreadcrumbPanel.Children.Add(button);
    }

    private void UpdateNavState()
    {
        if (Active is not { } tab)
        {
            NavBack.IsEnabled = NavUp.IsEnabled = false;
            NewFolderButton.IsEnabled = ImportButton.IsEnabled = false;
            return;
        }
        NavBack.IsEnabled = tab.ShowingRecent || tab.BackStack.Count > 0 ||
                            !tab.Folder.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase);
        NavUp.IsEnabled = !tab.ShowingRecent &&
                          !tab.Folder.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase);
        NewFolderButton.IsEnabled = ImportButton.IsEnabled = !tab.ShowingRecent;
    }

    private void UpdateViewBadge()
    {
        var recent = Active?.ShowingRecent == true;
        ViewBadge.Visibility = recent ? Visibility.Visible : Visibility.Collapsed;
        ChangesLabel.Text = recent ? "返回文件" : "最近";
        AutomationProperties.SetName(ChangesButton, recent ? "返回文件列表" : "最近变更");
        SearchPlaceholder.Text = recent ? "搜索最近变更" : "搜索文件名或路径";
        ToolTipService.SetToolTip(SearchBox, recent
            ? "按文件名或相对路径筛选近 30 天变更 · Ctrl+F 快速定位"
            : "递归搜索当前文件夹，最多显示 300 项 · Ctrl+F 快速定位");
        var button = ChangesButton;
        ToolTipService.SetToolTip(button, recent ? "返回当前文件夹列表" : "查看账户目录内近 30 天修改过的文件");
    }

    private void ChangesClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab) return;
        tab.ShowingRecent = !tab.ShowingRecent;
        tab.Search = "";
        tab.PreviewPath = null;
        tab.SelectedPath = null;
        ResetPreviewState();
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        SetStatus(tab.ShowingRecent ? "已切换到最近变更（近 30 天，按修改时间排序）。" : "已返回文件夹视图。");
    }

    private void ExitRecent()
    {
        if (Active is not { } tab || !tab.ShowingRecent) return;
        tab.ShowingRecent = false;
        tab.Search = "";
        tab.PreviewPath = null;
        tab.SelectedPath = null;
        ResetPreviewState();
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        SetStatus("已返回文件夹视图。");
    }

    private void RenderQuickChips()
    {
        QuickChips.Children.Clear();
        if (!connected || Active is not { } tab) return;
        var locations = new List<(string Label, string Path)>();
        void AddIfExists(string label, string path)
        {
            if (Directory.Exists(path)) locations.Add((label, path));
        }
        AddIfExists("产物", Path.Combine(root, "deliveries"));
        AddIfExists("教材", Path.Combine(root, "textbook"));
        AddIfExists("学习档案", Path.Combine(root, "workspaces"));
        locations.Add(("账户目录", root));
        if (!tab.RootFolder.Equals(root, StringComparison.OrdinalIgnoreCase))
            locations.Add((FolderLabel(tab.RootFolder), tab.RootFolder));

        foreach (var (label, path) in locations)
        {
            var target = path;
            var active = !tab.ShowingRecent && IsInsideOrEqual(tab.Folder, target) &&
                         (target.Equals(tab.RootFolder, StringComparison.OrdinalIgnoreCase) || target.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                          tab.RootFolder.Equals(root, StringComparison.OrdinalIgnoreCase));
            var chip = new Button
            {
                Content = label,
                Style = (Style)FindResource(active ? "QuietCompact" : "GhostCompact"),
                FontSize = 11,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 5, 4),
                ToolTip = path,
            };
            AutomationProperties.SetName(chip, "位置 " + label);
            chip.Click += (_, _) => JumpToLocation(target);
            QuickChips.Children.Add(chip);
        }
    }

    private void JumpToLocation(string folder)
    {
        if (Active is not { } tab) return;
        var full = Path.GetFullPath(folder);
        if (!IsInsideOrEqual(full, tab.RootFolder))
            tab.RootFolder = full.Equals(root, StringComparison.OrdinalIgnoreCase) ? root : (IsInsideOrEqual(full, root) ? root : full);
        else if (!tab.RootFolder.Equals(root, StringComparison.OrdinalIgnoreCase) && IsInsideOrEqual(full, root))
            tab.RootFolder = root;
        NavigateTo(full);
    }

    // ---------------------------------------------------------------- list & search

    private int CancelPendingListLoad()
    {
        searchDebounceTimer.Stop();
        listLoadCancellation?.Cancel();
        listLoadCancellation?.Dispose();
        listLoadCancellation = null;
        return ++listLoadVersion;
    }

    private void RefreshList()
    {
        if (!connected || Active is not { } tab) return;
        var version = CancelPendingListLoad();
        var query = tab.Search.Trim();

        if (tab.ShowingRecent || query.Length > 0)
        {
            if (query.Length > 0)
            {
                SetStatus(tab.ShowingRecent ? "输入完成后筛选…" : "输入完成后搜索…");
                searchDebounceTimer.Start();
            }
            else
            {
                StartAsyncListLoad(tab, version);
            }
            return;
        }

        List<FileEntry> entries;
        string? error = null;
        try { entries = FileBrowser.ListFolder(tab.Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            entries = [];
            error = ex.Message;
        }
        ApplyListEntries(tab, query, recent: false, entries, error);
    }

    private async void StartAsyncListLoad(FileTab tab, int version)
    {
        if (!connected || !ReferenceEquals(Active, tab) || version != listLoadVersion) return;
        var folder = tab.Folder;
        var rootFolder = tab.RootFolder;
        var query = tab.Search.Trim();
        var recent = tab.ShowingRecent;
        var cancellation = new CancellationTokenSource();
        listLoadCancellation = cancellation;
        var token = cancellation.Token;
        SetStatus(recent ? "正在读取最近变更…" : $"正在搜索「{query}」…");
        CountText.Text = recent ? "读取中…" : "搜索中…";

        try
        {
            var entries = await Task.Run(() =>
            {
                if (recent)
                {
                    var results = FileBrowser.RecentFiles(rootFolder, 30, 200, cancellationToken: token);
                    return query.Length == 0 ? results : results.Where(e =>
                        e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        e.RelativeFolder.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                return FileBrowser.ListFolder(folder, query, cancellationToken: token);
            }, token);

            if (version != listLoadVersion || !connected || !ReferenceEquals(Active, tab) ||
                !string.Equals(tab.Folder, folder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(tab.RootFolder, rootFolder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(tab.Search.Trim(), query, StringComparison.Ordinal) || tab.ShowingRecent != recent)
                return;
            ApplyListEntries(tab, query, recent, entries, error: null);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (version == listLoadVersion && connected && ReferenceEquals(Active, tab))
                ApplyListEntries(tab, query, recent, [], ex.Message);
        }
        finally
        {
            if (ReferenceEquals(listLoadCancellation, cancellation)) listLoadCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ApplyListEntries(FileTab tab, string query, bool recent, List<FileEntry> entries, string? error)
    {
        updatingUi = true;
        try
        {
            FileList.ItemsSource = entries;
            FileList.SelectedItem = tab.SelectedPath == null
                ? null
                : entries.FirstOrDefault(e => string.Equals(e.FullPath, tab.SelectedPath, StringComparison.OrdinalIgnoreCase));
            selectedEntry = FileList.SelectedItem as FileEntry;
        }
        finally { updatingUi = false; }

        var searching = query.Length > 0;
        EmptyText.Text = error != null ? "无法读取：" + error
            : recent
                ? (searching ? $"最近变更中没有匹配「{query}」的文件" : "近 30 天没有文件变更")
                : searching ? $"没有匹配「{query}」的文件或文件夹" : "这个文件夹是空的";
        EmptyPanel.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FileList.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = recent ? $"{entries.Count} 项变更" : $"{entries.Count} 项";
        if (error != null) SetStatus(error, true);
    }

    private List<FileEntry> Entries() =>
        (FileList.ItemsSource as IEnumerable)?.OfType<FileEntry>().ToList() ?? [];

    private void SearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingUi) return;
        var text = SearchBox.Text;
        SearchPlaceholder.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Active is not { } tab) return;
        tab.Search = text;
        if (IsPreviewOpen)
        {
            tab.PreviewPath = null;
            ResetPreviewState();
        }
        RefreshList();
    }

    private void SearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void UpdateSearchVisual()
    {
        var empty = SearchBox.Text.Length == 0;
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingUi) return;
        selectedEntry = FileList.SelectedItem as FileEntry;
        if (Active is { } tab) tab.SelectedPath = selectedEntry?.FullPath;
        if (selectedEntry != null) SetStatus($"{selectedEntry.KindLabel} · {selectedEntry.Name}");
    }

    private void FileListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var entry = EntryFromSource(e.OriginalSource as DependencyObject);
        if (entry != null) OpenEntry(entry);
    }

    private void FileListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && selectedEntry != null)
        {
            OpenEntry(selectedEntry);
            e.Handled = true;
        }
        else if (e.Key == Key.Back && IsPreviewOpen)
        {
            ClosePreview();
            e.Handled = true;
        }
    }

    private static FileEntry? EntryFromSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ListBoxItem { DataContext: FileEntry entry }) return entry;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    internal void OpenEntry(FileEntry entry)
    {
        if (Active is not { } tab) return;
        if (entry.IsFolder)
        {
            NavigateTo(entry.FullPath);
            return;
        }
        tab.SelectedPath = entry.FullPath;
        selectedEntry = entry;
        ShowPreview(entry);
    }

    // ---------------------------------------------------------------- preview

    private void ShowPreview(FileEntry entry, bool silent = false)
    {
        FilePreview preview;
        try
        {
            preview = FileBrowser.LoadPreview(entry.FullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            SetStatus("无法读取预览：" + ex.Message, true);
            return;
        }
        if (Active is { } tab)
        {
            tab.PreviewPath = entry.FullPath;
            tab.SelectedPath = entry.FullPath;
        }
        previewEntry = entry;
        currentPreview = preview;
        PreviewTitle.Text = entry.Name;
        PreviewTitle.ToolTip = entry.FullPath;
        PreviewMeta.Text = preview.MetaLabel;
        PreviewMeta.ToolTip = entry.FullPath;

        showingSource = false;
        var canToggleSource = preview.Kind is FilePreviewKind.Markdown or FilePreviewKind.Latex;
        PreviewSource.Visibility = canToggleSource ? Visibility.Visible : Visibility.Collapsed;
        PreviewSource.Content = "查看源文";
        PreviewSource.ToolTip = preview.Kind == FilePreviewKind.Latex
            ? "在 LaTeX 渲染预览与 .tex 源文之间切换"
            : "在 Markdown（含 LaTeX 公式）渲染预览与源文之间切换";
        RenderPreviewBody(preview);

        PreviewPane.Visibility = Visibility.Visible;
        ListPane.Visibility = Visibility.Collapsed;
        if (!silent) SetStatus("正在预览：" + entry.Name + (canToggleSource ? "（可切换源文）" : ""));
    }

    private void RenderPreviewBody(FilePreview preview)
    {
        PreviewBody.Children.Clear();
        if (showingSource && preview.SourceText.Length > 0)
        {
            PreviewBody.Children.Add(BuildSourceBox(preview.SourceText));
            return;
        }
        switch (preview.Kind)
        {
            case FilePreviewKind.Markdown:
            case FilePreviewKind.Latex:
                PreviewBody.Children.Add(new MarkdownView
                {
                    Text = preview.Text, FontSize = 13.5, Margin = new Thickness(2, 0, 6, 0),
                });
                break;
            case FilePreviewKind.Office:
                if (!string.IsNullOrEmpty(preview.Error))
                    PreviewBody.Children.Add(MessageCard("Office 文档预览", preview.Error + "\n\n" + preview.Path));
                else
                    PreviewBody.Children.Add(new MarkdownView
                    {
                        Text = preview.Text, FontSize = 13.5, Margin = new Thickness(2, 0, 6, 0),
                    });
                break;
            case FilePreviewKind.Text:
                PreviewBody.Children.Add(BuildSourceBox(preview.Text));
                break;
            case FilePreviewKind.Image:
                PreviewBody.Children.Add(BuildImagePreview(preview));
                break;
            case FilePreviewKind.Pdf:
                PreviewBody.Children.Add(MessageCard("PDF 文档", "内嵌预览暂不支持 PDF，请点击上方「打开」用系统默认程序查看。\n\n" + preview.Path));
                break;
            default:
                PreviewBody.Children.Add(MessageCard(
                    preview.Error ?? "此文件类型暂不支持内嵌预览",
                    preview.Error != null ? preview.Path : "可点击上方「打开」调用系统默认程序查看。\n\n" + preview.Path));
                break;
        }
    }

    private TextBox BuildSourceBox(string text) => new()
    {
        Text = text, IsReadOnly = true, BorderThickness = new Thickness(0),
        Background = Brushes.Transparent, Foreground = (Brush)FindResource("Ink"),
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
        FontSize = 11.5, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(4, 2, 6, 4),
    };

    private void PreviewSourceClick(object sender, RoutedEventArgs e)
    {
        if (currentPreview is not { } preview || preview.Kind is not (FilePreviewKind.Markdown or FilePreviewKind.Latex)) return;
        showingSource = !showingSource;
        PreviewSource.Content = showingSource ? "渲染预览" : "查看源文";
        RenderPreviewBody(preview);
        SetStatus(showingSource ? "已切换到源文视图。" : "已切换到 Markdown / LaTeX 渲染预览。");
    }

    private FrameworkElement BuildImagePreview(FilePreview preview)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(preview.ImageBytes ?? []);
            bitmap.EndInit();
            bitmap.Freeze();
            var image = new Image
            {
                Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 420,
            };
            var scroll = new ScrollViewer
            {
                Content = image, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            return new Border
            {
                Background = Freeze(247, 250, 250), CornerRadius = new CornerRadius(8), Padding = new Thickness(8),
                Child = scroll,
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException)
        {
            return MessageCard("无法解码图片预览", ex.Message);
        }
    }

    private FrameworkElement MessageCard(string title, string detail)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 360, Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = detail, FontSize = 11.5, Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0), LineHeight = 19,
        });
        return new Border
        {
            Background = Freeze(247, 250, 250), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Child = panel,
        };
    }

    private void ResetPreviewState()
    {
        PreviewPane.Visibility = Visibility.Collapsed;
        ListPane.Visibility = Visibility.Visible;
        PreviewBody.Children.Clear();
        previewEntry = null;
        currentPreview = null;
        showingSource = false;
        PreviewSource.Visibility = Visibility.Collapsed;
        PreviewSource.Content = "查看源文";
        PreviewTitle.Text = "";
        PreviewMeta.Text = "";
    }

    private void ClosePreview()
    {
        if (Active is { } tab) tab.PreviewPath = null;
        ResetPreviewState();
        if (selectedEntry != null)
        {
            updatingUi = true;
            FileList.SelectedItem = Entries().FirstOrDefault(e => string.Equals(e.FullPath, selectedEntry.FullPath, StringComparison.OrdinalIgnoreCase));
            updatingUi = false;
        }
        SetStatus("已返回文件列表。");
    }

    private void PreviewBackClick(object sender, RoutedEventArgs e) => ClosePreview();

    private void PreviewOpenClick(object sender, RoutedEventArgs e)
    {
        var path = currentPreview?.Path ?? previewEntry?.FullPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (ExternalLauncherOverride != null) ExternalLauncherOverride(path);
            else DeliveryOpen.External(path);
            SetStatus("已用默认程序打开：" + Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            SetStatus("打开失败：" + ex.Message, true);
        }
    }

    private void PreviewRevealClick(object sender, RoutedEventArgs e)
    {
        if (previewEntry != null) RevealPath(previewEntry.FullPath);
    }

    private void PreviewCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (previewEntry != null) CopyPath(previewEntry.FullPath);
    }

    private void PreviewRenameClick(object sender, RoutedEventArgs e)
    {
        if (previewEntry != null) RenameEntry(previewEntry);
    }

    private void PreviewDeleteClick(object sender, RoutedEventArgs e)
    {
        if (previewEntry != null) DeleteEntry(previewEntry);
    }

    // ---------------------------------------------------------------- quick actions

    private void RevealClick(object sender, RoutedEventArgs e)
    {
        var target = previewEntry?.FullPath ?? selectedEntry?.FullPath ?? Active?.Folder;
        if (string.IsNullOrEmpty(target)) return;
        RevealPath(target);
    }

    private void RevealPath(string path)
    {
        try
        {
            if (RevealLauncherOverride != null)
            {
                RevealLauncherOverride(path);
                SetStatus("已在资源管理器中显示：" + Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                return;
            }
            RevealWithShellAsync(path);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            SetStatus("无法打开资源管理器：" + ex.Message, true);
        }
    }

    private async void RevealWithShellAsync(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            SetStatus("路径无效：" + ex.Message, true);
            return;
        }

        if (FileBrowser.IsLowIntegrityProcess())
        {
            TryCopyToClipboard(full);
            SetStatus("当前程序处于受限沙箱环境（低完整性级别），系统阻止打开资源管理器；已复制完整路径，可在普通资源管理器地址栏粘贴打开", true);
            return;
        }

        const string openingText = "正在打开资源管理器…";
        SetStatus(openingText);
        Process? proc;
        try { proc = Process.Start(FileBrowser.ExplorerRevealStart(full)); }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus("无法打开资源管理器：" + ex.Message, true);
            return;
        }
        if (proc == null) { SetStatus("无法打开资源管理器：系统未返回进程。", true); return; }

        await Task.Delay(1600);
        if (StatusText.Text != openingText) return;
        try
        {
            proc.Refresh();
            if (proc.HasExited)
            {
                var code = unchecked((uint)proc.ExitCode);
                // Explorer commonly returns 0 or 1 when it delegates the window to the running shell.
                if (code is 0 or 1)
                {
                    SetStatus("已在资源管理器中显示：" + Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                }
                else
                {
                    TryCopyToClipboard(full);
                    SetStatus($"资源管理器启动失败（退出码 0x{code:X8}，{FileBrowser.ProcessIntegrityLabel()}）；已复制路径，可手动粘贴打开", true);
                }
            }
            else
            {
                SetStatus("已在资源管理器中显示：" + Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            }
        }
        catch (InvalidOperationException) { }
    }

    private static void TryCopyToClipboard(string text)
    {
        try { Clipboard.SetText(text); } catch (Exception ex) when (ex is ExternalException or InvalidOperationException) { }
    }

    private void TerminalClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab) return;
        try
        {
            if (TerminalLauncherOverride != null) TerminalLauncherOverride(tab.Folder);
            else
            {
                var spec = FileBrowser.TerminalSpec(tab.Folder);
                Process.Start(FileBrowser.ShellLaunch(spec.FileName, spec.Arguments, tab.Folder));
            }
            SetStatus("已在新终端打开：" + ShortPath(tab.Folder));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        {
            SetStatus("无法打开终端：" + ex.Message, true);
        }
    }

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshView();
        SetStatus("已刷新当前列表。");
    }

    // ---------------------------------------------------------------- management

    private void NewFolderClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab || tab.ShowingRecent) return;
        AskInput("新建文件夹", "在「" + ShortPath(tab.Folder) + "」中创建子文件夹。", "新建文件夹", selectStem: false, name =>
        {
            var created = FileBrowser.CreateFolder(tab.Folder, name);
            tab.SelectedPath = created;
            RefreshList();
            updatingUi = true;
            FileList.SelectedItem = Entries().FirstOrDefault(e => string.Equals(e.FullPath, created, StringComparison.OrdinalIgnoreCase));
            updatingUi = false;
            selectedEntry = FileList.SelectedItem as FileEntry;
            if (FileList.SelectedItem != null) FileList.ScrollIntoView(FileList.SelectedItem);
            RenderQuickChips();
            SetStatus("已新建文件夹：" + Path.GetFileName(created));
        });
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        if (Active is not { } tab || tab.ShowingRecent) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入当前文件夹的文件", Multiselect = true,
            Filter = "所有文件|*.*|文档|*.md;*.txt;*.docx;*.pdf;*.json|图片|*.png;*.jpg;*.jpeg;*.gif;*.webp",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var copied = FileBrowser.ImportFiles(tab.Folder, dialog.FileNames);
            RefreshList();
            SetStatus(copied.Count > 0 ? $"已导入 {copied.Count} 个文件到当前文件夹。" : "没有可导入的文件。", copied.Count == 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            SetStatus("导入失败：" + ex.Message, true);
        }
    }

    private void PickFolderClick(object sender, RoutedEventArgs e)
    {
        if (!connected) return;
        var dialog = new OpenFolderDialog { Title = "选择要浏览的文件夹", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        SetTabRoot(dialog.FolderName);
    }

    /// <summary>
    /// Navigates to the folder containing <paramref name="path"/> and opens the inline preview for it.
    /// With <paramref name="dedicatedTab"/> the preview reuses one hand-off tab (delivery previews)
    /// instead of retargeting whatever the user was browsing.
    /// </summary>
    internal bool PreviewFile(string path, string? title = null, bool dedicatedTab = false)
    {
        if (!connected) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (!File.Exists(full)) return false;
        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return false;

        var index = dedicatedTab
            ? tabs.FindIndex(t => t.DeliveryPreview)
            : tabs.FindIndex(t => !t.ShowingRecent && !t.DeliveryPreview &&
                                  string.Equals(t.Folder, folder, StringComparison.OrdinalIgnoreCase));
        if (index < 0 && dedicatedTab)
        {
            tabs.Add(new FileTab { Folder = folder, RootFolder = root, Title = title ?? "交付预览", DeliveryPreview = true });
            index = tabs.Count - 1;
        }
        if (index < 0) index = activeIndex;
        if (index < 0 && !dedicatedTab)
        {
            // Zero tabs (the last tab was closed): a direct preview request opens a fresh tab for the file.
            tabs.Add(new FileTab { Folder = folder, RootFolder = root, Title = title ?? FolderLabel(folder) });
            index = tabs.Count - 1;
        }
        if (index < 0 || index >= tabs.Count) return false;
        activeIndex = index;

        var tab = tabs[activeIndex];
        tab.Folder = folder;
        if (tab.RootFolder.Length == 0 || !IsInsideOrEqual(folder, tab.RootFolder)) tab.RootFolder = folder;
        tab.Title = title ?? FolderLabel(folder);
        tab.Fresh = false;
        tab.ShowingRecent = false;
        tab.Search = "";
        tab.SelectedPath = full;
        tab.PreviewPath = full;
        tab.BackStack.Clear();
        ResetPreviewState();
        NoTabsPanel.Visibility = Visibility.Collapsed;
        HideInput();
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        var entry = Entries().FirstOrDefault(e => string.Equals(e.FullPath, full, StringComparison.OrdinalIgnoreCase)) ?? BuildEntry(full);
        ShowPreview(entry);
        return IsPreviewOpen;
    }

    /// <summary>Opens or focuses a tab scoped to a workspace folder, keeping other tabs intact.</summary>
    internal void ShowWorkspaceFolder(string folder, string? title = null)
    {
        if (!connected) return;
        string full;
        try { full = Path.GetFullPath(folder); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return; }
        try { Directory.CreateDirectory(full); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!Directory.Exists(full)) return;
        // A workspace root tab is identified by its RootFolder, not its current Folder: the student may
        // have navigated into a subfolder, opened a preview or built a back stack there. Re-entering the
        // workspace must focus that same tab and restore its saved state instead of duplicating/resetting it.
        var existingIndex = tabs.FindIndex(t => !t.Fresh && !t.DeliveryPreview &&
                                               string.Equals(t.RootFolder, full, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            activeIndex = existingIndex;
            ActivateTab("已进入工作区：" + full);
            return;
        }
        var tab = new FileTab { Folder = full, RootFolder = full, Title = title ?? FolderLabel(full), Fresh = false };
        tabs.Add(tab);
        activeIndex = tabs.Count - 1;
        ActivateTab("已进入工作区：" + full);
    }

    internal void SetTabRoot(string folder)
    {
        if (!connected) return;
        string full;
        try { full = Path.GetFullPath(folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SetStatus("路径无效。", true);
            return;
        }
        if (!Directory.Exists(full))
        {
            SetStatus("文件夹不存在或已被移除。", true);
            return;
        }
        if (Active is not { } tab)
        {
            // Zero tabs: choosing a folder creates a new tab instead of silently doing nothing.
            tabs.Add(new FileTab { Folder = full, RootFolder = full, Title = FolderLabel(full), Fresh = false });
            activeIndex = tabs.Count - 1;
            ActivateTab("已打开文件夹：" + full);
            return;
        }
        tab.RootFolder = full;
        tab.Folder = full;
        tab.Fresh = false;
        tab.ShowingRecent = false;
        tab.Search = "";
        tab.SelectedPath = null;
        tab.PreviewPath = null;
        tab.BackStack.Clear();
        ResetPreviewState();
        NoTabsPanel.Visibility = Visibility.Collapsed;
        updatingUi = true;
        SearchBox.Text = "";
        updatingUi = false;
        UpdateSearchVisual();
        UpdateTabTitle(tab);
        RenderTabs();
        RenderQuickChips();
        RenderBreadcrumb();
        UpdateViewBadge();
        UpdateNavState();
        RefreshList();
        SetStatus("已打开文件夹：" + full);
    }

    private void RenameEntry(FileEntry entry)
    {
        var selectStem = !entry.IsFolder;
        AskInput("重命名", "输入新的名称" + (entry.IsFolder ? "。" : "（包含扩展名）。"), entry.Name, selectStem, name =>
        {
            var oldPath = entry.FullPath;
            var renamed = FileBrowser.Rename(oldPath, name);
            if (Active is { } tab)
            {
                if (string.Equals(tab.SelectedPath, oldPath, StringComparison.OrdinalIgnoreCase)) tab.SelectedPath = renamed;
                if (string.Equals(tab.PreviewPath, oldPath, StringComparison.OrdinalIgnoreCase)) tab.PreviewPath = renamed;
            }
            if (string.Equals(previewEntry?.FullPath, oldPath, StringComparison.OrdinalIgnoreCase))
                previewEntry = BuildEntry(renamed);
            RefreshList();
            RenderQuickChips();
            if (previewEntry != null && string.Equals(Active?.PreviewPath, renamed, StringComparison.OrdinalIgnoreCase))
                ShowPreview(BuildEntry(renamed), silent: true);
            updatingUi = true;
            FileList.SelectedItem = Entries().FirstOrDefault(e => string.Equals(e.FullPath, renamed, StringComparison.OrdinalIgnoreCase));
            updatingUi = false;
            selectedEntry = FileList.SelectedItem as FileEntry;
            SetStatus("已重命名为：" + Path.GetFileName(renamed));
        });
    }

    private void DeleteEntry(FileEntry entry)
    {
        var message = $"确定将「{entry.Name}」移到回收站吗？" + (entry.IsFolder ? "\n文件夹内的所有内容也会一并移到回收站。" : "");
        bool confirmed;
        if (ConfirmDeleteOverride != null)
            confirmed = ConfirmDeleteOverride("删除文件", message);
        else
            confirmed = MessageBox.Show(Window.GetWindow(this), message, "删除文件", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        if (!confirmed) return;
        try
        {
            var result = FileBrowser.Delete(entry.FullPath, permanentFallback: IsInsideOrEqual(entry.FullPath, root));
            if (Active is { } tab)
            {
                if (string.Equals(tab.SelectedPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)) tab.SelectedPath = null;
                if (string.Equals(tab.PreviewPath, entry.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    tab.PreviewPath = null;
                    ResetPreviewState();
                }
            }
            RefreshView();
            SetStatus($"「{entry.Name}」{result}。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            SetStatus("删除失败：" + ex.Message, true);
        }
    }

    private void CopyPath(string path)
    {
        try
        {
            Clipboard.SetText(path);
            SetStatus("已复制路径：" + path);
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            SetStatus("复制路径失败：" + ex.Message, true);
        }
    }

    // ---------------------------------------------------------------- context menu

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("预览 / 进入", (_, _) => { if (ContextTarget() is { } entry) OpenEntry(entry); }));
        menu.Items.Add(MenuItem("在资源管理器中显示", (_, _) => { if (ContextTarget() is { } entry) RevealPath(entry.FullPath); }));
        menu.Items.Add(MenuItem("复制路径", (_, _) => { if (ContextTarget() is { } entry) CopyPath(entry.FullPath); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("重命名", (_, _) => { if (ContextTarget() is { } entry) RenameEntry(entry); }));
        menu.Items.Add(MenuItem("删除", (_, _) => { if (ContextTarget() is { } entry) DeleteEntry(entry); }));
        return menu;
    }

    private static MenuItem MenuItem(string header, RoutedEventHandler click)
    {
        var item = new MenuItem { Header = header };
        item.Click += click;
        return item;
    }

    private FileEntry? ContextTarget() => contextEntry ?? selectedEntry;

    private void OnListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        contextEntry = EntryFromSource(e.OriginalSource as DependencyObject);
        if (contextEntry == null)
        {
            e.Handled = true;
            return;
        }
        updatingUi = true;
        FileList.SelectedItem = contextEntry;
        updatingUi = false;
        selectedEntry = contextEntry;
    }

    // ---------------------------------------------------------------- inline input overlay

    private void AskInput(string title, string hint, string initial, bool selectStem, Action<string> onConfirm)
    {
        InputTitle.Text = title;
        InputHint.Text = hint;
        InputBox.Text = initial;
        InputError.Text = "";
        InputError.Visibility = Visibility.Collapsed;
        inputConfirm = onConfirm;
        InputOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            InputBox.Focus();
            var length = selectStem ? Path.GetFileNameWithoutExtension(initial).Length : initial.Length;
            InputBox.Select(0, Math.Max(0, length));
        }), DispatcherPriority.Input);
    }

    private void HideInput()
    {
        inputConfirm = null;
        InputOverlay.Visibility = Visibility.Collapsed;
        InputError.Visibility = Visibility.Collapsed;
        InputBox.Text = "";
    }

    private void InputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (InputError.Visibility == Visibility.Visible)
        {
            InputError.Text = "";
            InputError.Visibility = Visibility.Collapsed;
        }
    }

    private void InputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            InputConfirmClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideInput();
            e.Handled = true;
        }
    }

    private void InputCancelClick(object sender, RoutedEventArgs e) => HideInput();

    private void InputConfirmClick(object sender, RoutedEventArgs e)
    {
        if (inputConfirm == null) return;
        try
        {
            inputConfirm(InputBox.Text);
            HideInput();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException)
        {
            InputError.Text = ex.Message;
            InputError.Visibility = Visibility.Visible;
            InputBox.Focus();
        }
    }

    private void OnDrawerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsInputOpen && e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (IsInputOpen)
        {
            HideInput();
            e.Handled = true;
        }
        else if (SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (IsPreviewOpen)
        {
            ClosePreview();
            e.Handled = true;
        }
    }


    // ---------------------------------------------------------------- helpers

    private FileEntry BuildEntry(string path)
    {
        var info = new FileInfo(path);
        var rootFolder = Active?.RootFolder ?? root;
        return new FileEntry
        {
            Name = info.Name,
            FullPath = path,
            IsFolder = false,
            Size = info.Exists ? info.Length : 0,
            Modified = info.Exists ? info.LastWriteTime : DateTime.MinValue,
            RelativeFolder = Path.GetDirectoryName(path) is { } dir ? RelativeFolder(rootFolder, dir) : "",
        };
    }

    private static string RelativeFolder(string rootFolder, string folder)
    {
        if (string.IsNullOrEmpty(rootFolder)) return "";
        var rel = Path.GetRelativePath(rootFolder, folder);
        return rel == "." || rel.StartsWith("..", StringComparison.Ordinal) ? "" : rel.Replace('\\', '/');
    }

    private static bool IsInsideOrEqual(string path, string rootFolder)
    {
        if (string.IsNullOrEmpty(rootFolder)) return false;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootFull = Path.GetFullPath(rootFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Equals(rootFull, StringComparison.OrdinalIgnoreCase)) return true;
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private string ShortPath(string path)
    {
        if (root.Length > 0 && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            var rel = path[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return rel.Length == 0 ? "产物" : "产物/" + rel.Replace('\\', '/');
        }
        return path;
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : "…" + text[^(max - 1)..];

    private void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = isError ? DangerBrush : mutedBrush;
    }
}
