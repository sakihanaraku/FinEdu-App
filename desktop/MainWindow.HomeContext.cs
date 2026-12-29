using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FinEduApp;

/// <summary>
/// ChatGPT-style home chrome on TaskArea: workspace selector, workspace permission settings
/// and clean suggestion rows, while keeping the existing composer, usage bar and coach consent flow.
/// </summary>
public partial class MainWindow
{
    private static readonly SolidColorBrush HomeErrorBrush = FrozenBrush(168, 71, 37);

    private static readonly SolidColorBrush[] HomeBadgeBacks =
    {
        FrozenBrush(231, 245, 241), FrozenBrush(232, 240, 254), FrozenBrush(243, 232, 255),
        FrozenBrush(254, 243, 199), FrozenBrush(220, 252, 231), FrozenBrush(255, 237, 213),
    };
    private static readonly SolidColorBrush[] HomeBadgeFgs =
    {
        FrozenBrush(0, 108, 99), FrozenBrush(26, 86, 219), FrozenBrush(126, 34, 206),
        FrozenBrush(146, 64, 14), FrozenBrush(21, 128, 61), FrozenBrush(194, 65, 12),
    };

    private HomeContextData homeData = new();
    private string homeLoadedKey = "";
    private List<HomeWorkspaceItem> homeWorkspaces = [];
    private readonly HashSet<string> autoSavedHomeJobs = new(StringComparer.Ordinal);
    private DispatcherTimer? homeStatusTimer;

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private WorkspacePermission HomePermission => HomeContextRules.ParsePermission(homeData.Permission);

    private void ApplyHomeChrome(bool welcome, bool tutor, bool coach, bool conversation, bool signedIn)
    {
        if (welcome)
        {
            Composer.HorizontalAlignment = HorizontalAlignment.Stretch;
            Composer.MaxWidth = 860;
            Composer.Padding = new Thickness(20, 18, 20, 13);
            PromptRow.MinHeight = 96;
            PromptRow.MaxHeight = 180;
            Empty.VerticalAlignment = VerticalAlignment.Bottom;
            Empty.Margin = new Thickness(0, 0, 0, 12);
            ActionWelcomeSub.Visibility = Visibility.Collapsed;
            HomeUnderPanel.Visibility = Visibility.Visible;
            HomeUnderPanel.Margin = new Thickness(0, 4, 0, 86);
            OtherExamples.Visibility = !tutor && !coach ? Visibility.Visible : Visibility.Collapsed;
            if (!tutor && !coach) UpdateOtherHomeExamples();
            SyncHomeContext();
            RefreshHomeContextUI();
            Round2HomeOnWelcome();
        }
        else
        {
            Round2HomeHide();
            Composer.HorizontalAlignment = HorizontalAlignment.Stretch;
            Composer.MaxWidth = double.PositiveInfinity;
            Composer.Padding = new Thickness(12, 14, 12, 11);
            PromptRow.MinHeight = 40;
            PromptRow.MaxHeight = 132;
            Empty.VerticalAlignment = VerticalAlignment.Center;
            Empty.Margin = new Thickness(0);
            HomeUnderPanel.Visibility = Visibility.Collapsed;
            HomeUnderPanel.Margin = new Thickness(0, 4, 0, 0);
            CloseHomePopups();
        }
    }

    private void CloseHomePopups()
    {
        CloseModeDropdown();
        if (WorkspacePopup != null) WorkspacePopup.IsOpen = false;
        if (HomePermissionPopup != null) HomePermissionPopup.IsOpen = false;
        if (WorkspaceNewPanel != null) WorkspaceNewPanel.Visibility = Visibility.Collapsed;
    }

    private void UpdateOtherHomeExamples()
    {
        var items = mode.Code switch
        {
            "quiz" => new[]
            {
                ("围绕易错点出 5 道练习题", "围绕本课易错点出 5 道分层练习题，题目与答案解析分开排版。"),
                ("生成一组基础过关题", "帮我出一组 6 道基础过关题，覆盖核心概念与基本运算，附参考答案。"),
                ("出 3 道生活情境应用题", "出 3 道贴近生活情境的应用题，要求写出已知条件和解题过程。"),
            },
            "review" => new[]
            {
                ("批改一道一元一次方程", "原题：解方程 2(x - 3) = 8。学生作答：2x - 3 = 8，所以 x = 5.5。请指出出错步骤，并提供一道巩固练习。"),
                ("分析错误原因并出巩固题", "请帮我检查学生作答中的首个错误步骤，分析是概念不清还是运算失误，并给出 2 道巩固题。"),
                ("给出分步骤订正建议", "请针对下面的学生作答给出分步骤订正建议和评分要点："),
            },
            _ => new[]
            {
                (mode.Question, mode.Example),
                ("帮我梳理解题思路", mode.Example),
                ("用更简单的例子讲解", mode.Example),
            },
        };
        var boxes = new[] { (OtherExample1), (OtherExample2), (OtherExample3) };
        for (var i = 0; i < boxes.Length && i < items.Length; i++)
        {
            boxes[i].Content = items[i].Item1;
            boxes[i].Tag = items[i].Item2;
        }
    }

    private void SyncHomeContext()
    {
        var key = AccountCurrent ? service.AccountRoot + "|" + (service.Username ?? "") : "";
        if (key == homeLoadedKey) return;
        homeLoadedKey = key;
        homeData = new HomeContextData();
        homeWorkspaces = [];
        HomeContextStatus.Text = "";
        if (key.Length == 0) return;
        try
        {
            homeData = new HomeContextStore(service.AccountRoot).Load();
            homeWorkspaces = HomeContextStore.BuildWorkspaces(service.AccountRoot, service.Username == "teacher", homeData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            homeWorkspaces = [];
        }
    }

    private void RefreshHomeContextUI()
    {
        if (homeWorkspaces.Count == 0) return;
        var selected = HomeContextStore.Selected(homeData, homeWorkspaces);
        HomeWorkspaceLabel.Text = selected.Name;
        HomeWorkspaceLabel.ToolTip = selected.Path;
        HomeWorkspaceButton.ToolTip = $"当前工作区：{selected.Path}\n点击切换工作区";
        var idx = ((selected.ColorIndex % HomeBadgeBacks.Length) + HomeBadgeBacks.Length) % HomeBadgeBacks.Length;
        HomeWorkspaceIcon.Background = HomeBadgeBacks[idx];
        HomeWorkspaceInitial.Text = string.IsNullOrEmpty(selected.Name) ? "工" : selected.Name[..1];
        HomeWorkspaceInitial.Foreground = HomeBadgeFgs[idx];
        HomePermissionLabel.Text = "文件权限 · " + HomeContextRules.PermissionLabel(HomePermission);
        HomePermissionButton.ToolTip = "工作区与文件权限：" + HomeContextRules.PermissionDetail(HomePermission);
    }

    private void SaveHomeContext()
    {
        if (!AccountCurrent) return;
        try
        {
            new HomeContextStore(service.AccountRoot).Save(homeData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetHomeStatus("设置保存失败：" + ex.Message, true);
        }
    }

    private void ReloadHomeContext()
    {
        homeLoadedKey = "";
        SyncHomeContext();
    }

    private void SetHomeStatus(string text, bool isError = false)
    {
        // No tooltip here: this text fills the rest of the bar and the 10 s timer clears the text
        // only, so a tooltip would pop up over empty space with a stale message.
        HomeContextStatus.Text = text;
        HomeContextStatus.Foreground = isError ? HomeErrorBrush : (Brush)FindResource("Teal");
        if (homeStatusTimer == null)
        {
            homeStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            homeStatusTimer.Tick += (_, _) =>
            {
                homeStatusTimer.Stop();
                HomeContextStatus.Text = "";
            };
        }
        homeStatusTimer.Stop();
        if (text.Length > 0) homeStatusTimer.Start();
    }

    // ---------------------------------------------------------------- workspace popup

    private void HomeWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (WorkspacePopup.IsOpen)
        {
            WorkspacePopup.IsOpen = false;
            return;
        }
        HomePermissionPopup.IsOpen = false;
        ReloadHomeContext();
        RefreshHomeContextUI();
        WorkspaceNewPanel.Visibility = Visibility.Collapsed;
        BuildWorkspaceItems();
        WorkspacePopup.IsOpen = true;
    }

    private void BuildWorkspaceItems()
    {
        WorkspaceItemsPanel.Children.Clear();
        for (var i = 0; i < homeWorkspaces.Count; i++)
        {
            var item = homeWorkspaces[i];
            var index = i;
            var selected = item.Id == HomeContextStore.Selected(homeData, homeWorkspaces).Id;
            var outer = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (item.IsCustom) outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var button = new Button
            {
                Style = (Style)FindResource("HomeRowButton"),
                Background = selected ? FreezeBrush(231, 245, 241) : Brushes.Transparent,
                Tag = item.Id,
            };
            AutomationProperties.SetAutomationId(button, $"HomeWorkspaceItem_{index}");
            AutomationProperties.SetName(button, "选择工作区 " + item.Name);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var idx = ((item.ColorIndex % HomeBadgeBacks.Length) + HomeBadgeBacks.Length) % HomeBadgeBacks.Length;
            var iconBorder = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(8), Background = HomeBadgeBacks[idx], VerticalAlignment = VerticalAlignment.Center };
            iconBorder.Child = new TextBlock
            {
                Text = string.IsNullOrEmpty(item.Name) ? "工" : item.Name[..1], FontSize = 12, FontWeight = FontWeights.Bold,
                Foreground = HomeBadgeFgs[idx], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(iconBorder);

            var textStack = new StackPanel { Margin = new Thickness(9, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Ink"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            textStack.Children.Add(new TextBlock
            {
                Text = item.Kind == "custom" ? item.Path : item.Subtitle, FontSize = 10.5, Foreground = (Brush)FindResource("Muted"),
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0), ToolTip = item.Path,
            });
            Grid.SetColumn(textStack, 1);
            row.Children.Add(textStack);

            var check = new TextBlock
            {
                Text = "✓", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Teal"),
                VerticalAlignment = VerticalAlignment.Center, Visibility = selected ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(check, 2);
            row.Children.Add(check);

            button.Content = row;
            button.Click += HomeWorkspaceSelectClick;
            outer.Children.Add(button);

            if (item.IsCustom)
            {
                var remove = new Button
                {
                    Content = "×", Style = (Style)FindResource("GhostCompact"), FontSize = 12,
                    Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(3, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center, ToolTip = "从列表移除（不删除本地文件夹）", Tag = item.Id,
                };
                AutomationProperties.SetAutomationId(remove, $"HomeWorkspaceRemove_{item.Id}");
                AutomationProperties.SetName(remove, "移除工作区 " + item.Name);
                remove.Click += HomeWorkspaceRemoveClick;
                Grid.SetColumn(remove, 1);
                outer.Children.Add(remove);
            }
            WorkspaceItemsPanel.Children.Add(outer);
        }
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }

    private void HomeWorkspaceSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = homeWorkspaces.FirstOrDefault(w => w.Id == id);
        if (item == null) return;
        homeData.SelectedWorkspaceId = item.Id;
        SaveHomeContext();
        WorkspacePopup.IsOpen = false;
        RefreshHomeContextUI();
        SetHomeStatus("已切换工作区：" + item.Name);
        if (FileDrawer.IsVisible)
        {
            FileDrawer.ShowWorkspaceFolder(item.Path, item.Name);
        }
    }

    private void HomeWorkspaceRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var item = homeWorkspaces.FirstOrDefault(w => w.Id == id && w.IsCustom);
        if (item == null) return;
        homeData.CustomWorkspaces.RemoveAll(w => w.Id == id);
        if (homeData.SelectedWorkspaceId == id) homeData.SelectedWorkspaceId = "default";
        SaveHomeContext();
        ReloadHomeContext();
        RefreshHomeContextUI();
        BuildWorkspaceItems();
        SetHomeStatus("已从列表移除（本地文件夹保留未删）");
    }

    private void WorkspaceNewClick(object sender, RoutedEventArgs e)
    {
        WorkspaceNewError.Visibility = Visibility.Collapsed;
        WorkspaceNewPanel.Visibility = Visibility.Visible;
        WorkspaceNameBox.Text = "";
        Dispatcher.BeginInvoke(new Action(() => WorkspaceNameBox.Focus()), DispatcherPriority.Input);
    }

    private void WorkspaceNewCancelClick(object sender, RoutedEventArgs e) => WorkspaceNewPanel.Visibility = Visibility.Collapsed;

    private void WorkspaceNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            WorkspaceNewConfirmClick(sender, e);
            e.Handled = true;
        }
    }

    private void WorkspaceNewConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent) return;
        try
        {
            var item = HomeContextStore.CreateNamedWorkspace(service.AccountRoot, WorkspaceNameBox.Text, homeData, homeWorkspaces);
            SaveHomeContext();
            ReloadHomeContext();
            WorkspaceNewPanel.Visibility = Visibility.Collapsed;
            WorkspacePopup.IsOpen = false;
            RefreshHomeContextUI();
            SetHomeStatus("已创建并选中工作区：" + item.Name);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            WorkspaceNewError.Text = ex.Message;
            WorkspaceNewError.Visibility = Visibility.Visible;
        }
    }

    private void WorkspaceBrowseClick(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent) return;
        var dialog = new OpenFolderDialog { Title = "选择作为工作区的本地文件夹", Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var item = HomeContextStore.AddPickedFolder(dialog.FolderName, homeData, homeWorkspaces);
            SaveHomeContext();
            ReloadHomeContext();
            WorkspacePopup.IsOpen = false;
            RefreshHomeContextUI();
            SetHomeStatus("已选中工作区：" + item.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetHomeStatus("添加工作区失败：" + ex.Message, true);
        }
    }

    private void WorkspaceAddFilesClick(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent || homeWorkspaces.Count == 0) return;
        var selected = HomeContextStore.Selected(homeData, homeWorkspaces);
        WorkspacePopup.IsOpen = false;
        try { Directory.CreateDirectory(selected.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var dialog = new OpenFileDialog
        {
            Title = $"从工作区「{selected.Name}」选择参考文件",
            Multiselect = true,
            InitialDirectory = Directory.Exists(selected.Path) ? selected.Path : null,
            Filter = "支持的文件|*.pdf;*.doc;*.docx;*.ppt;*.pptx;*.xls;*.xlsx;*.txt;*.md;*.csv;*.json;*.epub|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            AddPendingAttachments(dialog.FileNames, MultimodalKind.File);
    }

    private void HomeOpenWorkspaceDrawerClick(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent || homeWorkspaces.Count == 0) return;
        var selected = HomeContextStore.Selected(homeData, homeWorkspaces);
        try { Directory.CreateDirectory(selected.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        OpenFileDrawer();
        FileDrawer.ShowWorkspaceFolder(selected.Path, selected.Name);
    }

    // ---------------------------------------------------------------- permission popup

    private void HomePermissionClick(object sender, RoutedEventArgs e)
    {
        if (HomePermissionPopup.IsOpen)
        {
            HomePermissionPopup.IsOpen = false;
            return;
        }
        WorkspacePopup.IsOpen = false;
        SyncHomeContext();
        RefreshHomeContextUI();
        BuildHomePermissionItems();
        var showCoach = ActiveStudent && !service.Offline;
        HomeCoachAccessSection.Visibility = showCoach ? Visibility.Visible : Visibility.Collapsed;
        if (showCoach) HomeCoachAccessStatus.Text = $"当前学习档案权限：{PermissionLabel.Text}（{CoachAccessSummary(Access)}）";
        HomePermissionPopup.IsOpen = true;
    }

    private static string CoachAccessSummary(CoachAccess access) => access switch
    {
        CoachAccess.All => "自动发送资料并自动写入档案草案",
        CoachAccess.Send => "自动发送资料，写入前询问",
        CoachAccess.Write => "发送前询问，自动写入档案草案",
        _ => "发送与写入前分别询问",
    };

    private void BuildHomePermissionItems()
    {
        HomePermissionItemsPanel.Children.Clear();
        var current = HomePermission;
        var values = new[] { WorkspacePermission.Standard, WorkspacePermission.Workspace, WorkspacePermission.Full };
        foreach (var value in values)
        {
            var selected = value == current;
            var button = new Button
            {
                Style = (Style)FindResource("HomeRowButton"),
                Background = selected ? FreezeBrush(231, 245, 241) : Brushes.Transparent,
                Tag = value.ToString(),
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(10, 8, 10, 8),
            };
            AutomationProperties.SetAutomationId(button, $"HomePermissionItem_{value}");
            AutomationProperties.SetName(button, "权限 " + HomeContextRules.PermissionLabel(value));

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = HomeContextRules.PermissionLabel(value), FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Ink"),
            });
            stack.Children.Add(new TextBlock
            {
                Text = HomeContextRules.PermissionDetail(value), FontSize = 11, Foreground = (Brush)FindResource("Muted"),
                TextWrapping = TextWrapping.Wrap, LineHeight = 17, Margin = new Thickness(0, 3, 0, 0),
            });
            grid.Children.Add(stack);
            var check = new TextBlock
            {
                Text = "✓", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Teal"),
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                Visibility = selected ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(check, 1);
            grid.Children.Add(check);
            button.Content = grid;
            button.Click += HomePermissionSelectClick;
            HomePermissionItemsPanel.Children.Add(button);
        }
    }

    private void HomePermissionSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        homeData.Permission = HomeContextRules.ParsePermission(tag).ToString();
        SaveHomeContext();
        RefreshHomeContextUI();
        HomePermissionPopup.IsOpen = false;
        SetHomeStatus("权限已设为：" + HomePermissionLabelText(HomePermission));
    }

    private static string HomePermissionLabelText(WorkspacePermission value) => HomeContextRules.PermissionLabel(value);

    private void HomeCoachAccessClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var access = tag switch
        {
            "All" => CoachAccess.All,
            "Send" => CoachAccess.Send,
            _ => CoachAccess.Ask,
        };
        ClosePermissions();
        CancelSend();
        if (CoachEntry is { } entry)
        {
            entry.Access = access;
            entry.AutoWriteThisTurn &= access.HasFlag(CoachAccess.Write);
        }
        else newChatAccess = access;
        RenderPermission();
        HomePermissionPopup.IsOpen = false;
        SetHomeStatus("学习档案权限已更新：" + PermissionLabel.Text);
    }

    private void HomeSuggestionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prompt } && prompt.Trim().Length > 0)
        {
            // 3A: a suggestion never replaces an unsent draft; it becomes an explicit prefill choice.
            OfferPrefill(prompt);
            RefreshInput();
            Prompt.Focus();
        }
    }

    // ---------------------------------------------------------------- auto-save for Full permission

    private void MaybeSaveHomeWorkspaceResult(Entry entry, string answer)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(answer) || string.IsNullOrWhiteSpace(entry.Info.Id)) return;
            if (!Owns(entry) || entry.Owner != activeAccount) return;
            SyncHomeContext();
            if (HomePermission != WorkspacePermission.Full) return;
            if (!autoSavedHomeJobs.Add(entry.Info.Id)) return;
            if (autoSavedHomeJobs.Count > 1000) autoSavedHomeJobs.Clear();
            if (homeWorkspaces.Count == 0) return;

            var selected = HomeContextStore.Selected(homeData, homeWorkspaces);
            var outDir = Path.Combine(selected.Path, "AI 输出");
            Directory.CreateDirectory(outDir);
            var title = TeachingProject.SafeFileName(string.IsNullOrWhiteSpace(entry.Prompt) ? entry.Title : entry.Prompt)
                .Replace("\r", " ").Replace("\n", " ").Trim();
            if (title.Length == 0) title = "AI 回答";
            var shortId = entry.Info.Id.Length <= 6 ? entry.Info.Id : entry.Info.Id[..6];
            var fileName = $"{title}_{shortId}.md";
            var filePath = Path.Combine(outDir, fileName);
            var text = $"# {title}\n\n{answer.Trim()}\n";
            File.WriteAllText(filePath, text, new UTF8Encoding(false));
            SetHomeStatus("已自动保存到工作区：AI 输出/" + fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetHomeStatus("自动保存到工作区失败：" + ex.Message, true);
        }
    }
}
