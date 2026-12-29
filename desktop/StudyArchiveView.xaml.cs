using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>
/// Embedded 学习档案 view (lives inside the main window's content column): 学习方法论、学习者画像、
/// 周计划、进度、错题本与周报. Data comes from the workspace study-coach directory (GET /study/archive);
/// a weekly report is previewed in place and can be exported as Word from the report list.
/// </summary>
public partial class StudyArchiveView : UserControl
{
    private static readonly Brush InkBrush = Hex("#172F39");
    private static readonly Brush MutedBrush = Hex("#5B727B");
    private static readonly Brush TealBrush = Hex("#006C63");
    private static readonly Brush LineBrush = Hex("#DCE5E6");
    private static readonly Brush RowBrush = Hex("#F7FAFA");
    private static readonly Brush ChipBrush = Hex("#E4F2EF");
    private static readonly Brush NeutralBrush = Hex("#EEF1F2");
    private static readonly Brush AmberBrush = Hex("#FDF3DE");
    private static readonly Brush AmberInk = Hex("#8A5A00");
    private static readonly Brush WarnBrush = Hex("#B4432F");
    private static readonly Brush WarnSoft = Hex("#FBEDE8");
    private static readonly Brush ActiveTabBrush = Hex("#E3F2EF");

    private readonly Dictionary<string, Button> tabButtons = new();
    private string? owner;
    private string? archiveDir;
    private Backend? service;
    private bool Current => service is { IsStudent: true, AuthLost: false } && owner == service.Username;
    private CancellationTokenSource? closed;
    private StudyArchiveSnapshot? snapshot;
    private string activeTab = "profile";
    private int loadVersion;
    private bool busy;
    private bool exporting;

    /// <summary>Raised after the view has closed itself because its back button (返回今日学习) was clicked.</summary>
    public event Action? Back;
    /// <summary>第二轮第 9 阶段：快捷入口直达今日学习同一张个人成长地图（只切视图，不写记录）。</summary>
    public event Action? MapRequested;
    internal event Action<bool>? ReminderChanged;
    internal void SetReminder(bool enabled) => ReminderSwitch.IsChecked = enabled;
    /// <summary>Back target label: 返回今日学习 for online students, 返回对话 when 今日学习 is unavailable (offline).</summary>
    internal void SetBackLabel(string text)
    {
        CloseButton.Content = text;
        AutomationProperties.SetName(CloseButton, text);
    }
    private void ToggleReminder(object sender, RoutedEventArgs e)
    {
        if (Current) ReminderChanged?.Invoke(ReminderSwitch.IsChecked == true);
    }

    public StudyArchiveView()
    {
        InitializeComponent();
        SkillBody.Progressive = ProfileBody.Progressive = PlanBody.Progressive = ReportBody.Progressive = true;
        Motion.OnShow(LoadingPanel, ErrorPanel);
        Motion.ObserveText(ArchiveStatus, _ =>
        {
            if (ArchiveStatus.Text.Length > 0 && IsLoaded) Motion.Enter(ArchiveStatus, 3, Motion.Reveal);
        });
        tabButtons["skill"] = TabSkill;
        tabButtons["profile"] = TabProfile;
        tabButtons["plan"] = TabPlan;
        tabButtons["progress"] = TabProgress;
        tabButtons["mistakes"] = TabMistakes;
        tabButtons["reports"] = TabReports;
    }

    // ---------------------------------------------------------------- lifecycle

    /// <summary>Opens the archive: every open re-reads GET /study/archive and starts on the default tab.</summary>
    internal void Open(Backend backend, CancellationToken lifetime)
    {
        closed?.Cancel();
        closed?.Dispose();
        closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var version = ++loadVersion;
        service = backend;
        owner = backend.Username;
        archiveDir = Path.Combine(backend.AccountRoot, "workspaces", "student", "study-coach");
        snapshot = null;
        activeTab = "profile";
        busy = false;
        exporting = false;
        ProfileDetailsExpander.IsExpanded = false;
        SkillDetailsExpander.IsExpanded = false;
        HideReportPreview();
        ErrorPanel.Visibility = Visibility.Collapsed;
        SkillPage.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Visible;
        ArchiveStatus.Text = "";
        ArchiveErrorDetail.Text = "";
        _ = LoadAsync(initial: true, version);
    }

    /// <summary>Cancels any read/export in flight and resets the view; safe to call repeatedly.</summary>
    public void Close()
    {
        closed?.Cancel();
        closed?.Dispose();
        closed = null;
        loadVersion++;
        busy = false;
        exporting = false;
        service = null;
        owner = archiveDir = null;
        if (snapshot != null)
        {
            ProfileBody.Text = PlanBody.Text = ProgressSummary.Text = "";
            ProfileStableText.Text = ProfileStuckText.Text = ProfileNextText.Text = ProfileEvidenceText.Text = "";
            ProgressTasks.Items.Clear();
            MasteryList.Items.Clear();
            MistakeList.Items.Clear();
            ReportList.Items.Clear();
        }
        snapshot = null;
        activeTab = "profile";
        ProfileDetailsExpander.IsExpanded = false;
        SkillDetailsExpander.IsExpanded = false;
        HideReportPreview();
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        SkillPage.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        ArchiveErrorDetail.Text = "";
        ArchiveStatus.Text = "";
        foreach (var button in tabButtons.Values) button.IsEnabled = true;
        RefreshButton.IsEnabled = true;
    }

    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (busy || closed == null || service == null) return;
        await LoadAsync(initial: snapshot == null, loadVersion);
    }

    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (busy || closed == null || service == null) return;
        await LoadAsync(initial: snapshot == null, loadVersion);
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        Close();
        Back?.Invoke();
    }

    private void OpenMapClick(object sender, RoutedEventArgs e) => MapRequested?.Invoke();

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (!Current || archiveDir == null) return;
        try
        {
            Directory.CreateDirectory(archiveDir);
            DeliveryOpen.Reveal(archiveDir);
        }
        catch (Exception)
        {
            ArchiveStatus.Text = "无法打开档案文件夹，请手动前往：" + archiveDir;
        }
    }

    private async Task LoadAsync(bool initial, int version)
    {
        var cts = closed;
        var backend = service;
        if (busy || cts == null || backend == null || version != loadVersion || !Current) return;
        var token = cts.Token;
        busy = true;
        RefreshButton.IsEnabled = false;
        foreach (var button in tabButtons.Values) button.IsEnabled = false;
        LoadingPanel.Visibility = Visibility.Visible;
        ErrorPanel.Visibility = Visibility.Collapsed;
        SkillPage.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        try
        {
            var data = await backend.StudyArchive(token);
            if (version != loadVersion || token.IsCancellationRequested || !Current) return;
            snapshot = data ?? throw new ServiceError("学习档案返回为空。");
            renderedTabs.Clear();
            ShowTab(initial ? DefaultTab(snapshot) : activeTab);
            LoadingPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Collapsed;
            ContentScroll.Visibility = Visibility.Visible;
            ContentScroll.ScrollToVerticalOffset(0);
        }
        catch (OperationCanceledException)
        {
            if (version != loadVersion || token.IsCancellationRequested) return;
            ShowError(null);
            return;
        }
        catch (Exception ex)
        {
            if (version != loadVersion || token.IsCancellationRequested) return;
            ShowError(ex is ServiceError ? null : ex.Message);
            return;
        }
        finally
        {
            if (version == loadVersion)
            {
                busy = false;
                RefreshButton.IsEnabled = true;
                foreach (var button in tabButtons.Values) button.IsEnabled = true;
            }
        }
    }

    private void ShowError(string? detail)
    {
        HideReportPreview();
        LoadingPanel.Visibility = Visibility.Collapsed;
        SkillPage.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        ArchiveErrorDetail.Text = detail ?? "";
        ArchiveErrorDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        ArchiveStatus.Text = "";
    }

    // ---------------------------------------------------------------- report preview (in place)

    private void HideReportPreview()
    {
        ArchiveReportPreview.Visibility = Visibility.Collapsed;
        ReportTitle.Text = "";
        ReportBody.Text = "";
    }

    /// <summary>Shows the weekly report inside the archive view; never opens another window.</summary>
    private void ViewReport(StudyReport report)
    {
        if (!Current || snapshot?.Reports?.Any(item => ReferenceEquals(item, report)) != true) return;
        var week = report.Week ?? "";
        if (week.Length == 0) return;
        SkillPage.Visibility = Visibility.Collapsed;
        ProfilePage.Visibility = Visibility.Collapsed;
        PlanPage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Collapsed;
        MistakesPage.Visibility = Visibility.Collapsed;
        ReportsPage.Visibility = Visibility.Collapsed;
        ReportTitle.Text = "周报 · " + week;
        ReportBody.Text = report.Markdown ?? "";
        ArchiveReportPreview.Visibility = Visibility.Visible;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;
        ContentScroll.ScrollToVerticalOffset(0);
    }

    private void ReportBackClick(object sender, RoutedEventArgs e)
    {
        if (snapshot == null) return;
        HideReportPreview();
        ShowTab(activeTab);
        ContentScroll.ScrollToVerticalOffset(0);
    }

    private async void ExportProgressClick(object sender, RoutedEventArgs e)
    {
        if (snapshot?.Progress is { } progress)
            await ExportAsync("progress", "progress.xlsx", "Excel", ExportProgress, () => StudyOffice.Progress(progress));
    }

    private async Task ExportAsync(string folder, string name, string format, Button button, Func<byte[]> build)
    {
        if (busy || exporting || closed == null || archiveDir == null || !Current || !button.IsVisible) return;
        var version = loadVersion;
        var token = closed.Token;
        var dir = Path.Combine(archiveDir, folder);
        var path = Path.Combine(dir, name);
        var replace = File.Exists(path);
        if (replace && MessageBox.Show(Window.GetWindow(this), $"要替换已有的 {name} 吗？", "确认覆盖",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (version != loadVersion || token.IsCancellationRequested || !Current) return;
        exporting = true;
        RefreshButton.IsEnabled = false;
        button.IsEnabled = false;
        ArchiveStatus.Text = $"正在导出 {format}…";
        try
        {
            var bytes = await Task.Run(build, token);
            if (version != loadVersion || token.IsCancellationRequested || !Current) return;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token);
                if (version != loadVersion || token.IsCancellationRequested || !Current) return;
                File.Move(temp, path, replace);
            }
            finally { File.Delete(temp); }
            ArchiveStatus.Text = $"已导出 {format}：{folder}/{name}";
        }
        catch (Exception)
        {
            if (version == loadVersion && !token.IsCancellationRequested) ArchiveStatus.Text = $"导出 {format} 失败，请检查本机文件夹或关闭占用文件。";
        }
        finally
        {
            if (version == loadVersion)
            {
                exporting = false;
                RefreshButton.IsEnabled = true;
                if (!token.IsCancellationRequested) button.IsEnabled = true;
            }
        }
    }

    // ---------------------------------------------------------------- tabs

    private static string DefaultTab(StudyArchiveSnapshot data)
    {
        if (data.Reports is { Count: > 0 }) return "reports";
        if (!string.IsNullOrWhiteSpace(data.Plan)) return "plan";
        return "profile";
    }

    private void TabClick(object sender, RoutedEventArgs e)
    {
        if (busy || snapshot == null) return;
        if (sender is Button { Tag: string key } && tabButtons.ContainsKey(key)) ShowTab(key);
    }

    private void ShowTab(string key)
    {
        if (!tabButtons.ContainsKey(key)) key = "profile";
        var previous = activeTab;
        HideReportPreview();
        activeTab = key;
        if (snapshot != null && renderedTabs.Add(key)) RenderTab(key, snapshot);
        SkillPage.Visibility = key == "skill" ? Visibility.Visible : Visibility.Collapsed;
        if (key == "skill") SkillBody.ScrollToHome();
        ProfilePage.Visibility = key == "profile" ? Visibility.Visible : Visibility.Collapsed;
        PlanPage.Visibility = key == "plan" ? Visibility.Visible : Visibility.Collapsed;
        ProgressPage.Visibility = key == "progress" ? Visibility.Visible : Visibility.Collapsed;
        MistakesPage.Visibility = key == "mistakes" ? Visibility.Visible : Visibility.Collapsed;
        ReportsPage.Visibility = key == "reports" ? Visibility.Visible : Visibility.Collapsed;
        FrameworkElement? page = key switch
        {
            "skill" => SkillPage,
            "profile" => ProfilePage,
            "plan" => PlanPage,
            "progress" => ProgressPage,
            "mistakes" => MistakesPage,
            "reports" => ReportsPage,
            _ => null
        };
        foreach (var pair in tabButtons)
        {
            var active = pair.Key == key;
            pair.Value.Background = active ? ActiveTabBrush : Brushes.Transparent;
            pair.Value.Foreground = active ? TealBrush : InkBrush;
            pair.Value.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        ContentScroll.ScrollToVerticalOffset(0);
        ContentScroll.ScrollToHorizontalOffset(0);
        if (IsLoaded && previous != key && page != null) Motion.Enter(page, 8, Motion.Page);
    }

    // ---------------------------------------------------------------- render

    // Build only visited tabs, once per snapshot. Refresh invalidates every tab.
    private readonly HashSet<string> renderedTabs = [];

    private void RenderTab(string key, StudyArchiveSnapshot data)
    {
        switch (key)
        {
            case "skill": SkillBody.Text = data.Skill?.Markdown ?? ""; break;
            case "profile": RenderProfile(data.Profile); break;
            case "plan": RenderText(PlanBody, PlanEmpty, data.Plan); break;
            case "progress": RenderProgress(data.Progress); break;
            case "mistakes": RenderMistakes(data.Mistakes); break;
            case "reports": RenderReports(data.Reports); break;
        }

        static void RenderText(MarkdownView body, TextBlock empty, string? text)
        {
            var missing = string.IsNullOrWhiteSpace(text);
            body.Text = text ?? "";
            body.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
            empty.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 默认只展示「哪里稳 / 哪里卡 / 下一步 / 依据」四段通俗摘要；原始 Markdown 收进可展开的详细依据，
    /// 不再在打开画像时整段展示术语和内部结构。摘要由本地规则从同一份已确认画像推导。
    /// </summary>
    private void RenderProfile(string? text)
    {
        var missing = string.IsNullOrWhiteSpace(text);
        ProfileSummaryPanel.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
        ProfileDetailsExpander.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
        ProfileEmpty.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        ProfileBody.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
        ProfileBody.Text = text ?? "";
        if (missing)
        {
            ProfileStableText.Text = ProfileStuckText.Text = ProfileNextText.Text = ProfileEvidenceText.Text = "";
            ProfileDetailsExpander.IsExpanded = false;
            return;
        }
        var brief = StudyBrief.SummarizeProfile(text);
        ProfileStableText.Text = brief.Stable;
        ProfileStuckText.Text = brief.Stuck;
        ProfileNextText.Text = brief.NextStep;
        ProfileEvidenceText.Text = brief.Evidence;
    }

    private void RenderProgress(StudyProgress? progress)
    {
        var tasks = progress?.Tasks ?? new List<StudyTask>();
        var mastery = progress?.Mastery ?? new Dictionary<string, double>();
        var streak = progress?.Streak ?? 0;
        var week = progress?.Week ?? "";
        var hasProgress = streak > 0 || tasks.Count > 0 || mastery.Count > 0 || week.Length > 0;
        ExportProgress.IsEnabled = hasProgress;

        ProgressBody.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        ProgressSummary.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        ProgressEmpty.Visibility = hasProgress ? Visibility.Collapsed : Visibility.Visible;
        ProgressTasks.Items.Clear();
        MasteryList.Items.Clear();
        if (!hasProgress) return;

        var parts = new List<string>();
        if (week.Length > 0) parts.Add("本周 " + week);
        parts.Add("连续学习 " + streak + " 天");
        if (tasks.Count > 0) parts.Add("本周任务 " + tasks.Count + " 项（已完成 " + tasks.Count(t => t.Status == "done") + " 项）");
        ProgressSummary.Text = string.Join("  ·  ", parts);

        if (tasks.Count == 0)
        {
            ProgressTasks.Items.Add(Txt("本周还没有任务记录。", 12.5, MutedBrush));
        }
        else
        {
            foreach (var task in tasks) ProgressTasks.Items.Add(TaskRow(task));
        }

        if (mastery.Count == 0)
        {
            MasteryList.Items.Add(Txt("还没有掌握度记录。", 12.5, MutedBrush, margin: new Thickness(0, 2, 0, 0)));
        }
        else
        {
            foreach (var pair in mastery.OrderByDescending(p => p.Value)) MasteryList.Items.Add(MasteryRow(pair.Key, pair.Value));
        }
    }

    private void RenderMistakes(List<StudyMistake>? mistakes)
    {
        var items = mistakes ?? new List<StudyMistake>();
        MistakeList.Items.Clear();
        MistakesEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MistakesSummary.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        MistakesSummary.Text = items.Count == 0 ? "" : "共 " + items.Count + " 道错题 · 按下次复习日期安排重做";
        foreach (var mistake in items) MistakeList.Items.Add(MistakeCard(mistake));
    }

    private void RenderReports(List<StudyReport>? reports)
    {
        var items = (reports ?? new List<StudyReport>())
            .Where(r => !string.IsNullOrWhiteSpace(r.Week))
            .OrderByDescending(r => r.Week, StringComparer.Ordinal)
            .ToList();
        ReportList.Items.Clear();
        ReportsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var report in items) ReportList.Items.Add(ReportRow(report));
    }

    // ---------------------------------------------------------------- rows

    private static Border TaskRow(StudyTask task)
    {
        var row = RowBorder();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });

        var date = Txt(task.Date ?? "", 12, MutedBrush);
        Grid.SetColumn(date, 0);
        grid.Children.Add(date);

        var topic = Txt(task.Topic ?? "", 13.5, InkBrush, semibold: true, wrap: true, margin: new Thickness(0, 0, 8, 0));
        Grid.SetColumn(topic, 1);
        grid.Children.Add(topic);

        var status = StatusChip(task.Status ?? "");
        Grid.SetColumn(status, 2);
        grid.Children.Add(status);

        var scored = task.Score is not null;
        var score = Txt(task.Score is { } value ? value.ToString("0.#") + " 分" : "—", 12.5, scored ? TealBrush : MutedBrush, semibold: scored);
        score.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(score, 3);
        grid.Children.Add(score);

        row.Child = grid;
        return row;
    }

    private static Border StatusChip(string status)
    {
        var (label, background, foreground) = status switch
        {
            "done" => ("已完成", ChipBrush, TealBrush),
            "doing" => ("进行中", AmberBrush, AmberInk),
            "skipped" => ("跳过", NeutralBrush, MutedBrush),
            _ => ("待办", NeutralBrush, MutedBrush),
        };
        return Chip(label, background, foreground, new Thickness(0, 0, 2, 0));
    }

    private static Border MasteryRow(string topic, double value)
    {
        var clamped = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(Txt(topic, 13, InkBrush, margin: new Thickness(0, 0, 8, 0)));
        stack.Children.Add(Txt((clamped * 100).ToString("0") + "%", 13, TealBrush, semibold: true));
        return new Border
        {
            Background = ChipBrush,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 5, 12, 6),
            Margin = new Thickness(0, 0, 8, 8),
            Child = stack,
        };
    }

    private static Border MistakeCard(StudyMistake mistake)
    {
        var card = RowBorder();
        var stack = new StackPanel();

        var head = new WrapPanel();
        head.Children.Add(Chip("错题 " + (mistake.Id ?? ""), ChipBrush, TealBrush, new Thickness(0, 0, 6, 4)));
        head.Children.Add(Chip(mistake.Topic ?? "", NeutralBrush, InkBrush, new Thickness(0, 0, 6, 4)));
        var errorType = mistake.ErrorType?.Trim() ?? "";
        if (errorType.Length > 0)
            head.Children.Add(Chip("错因：" + errorType, WarnSoft, WarnBrush, new Thickness(0, 0, 6, 4)));
        else
            head.Children.Add(Chip("待复盘", WarnSoft, WarnBrush, new Thickness(0, 0, 6, 4)));
        var source = mistake.Source?.Trim() ?? "";
        if (source.Length > 0) head.Children.Add(Chip("来源：" + source, NeutralBrush, MutedBrush, new Thickness(0, 0, 6, 4)));
        head.Children.Add(Chip(mistake.Date ?? "", NeutralBrush, MutedBrush, new Thickness(0, 0, 0, 4)));
        stack.Children.Add(head);

        var question = mistake.Question?.Trim() ?? "";
        var analysis = mistake.Analysis?.Trim() ?? "";
        // Grading reports each wrong item as one analysed passage: the backend uses that passage
        // as both the question (for reminders) and the analysis. Long passages keep the full text
        // in Analysis while Question holds its first 500 characters, so compare that prefix too.
        var combined = analysis.Length > 0 &&
            (question.Length == 0 || analysis == question ||
             (question.Length == 500 && analysis.StartsWith(question, StringComparison.Ordinal)));
        if (combined)
        {
            AddWrapped(stack, "错题与解析：", analysis, 2);
        }
        else
        {
            if (question.Length > 0) AddWrapped(stack, "题目：", question, 2);
            if (analysis.Length > 0) AddWrapped(stack, "AI 解析：", analysis, 4);
        }
        var myAnswer = mistake.MyAnswer?.Trim() ?? "";
        var correctAnswer = mistake.CorrectAnswer?.Trim() ?? "";
        if (myAnswer.Length > 0) AddWrapped(stack, "我的作答：", mistake.MyAnswer ?? "", 4);
        if (correctAnswer.Length > 0) AddWrapped(stack, "正确答案：", mistake.CorrectAnswer ?? "", 4);
        AddWrapped(stack, "复习安排：", "第 " + mistake.Stage + " 阶段 · 下次复习 " + (mistake.NextReview ?? ""), 4);

        card.Child = stack;
        return card;
    }

    private Border ReportRow(StudyReport report)
    {
        var week = report.Week ?? "";
        var card = RowBorder();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Txt(week + " 学习周报", 14.5, InkBrush, semibold: true));
        left.Children.Add(Txt("周次 " + week + " · Markdown 周报 · reports/" + week + ".md", 12, MutedBrush, margin: new Thickness(0, 4, 0, 0)));
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };

        var view = new Button { Content = "查看", Style = (Style)FindResource("PrimaryCompact"), Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(view, "查看周报：" + week);
        AutomationProperties.SetAutomationId(view, "ArchiveReportView_" + week);
        view.Click += (_, _) => ViewReport(report);
        actions.Children.Add(view);

        var export = new Button { Content = "导出 Word", Style = (Style)FindResource("SecondaryCompact") };
        AutomationProperties.SetName(export, "导出 Word：" + week);
        AutomationProperties.SetAutomationId(export, "ArchiveReportExport_" + week);
        export.Click += async (_, _) => await ExportAsync("reports", week + ".docx", "Word", export,
            () => WorksheetDocx.BuildReport(week, report.Markdown));
        actions.Children.Add(export);
        var ppt = new Button { Content = "导出 PPT", Style = (Style)FindResource("SecondaryCompact"), Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetAutomationId(ppt, "ArchiveReportSlides_" + week);
        ppt.Click += async (_, _) => await ExportAsync("reports", week + ".pptx", "PPT", ppt, () => StudyOffice.Slides(report));
        actions.Children.Add(ppt);

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    // ---------------------------------------------------------------- small helpers

    private static Brush Hex(string value) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));

    private static TextBlock Txt(string text, double size, Brush brush, bool wrap = false, bool semibold = false, Thickness? margin = null)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = brush,
            FontWeight = semibold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Margin = margin ?? new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Border Chip(string text, Brush background, Brush foreground, Thickness? margin = null)
    {
        return new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 3),
            Margin = margin ?? new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = foreground, FontWeight = FontWeights.SemiBold },
        };
    }

    private static Border RowBorder() => new()
    {
        Background = RowBrush,
        BorderBrush = LineBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(12, 9, 12, 10),
        Margin = new Thickness(0, 0, 0, 7),
    };

    private static void AddWrapped(StackPanel stack, string label, string value, double top)
    {
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, top, 0, 0),
            LineHeight = 21,
        };
        block.Inlines.Add(new Run(label) { Foreground = MutedBrush, FontSize = 12 });
        block.Inlines.Add(new Run(value) { Foreground = InkBrush, FontSize = 13 });
        stack.Children.Add(block);
    }
}
