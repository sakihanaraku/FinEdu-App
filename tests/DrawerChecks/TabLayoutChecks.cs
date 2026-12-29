using System.IO;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FinEduApp;
using FinEduTests;

namespace DrawerChecks;

internal static partial class Program
{
    private static Rect BoundsInDrawer(FrameworkElement element, FrameworkElement drawer)
    {
        var origin = element.TransformToAncestor(drawer).Transform(new Point(0, 0));
        return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private static void AssertInsideDrawer(FrameworkElement element, FileDrawer drawer, string what)
    {
        Assert(element.IsVisible && element.ActualWidth > 0, what + " must be visible and laid out");
        var rect = BoundsInDrawer(element, drawer);
        Assert(rect.Left >= -1 && rect.Right <= drawer.ActualWidth + 1,
            $"{what} must fit inside the narrow drawer (left={rect.Left:0.#}, right={rect.Right:0.#}, drawer={drawer.ActualWidth:0.#})");
    }

    /// <summary>
    /// Ledger #02/#08: a tab's × closes only that tab (even the last one), never the drawer and never files;
    /// switching/closing restores the surviving tab's own search, folder, back stack and inline preview;
    /// re-entering a workspace focuses its existing root tab even when it currently shows a subfolder.
    /// </summary>
    private static void TabLifecycleChecks(FakeServer server, TestProfile profile)
    {
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            var drawer = main.FileDrawer;
            ClickButton(main.DrawerToggle);
            Pump(350);
            Assert(drawer.IsVisible && drawer.IsConnected, "drawer opens for tab lifecycle checks");
            var rootFile = Path.Combine(drawer.AccountRoot, "teaching-projects.json");
            Assert(File.Exists(rootFile), "fixture file exists before closing tabs");

            // Closing the last tab leaves an explicit, actionable zero-tab state.
            Assert(drawer.Tabs.Count == 1, "starts with one tab");
            ClickId(drawer.TabStrip, "DrawerTabClose_0");
            Pump(150);
            Assert(drawer.Tabs.Count == 0 && drawer.ActiveTab == null, "closing the last tab is allowed and leaves zero tabs");
            Assert(drawer.IsVisible, "closing the last tab keeps the drawer open");
            Assert(drawer.NoTabsPanel.Visibility == Visibility.Visible, "zero-tab hint is shown");
            Assert(drawer.TabStrip.Children.Count == 0, "zero tabs leave an empty tab strip");
            Assert(string.IsNullOrEmpty(drawer.SearchBox.Text), "zero tabs clear the search box");
            Assert(drawer.PreviewPane.Visibility != Visibility.Visible && drawer.ListPane.Visibility == Visibility.Visible, "zero tabs show the list area, not a stale preview");
            Assert(drawer.FileList.ItemsSource == null && drawer.FileList.Visibility != Visibility.Visible, "zero tabs clear the file list");
            Assert(File.Exists(rootFile), "closing the last tab does not delete files");
            Assert(drawer.NoTabsNewButton.IsVisible && drawer.NoTabsOpenButton.IsVisible, "zero-tab hint offers 新建分页 and 打开文件夹");
            Assert(drawer.NewTabButton.IsVisible && drawer.PickFolderButton.IsVisible, "existing new-tab and open-folder controls stay reachable");
            Assert(drawer.NavBack.IsEnabled == false && drawer.NavUp.IsEnabled == false, "zero tabs disable back/up navigation");
            ClickButton(drawer.NoTabsNewButton);
            Pump(180);
            Assert(drawer.Tabs.Count == 1 && drawer.ActiveTab!.Title == "新分页", "zero-tab 新建分页 action creates and focuses a tab");
            Assert(drawer.NoTabsPanel.Visibility != Visibility.Visible, "empty-state overlay hides after creating a tab");
            Assert(Entries(drawer).Any(e => e.Name == "deliveries"), "new tab lists the account folder again");

            // Tab A: deliveries folder + inline preview; Tab B: root folder + search text.
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "deliveries"));
            Pump(150);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "lesson.md"));
            Pump(250);
            Assert(drawer.IsPreviewOpen && drawer.ActiveTab!.PreviewPath?.EndsWith("lesson.md", StringComparison.OrdinalIgnoreCase) == true,
                "tab A has its inline preview open");
            var tabA = drawer.ActiveTab!;
            ClickButton(drawer.NewTabButton);
            Pump(150);
            Assert(drawer.Tabs.Count == 2 && drawer.ActiveTab!.Title == "新分页", "new tab starts as 新分页");
            drawer.SearchBox.Text = "report";
            Pump(450);
            var tabB = drawer.ActiveTab!;
            Assert(tabB.Search == "report", "tab B records its search text");
            ClickId(drawer.TabStrip, "DrawerTab_0");
            Pump(300);
            Assert(ReferenceEquals(drawer.ActiveTab, tabA), "selecting tab A activates it");
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview?.Path.EndsWith("lesson.md", StringComparison.OrdinalIgnoreCase) == true,
                "SelectTab restores tab A's saved inline preview");
            Assert(drawer.ActiveTab!.Folder.EndsWith("deliveries", StringComparison.OrdinalIgnoreCase) && drawer.SearchBox.Text == "",
                "SelectTab restores tab A's folder and empty search");

            // Closing the active tab must restore the other tab exactly like SelectTab does (search, no preview leak).
            ClickId(drawer.TabStrip, "DrawerTabClose_0");
            Pump(500);
            Assert(drawer.Tabs.Count == 1 && ReferenceEquals(drawer.ActiveTab, tabB), "closing active tab A focuses the remaining tab B");
            Assert(drawer.SearchBox.Text == "report" && drawer.ActiveTab!.Search == "report", "closing active tab restores tab B's search text");
            var filtered = Entries(drawer);
            Assert(filtered.Count > 0 && filtered.All(e => e.Name.Contains("report", StringComparison.OrdinalIgnoreCase) || e.RelativeFolder.Contains("report", StringComparison.OrdinalIgnoreCase)),
                "closing active tab restores tab B's filtered list");
            Assert(!drawer.IsPreviewOpen, "tab A's preview is not leaked into tab B");
            Assert(drawer.ActiveTab!.Folder.Equals(drawer.AccountRoot, StringComparison.OrdinalIgnoreCase), "tab B is back in the account root");
            Assert(drawer.NoTabsPanel.Visibility != Visibility.Visible, "zero-tab hint stays hidden while a tab remains");
            drawer.SearchBox.Text = "";
            Pump(350);

            // Now the active tab is a fresh root tab; add a preview tab C, then close the active one to restore C's preview.
            ClickButton(drawer.NewTabButton);
            Pump(150);
            Assert(drawer.Tabs.Count == 2 && drawer.ActiveTab!.Title == "新分页", "third tab creates");
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "deliveries"));
            Pump(150);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "lesson.tex"));
            Pump(250);
            var tabC = drawer.ActiveTab!;
            Assert(drawer.IsPreviewOpen && tabC.PreviewPath?.EndsWith("lesson.tex", StringComparison.OrdinalIgnoreCase) == true, "tab C has its preview open");
            Assert(tabC.BackStack.Count >= 1, "tab C has a back stack after navigating into deliveries");
            var tabCBackCount = tabC.BackStack.Count;
            ClickId(drawer.TabStrip, "DrawerTab_0");
            Pump(200);
            Assert(!drawer.IsPreviewOpen, "switching to tab B shows its own list without tab C's preview");
            ClickId(drawer.TabStrip, "DrawerTabClose_0");
            Pump(350);
            Assert(drawer.Tabs.Count == 1 && ReferenceEquals(drawer.ActiveTab, tabC), "closing the active tab focuses tab C");
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview!.Kind == FilePreviewKind.Latex &&
                   drawer.CurrentPreview.Path.EndsWith("lesson.tex", StringComparison.OrdinalIgnoreCase),
                "closing the active tab restores tab C's saved preview");
            Assert(drawer.ActiveTab!.Folder.EndsWith("deliveries", StringComparison.OrdinalIgnoreCase) &&
                   drawer.ActiveTab.BackStack.Count == tabCBackCount, "closing the active tab restores tab C's folder and back stack");
            Assert(drawer.BreadcrumbPanel.Children.Count >= 3, "restored tab C shows its breadcrumb");
            Assert(drawer.SearchBox.Text == "", "restored tab C shows its own empty search");
            Assert(drawer.NavUp.IsEnabled, "restored tab C keeps its navigation state");

            // Closing an inactive tab must not disturb the active tab's preview/list/search.
            ClickButton(drawer.NewTabButton);
            Pump(150);
            Assert(drawer.Tabs.Count == 2 && drawer.ActiveTab!.Title == "新分页", "second tab for inactive-close check");
            ClickId(drawer.TabStrip, "DrawerTab_0");
            Pump(300);
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview!.Path.EndsWith("lesson.tex", StringComparison.OrdinalIgnoreCase), "tab C preview restored again");
            var beforeEntries = Entries(drawer).Select(e => e.FullPath).ToList();
            ClickId(drawer.TabStrip, "DrawerTabClose_1");
            Pump(250);
            Assert(drawer.Tabs.Count == 1 && ReferenceEquals(drawer.ActiveTab, tabC), "closing inactive tab keeps tab C active");
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview!.Path.EndsWith("lesson.tex", StringComparison.OrdinalIgnoreCase),
                "closing an inactive tab leaves the active preview untouched");
            Assert(drawer.SearchBox.Text == "" && Entries(drawer).Select(e => e.FullPath).SequenceEqual(beforeEntries),
                "closing an inactive tab leaves the active list/search untouched");

            // Workspace re-entry: same RootFolder tab is focused even when it currently shows a subfolder.
            var wsRoot = Path.Combine(profile.DataRoot, "tab-workspace-root");
            var sub = Path.Combine(wsRoot, "子目录");
            Directory.CreateDirectory(sub);
            var notePath = Path.Combine(sub, "note.md");
            File.WriteAllText(notePath, "# 工作区笔记\n\n用于验证重新进入工作区不会重置已保存的预览。", Encoding.UTF8);
            var tabsBefore = drawer.Tabs.Count;
            drawer.ShowWorkspaceFolder(wsRoot, "我的工作区");
            Pump(250);
            Assert(drawer.Tabs.Count == tabsBefore + 1, "first workspace entry creates one workspace-root tab");
            var wsTab = drawer.ActiveTab!;
            Assert(wsTab.RootFolder.Equals(wsRoot, StringComparison.OrdinalIgnoreCase) && wsTab.Folder.Equals(wsRoot, StringComparison.OrdinalIgnoreCase),
                "workspace tab starts at the workspace root");
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "子目录"));
            Pump(200);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "note.md"));
            Pump(250);
            Assert(wsTab.Folder.Equals(sub, StringComparison.OrdinalIgnoreCase) && wsTab.BackStack.Count == 1, "workspace tab navigated into the subfolder");
            Assert(drawer.IsPreviewOpen && wsTab.PreviewPath?.Equals(notePath, StringComparison.OrdinalIgnoreCase) == true, "workspace tab opened the subfolder preview");
            drawer.ShowWorkspaceFolder(wsRoot, "我的工作区");
            Pump(350);
            Assert(drawer.Tabs.Count == tabsBefore + 1, "re-entering the workspace does not duplicate a tab from a subfolder");
            Assert(ReferenceEquals(drawer.ActiveTab, wsTab), "re-entering the workspace focuses the existing workspace-root tab");
            Assert(wsTab.Folder.Equals(sub, StringComparison.OrdinalIgnoreCase), "re-entering the workspace keeps the saved subfolder");
            Assert(wsTab.BackStack.Count == 1, "re-entering the workspace keeps the saved back stack");
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview?.Path.Equals(notePath, StringComparison.OrdinalIgnoreCase) == true,
                "re-entering the workspace restores the saved preview instead of resetting it");
            Assert(drawer.BreadcrumbPanel.Children.Count >= 3 && drawer.NavBack.IsEnabled, "restored workspace tab keeps breadcrumb and back navigation");

            // Zero tabs: choosing a folder creates a fresh tab (the dialog-free SetTabRoot path).
            while (drawer.Tabs.Count > 0)
            {
                ClickId(drawer.TabStrip, "DrawerTabClose_0");
                Pump(120);
            }
            Assert(drawer.Tabs.Count == 0 && drawer.NoTabsPanel.Visibility == Visibility.Visible, "all tabs can be closed to the zero-tab hint");
            drawer.SetTabRoot(wsRoot);
            Pump(200);
            Assert(drawer.Tabs.Count == 1 && drawer.ActiveTab!.Folder.Equals(wsRoot, StringComparison.OrdinalIgnoreCase),
                "open-folder from zero tabs creates and focuses a tab rooted at the chosen folder");
            Assert(drawer.NoTabsPanel.Visibility != Visibility.Visible && Entries(drawer).Any(e => e.Name == "子目录"),
                "tab created from zero tabs shows the chosen folder listing");

            // Zero tabs: a direct preview request still works (delivery hand-off uses the dedicated tab path).
            ClickId(drawer.TabStrip, "DrawerTabClose_0");
            Pump(150);
            Assert(drawer.Tabs.Count == 0, "zero tabs again");
            var previewed = drawer.PreviewFile(notePath, "交付预览", dedicatedTab: true);
            Pump(250);
            Assert(previewed && drawer.Tabs.Count == 1 && drawer.ActiveTab!.DeliveryPreview, "PreviewFile(dedicatedTab) creates its hand-off tab when there are zero tabs");
            Assert(drawer.IsPreviewOpen && drawer.NoTabsPanel.Visibility != Visibility.Visible, "preview after zero tabs hides the empty hint");
            drawer.Disconnect();
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>
    /// Ledger #23 file drawer: at the minimum 950x660 window (drawer ~332 DIP) preview/actions/input dialog
    /// stay inside the drawer and the in-drawer collapse entry is clear and actually collapses it.
    /// </summary>
    private static void NarrowDrawerLayoutChecks(FakeServer server, TestProfile profile)
    {
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            main.Width = 950;
            main.Height = 660;
            Pump(350);
            var drawer = main.FileDrawer;
            ClickButton(main.DrawerToggle);
            Pump(420);
            Assert(drawer.IsVisible && drawer.IsConnected, "drawer opens at 950x660");
            Assert(drawer.ActualWidth <= 340 && drawer.ActualWidth >= 260,
                $"drawer compresses to the narrow window (actual={drawer.ActualWidth:0.#})");
            Assert(drawer.DrawerCollapse.IsVisible && AutomationProperties.GetName(drawer.DrawerCollapse).Contains("收起"),
                "the in-drawer collapse entry is visible with an explicit 收起 name");
            Assert((drawer.DrawerCollapse.ToolTip as string ?? "").Contains("收起文件栏"), "collapse entry has an explanatory tooltip");
            Assert(((string)drawer.PreviewBack.Content).Contains("返回列表"), "preview back is labelled as returning to the list");
            foreach (var (control, label) in new (FrameworkElement, string)[]
                     {
                         (drawer.DrawerCollapse, "collapse entry"), (drawer.NewTabButton, "new tab button"),
                         (drawer.RevealButton, "reveal action"), (drawer.ChangesButton, "recent action"), (drawer.TerminalButton, "terminal action"),
                         (drawer.NavBack, "back"), (drawer.NavUp, "up"), (drawer.RefreshButton, "refresh"),
                         (drawer.SearchBox, "search box"), (drawer.NewFolderButton, "new folder"), (drawer.ImportButton, "import"),
                         (drawer.PickFolderButton, "pick folder"), (drawer.FileList, "file list"),
                     })
                AssertInsideDrawer(control, drawer, label);
            Assert(drawer.RevealButton.ActualWidth >= 80 && drawer.ChangesButton.ActualWidth >= 80 && drawer.TerminalButton.ActualWidth >= 80,
                "quick actions remain usable at the narrow width");

            // Inline preview stays inside the drawer and its document area is laid out to scroll.
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "deliveries"));
            Pump(200);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "lesson.md"));
            Pump(350);
            Assert(drawer.IsPreviewOpen, "preview opens at the narrow width");
            foreach (var (control, label) in new (FrameworkElement, string)[]
                     {
                         (drawer.PreviewBack, "preview back"), (drawer.PreviewTitle, "preview title"), (drawer.PreviewOpen, "preview open"),
                         (drawer.PreviewReveal, "preview reveal"), (drawer.PreviewRename, "preview rename"),
                         (drawer.PreviewCopyPath, "preview copy path"), (drawer.PreviewDelete, "preview delete"),
                     })
                AssertInsideDrawer(control, drawer, label);
            Assert(AllVisual<MarkdownView>(drawer).Any(m => m.IsVisible && m.ActualHeight > 40), "narrow preview gives the markdown view usable height");
            Assert(AllVisual<FlowDocumentScrollViewer>(drawer).Any(v => v.IsVisible && v.ActualHeight > 40),
                "narrow preview keeps the document scroll viewer laid out");

            // Inline input dialog must not use its fixed 330px surface inside a ~308px content column.
            ClickButton(drawer.PreviewBack);
            Pump(120);
            ClickButton(drawer.NewFolderButton);
            Pump(200);
            Assert(drawer.IsInputOpen, "new-folder input overlay opens at the narrow width");
            var overlaySurface = AllVisual<Border>(drawer.InputOverlay)
                .FirstOrDefault(b => b.Child is StackPanel && b.ActualWidth > 0 && b.ActualWidth < drawer.ActualWidth);
            Assert(overlaySurface != null && overlaySurface.ActualWidth <= drawer.InputOverlay.ActualWidth + 0.5,
                $"input dialog surface shrinks to the narrow drawer (surface={overlaySurface?.ActualWidth:0.#}, overlay={drawer.InputOverlay.ActualWidth:0.#})");
            AssertInsideDrawer(drawer.InputBox, drawer, "input box");
            AssertInsideDrawer(drawer.InputCancel, drawer, "input cancel");
            AssertInsideDrawer(drawer.InputConfirm, drawer, "input confirm");
            ClickButton(drawer.InputCancel);
            Pump(100);
            Assert(!drawer.IsInputOpen, "input overlay cancels without creating anything");

            // The in-drawer collapse entry collapses the drawer through MainWindow, keeping tabs and files.
            var tabsBefore = drawer.Tabs.Count;
            var fileBefore = File.Exists(Path.Combine(drawer.AccountRoot, "teaching-projects.json"));
            ClickButton(drawer.DrawerCollapse);
            Pump(420);
            Assert(!drawer.IsVisible, "in-drawer collapse entry collapses the drawer");
            Assert(drawer.IsConnected && drawer.Tabs.Count == tabsBefore, "collapsing keeps the drawer connected with its tabs");
            Assert(fileBefore && File.Exists(Path.Combine(drawer.AccountRoot, "teaching-projects.json")), "collapsing deletes no files");
            drawer.Disconnect();
        }
        finally
        {
            main.Close();
        }
    }

    private static Rect WindowBounds(FrameworkElement element, Window window)
    {
        var origin = element.TransformToAncestor(window).Transform(new Point(0, 0));
        return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private static void AssertModeSelectorComplete(MainWindow main, string phase)
    {
        main.UpdateLayout();
        var windowWidth = main.ActualWidth;
        var topBar = WindowBounds(main.TopBar, main);
        var workspace = WindowBounds(main.WorkspaceHost, main);
        var caption = WindowBounds(main.WindowCaptionButtons, main);
        var modeButton = WindowBounds(main.ModeSelectorButton, main);
        var drawerVisible = Math.Max(0, main.WorkspaceHost.Margin.Right);
        var expectedReserve = Math.Max(0, 148 - drawerVisible);
        Assert(main.TopBar.IsVisible && main.ModeSelectorButton.IsVisible && main.ModeSelectorButton.IsEnabled,
            $"{phase}: mode selector must be visible and enabled");
        Assert(Math.Abs(main.TopBar.Margin.Right - expectedReserve) < 0.6,
            $"{phase}: TopBar right reserve {main.TopBar.Margin.Right:0.##} must follow drawer-visible width {drawerVisible:0.##} (expected {expectedReserve:0.##})");
        Assert(topBar.Left >= workspace.Left - 0.5 && topBar.Right <= workspace.Right + 0.5,
            $"{phase}: TopBar must stay inside the compressed workspace (bar={topBar.Left:0.#}..{topBar.Right:0.#}, workspace={workspace.Left:0.#}..{workspace.Right:0.#})");
        Assert(caption.Left - topBar.Right >= 9.5,
            $"{phase}: TopBar must keep a clear gap before the caption buttons (barRight={topBar.Right:0.#}, captionLeft={caption.Left:0.#})");
        Assert(caption.Left + caption.Width <= windowWidth + 0.5 && caption.Width >= 137.5,
            $"{phase}: all three 46 DIP caption buttons stay at the window's right edge");
        Assert(modeButton.Left >= topBar.Left - 0.5 && modeButton.Right <= topBar.Right + 0.5 &&
               modeButton.Top >= topBar.Top - 0.5 && modeButton.Bottom <= topBar.Bottom + 0.5,
            $"{phase}: mode button must fit completely inside TopBar (button={modeButton.Left:0.#}..{modeButton.Right:0.#}, bar={topBar.Left:0.#}..{topBar.Right:0.#})");

        // The label, leading icon and dropdown arrow are separate TextBlocks. Their arranged
        // bounds and natural text widths must all fit inside the button, not merely be clipped.
        var textParts = AllVisual<TextBlock>(main.ModeSelectorButton).Where(t => t.IsVisible && !string.IsNullOrEmpty(t.Text)).ToList();
        Assert(textParts.Count >= 3 && textParts.Contains(main.ModeSelectorLabel) && textParts.Contains(main.ModeSelectorIcon),
            $"{phase}: icon, mode name and dropdown arrow must all be present");
        foreach (var part in textParts)
        {
            var bounds = WindowBounds(part, main);
            Assert(part.ActualWidth > 0 && bounds.Left >= modeButton.Left - 0.5 && bounds.Right <= modeButton.Right + 0.5,
                $"{phase}: mode part '{part.Text}' must fit inside its button (part={bounds.Left:0.#}..{bounds.Right:0.#}, button={modeButton.Left:0.#}..{modeButton.Right:0.#})");
            var typeface = new Typeface(part.FontFamily, part.FontStyle, part.FontWeight, part.FontStretch);
            var natural = new FormattedText(part.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, part.FontSize, part.Foreground, VisualTreeHelper.GetDpi(part).PixelsPerDip).WidthIncludingTrailingWhitespace;
            Assert(part.ActualWidth >= natural - 1.0,
                $"{phase}: mode part '{part.Text}' must get its natural width {natural:0.#} (actual {part.ActualWidth:0.#})");
        }
        var arrow = textParts.Last();
        Console.WriteLine($"LAYOUT  {phase}: window={windowWidth:0.#}; workspace={workspace.Left:0.#}..{workspace.Right:0.#}; topbar={topBar.Left:0.#}..{topBar.Right:0.#}; drawerVisible={drawerVisible:0.#}; reserve={main.TopBar.Margin.Right:0.##}; mode={modeButton.Left:0.#}..{modeButton.Right:0.#} / {modeButton.Width:0.#}; modeText='{main.ModeSelectorLabel.Text}'; parts={textParts.Count}; captionLeft={caption.Left:0.#}; captionGap={caption.Left - topBar.Right:0.#}");
        foreach (var point in new[]
                 {
                     new Point(modeButton.Left + modeButton.Width / 2, modeButton.Top + modeButton.Height / 2),
                     new Point(WindowBounds(main.ModeSelectorLabel, main).Left + main.ModeSelectorLabel.ActualWidth / 2, modeButton.Top + modeButton.Height / 2),
                     new Point(WindowBounds(arrow, main).Left + arrow.ActualWidth / 2, modeButton.Top + modeButton.Height / 2),
                 })
        {
            var hit = main.InputHitTest(point) as DependencyObject;
            Assert(hit != null && (ReferenceEquals(hit, main.ModeSelectorButton) || main.ModeSelectorButton.IsAncestorOf(hit)),
                $"{phase}: hit test at {point.X:0.#},{point.Y:0.#} must reach the mode selector, not a caption or drawer overlay (got {hit?.GetType().Name ?? "null"})");
        }
    }

    /// <summary>
    /// Regression for the independent narrow-window recheck: at 950 x 660 with the right drawer
    /// open and the left rail expanded, the fixed 148 DIP caption reserve squeezed both 4-character
    /// mode names and the dropdown arrow. The reserve now follows the drawer-visible width.
    /// </summary>
    private static void TopBarCaptionClearanceChecks(FakeServer server, TestProfile profile)
    {
        foreach (var teacher in new[] { true, false })
        {
            var role = teacher ? "teacher" : "student";
            var (main, service) = CreateShell(server, teacher);
            try
            {
                var drawer = main.FileDrawer;
                var target = teacher ? (RadioButton)main.LessonMode : main.ReviewMode;
                var alternate = teacher ? (RadioButton)main.TutorMode : main.CoachMode;
                target.IsChecked = true;
                Pump(450);
                Assert(main.ModeSelectorLabel.Text == (teacher ? "备课设计" : "作业点评"),
                    $"{role}: exact four-character mode label is selected for layout checks");

                // Normal large window: closed reserve, open release and closed restoration.
                Assert(drawer.Visibility != Visibility.Visible && Math.Abs(main.TopBar.Margin.Right - 148) < 0.5,
                    $"{role} wide closed: initial 148 DIP caption reserve remains");
                AssertModeSelectorComplete(main, $"{role} 1480 closed");
                SaveWindowShot(main, $"round2fix-topbar-{role}-1480-closed.png");
                ClickButton(main.DrawerToggle);
                Pump(430);
                Assert(drawer.IsVisible && main.WorkspaceHost.Margin.Left >= 250,
                    $"{role} wide open: drawer opens with left sidebar still expanded");
                AssertModeSelectorComplete(main, $"{role} 1480 open");
                ClickButton(main.DrawerToggle);
                Pump(430);
                Assert(!drawer.IsVisible && Math.Abs(main.TopBar.Margin.Right - 148) < 0.5,
                    $"{role} wide closed again: the full caption reserve is restored");
                AssertModeSelectorComplete(main, $"{role} 1480 closed again");

                foreach (var (width, height) in new[] { (950, 660), (1160, 790) })
                {
                    main.Width = width;
                    main.Height = height;
                    Pump(380);
                    Assert(Math.Abs(main.ActualWidth - width) < 1.0 && Math.Abs(main.ActualHeight - height) < 1.0,
                        $"{role} {width}x{height}: requested window size is applied (actual {main.ActualWidth:0.#}x{main.ActualHeight:0.#})");
                    AssertModeSelectorComplete(main, $"{role} {width} closed");
                    if (width == 950) SaveWindowShot(main, $"round2fix-topbar-{role}-950-closed.png");
                    ClickButton(main.DrawerToggle);
                    Pump(430);
                    Assert(drawer.IsVisible && main.WorkspaceHost.Margin.Left >= 250,
                        $"{role} {width} open: right drawer is open while left rail remains expanded");
                    Assert(main.TopBar.Margin.Right < 0.6,
                        $"{role} {width} open: drawer covers the caption reserve, so TopBar must release it completely");
                    AssertModeSelectorComplete(main, $"{role} {width} open");
                    SaveWindowShot(main, $"round2fix-topbar-{role}-{width}-open.png");

                    // Real WPF button click opens the mode popup; both it and an option selection
                    // remain reachable while the workspace is at its narrowest.
                    ClickButton(main.ModeSelectorButton);
                    Pump(100);
                    Assert(main.ModeDropdownPopup.IsOpen, $"{role} {width} open: clicking the complete selector opens the mode list");
                    ClickButton(main.ModeSelectorButton);
                    Pump(100);
                    Assert(!main.ModeDropdownPopup.IsOpen, $"{role} {width} open: clicking it again closes the mode list");
                    alternate.IsChecked = true;
                    Pump(450);
                    Assert(alternate.IsChecked == true && main.ModeSelectorLabel.Text == (string)alternate.Content,
                        $"{role} {width} open: a different mode can be selected while the drawer stays open");
                    Assert(drawer.IsVisible, $"{role} {width} open: changing mode does not close the drawer");
                    AssertModeSelectorComplete(main, $"{role} {width} open after selecting {alternate.Content}");
                    target.IsChecked = true;
                    Pump(500);
                    Assert(target.IsChecked == true && main.ModeSelectorLabel.Text == (teacher ? "备课设计" : "作业点评"),
                        $"{role} {width} open: original four-character mode can be selected again");
                    Assert(drawer.IsVisible, $"{role} {width} open: drawer remains open after returning to the original mode");
                    AssertModeSelectorComplete(main, $"{role} {width} open restored {target.Content}");

                    ClickButton(main.DrawerToggle);
                    Pump(430);
                    Assert(!drawer.IsVisible && Math.Abs(main.TopBar.Margin.Right - 148) < 0.5,
                        $"{role} {width} collapsed: TopBar restores the full 148 DIP reserve for caption buttons");
                    AssertModeSelectorComplete(main, $"{role} {width} collapsed");
                    if (width == 950) SaveWindowShot(main, $"round2fix-topbar-{role}-950-closed-after.png");
                }
                drawer.Disconnect();
            }
            finally
            {
                main.Close();
            }
        }
    }
}
