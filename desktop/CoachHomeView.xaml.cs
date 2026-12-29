using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// 学生端「今日学习」视图（主窗口内容区，内嵌 UserControl）：
/// 今日任务、智能复习队列、错题变式训练、知识图谱与前置追溯、掌握度历史、遗忘风险与阶段复测。
/// 数据来自 /coach/*；引导式学习在本视图内逐项推进，不打断主窗口的自由对话入口。
/// </summary>
public partial class CoachHomeView : UserControl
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
    private static readonly Brush GreenBrush = Hex("#1F6B45");
    private static readonly Brush GreenSoft = Hex("#E8F5EE");
    private static readonly Brush ActiveTabBrush = Hex("#E3F2EF");

    private readonly Dictionary<string, Button> tabButtons = new();
    private Backend? service;
    private string? owner;
    private CancellationTokenSource? closed;
    private CancellationTokenSource? sessionCts;
    private string activeTab = "today";
    private string? modelId;
    private string effort = "none";
    private int loadVersion;
    private bool busy;
    private bool sessionRevealPending;
    private bool suppressSessionReveal;

    private CoachHome? home;
    private CoachQueue? queue;
    private CoachGraph? graph;
    private CoachHistory? history;
    private CoachForgetting? forgetting;
    private CoachRetestList? retests;
    private string graphFocus = "";
    private string graphSubject = "";

    // 会话状态：Guided = 今日任务逐项推进；SingleReview / Variant / Retest = 独立入口。
    private enum SessionFlow { None, Guided, SingleReview, Variant, Retest }
    private SessionFlow flow = SessionFlow.None;
    private List<CoachTask> guidedTasks = new();
    private int guidedIndex;
    private bool guidedDiagnostic;
    private bool guidedForget;
    private bool reviewRevealed;
    private List<CoachQueueItem> reviewCards = new();
    private int reviewCardIndex;
    private CoachVariantSession? variantSession;
    private int variantIndex;
    private readonly Dictionary<string, (string Answer, string SelfRating)> variantAnswers = new();
    private Round2VariantPreview? variantPreview;
    private Round2DependencyChoices? variantChoices;
    private Round2DependencyOption? variantOption;
    private (string? MistakeId, string? Knowledge, string? Topic, string? ErrorType) variantSource;
    private string variantTaskId = "";
    private string variantWaiterId = "";
    private bool variantBusy;
    private bool variantCancelRequested;
    private TextBlock? variantRunningText;
    // 变式任务一经用户确认就开始/消费授权，离开页面只停靠不取消；完成或失败后保留结果供返回恢复。
    private bool variantGenerationActive;
    private bool variantPreserve;

    internal Round2VariantPreview? VariantPreview => variantPreview;
    internal Round2DependencyChoices? VariantChoices => variantChoices;
    internal string VariantPhase { get; private set; } = "";
    internal string VariantTaskId => variantTaskId;
    internal string VariantWaiterId => variantWaiterId;
    internal bool IsGenerating => variantGenerationActive;
    internal string GeneratingLabel => "错题变式训练";
    private CoachRetestSession? retestSession;
    private int retestIndex;
    private readonly Dictionary<string, (string Answer, string SelfRating)> retestAnswers = new();
    private CoachDailySession? dailySession;
    private int dailyIndex;
    private readonly Dictionary<string, (string Answer, string SelfRating)> dailyAnswers = new();

    // 当前题目的输入控件（切题或提交时读取）。
    private TextBox? answerBox;
    private List<RadioButton>? choiceButtons;
    private string pendingSelfRating = "";
    private StackPanel? selfReferencePanel;

    private bool Current => service is { IsStudent: true, AuthLost: false } && owner == service.Username;
    private CancellationToken Token => sessionCts?.Token ?? closed?.Token ?? CancellationToken.None;

    /// <summary>进入学习教练（主窗口切到学习教练对话；今日学习是主页，学习教练不是主页）。</summary>
    public event Action? Back;
    /// <summary>请求主窗口切到学习教练对话并填入问题（空串表示只打开对话）。</summary>
    public event Action<string>? AskRequested;
    /// <summary>今日计划 / 掌握度发生变化，主窗口可据此刷新侧栏与欢迎区摘要。</summary>
    public event Action? Changed;
    /// <summary>后台任务开始/结束或可取消状态变化，主窗口据此更新托盘提示与退出确认。</summary>
    internal event Action? BackgroundChanged;
    /// <summary>后台变式任务到达终态时通知主窗口轻提示；主动取消不触发。</summary>
    internal event Action<string, string, bool, string, string>? TaskCompleted;

    public CoachHomeView()
    {
        InitializeComponent();
        tabButtons["today"] = TabToday;
        tabButtons["queue"] = TabQueue;
        tabButtons["graph"] = TabGraph;
        tabButtons["mastery"] = TabMastery;
        tabButtons["risk"] = TabRisk;
        tabButtons["retest"] = TabRetest;
    }

    // ---------------------------------------------------------------- lifecycle

    internal void Open(Backend backend, CancellationToken lifetime, string tab = "today",
        string? modelId = null, string? effort = null)
    {
        if (variantPreserve && (variantGenerationActive || variantTaskId.Length > 0 || variantWaiterId.Length > 0 ||
            VariantPhase is "running" or "question" or "error" or "cancelled" or "waiting"))
        {
            // 返回时恢复原任务/结果，不重新发起请求，也不重置本页已渲染的状态。
            service = backend;
            owner = backend.Username;
            this.modelId = modelId;
            this.effort = string.IsNullOrWhiteSpace(effort) ? "none" : effort;
            return;
        }
        closed?.Cancel();
        closed?.Dispose();
        closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        sessionCts = null;
        var version = ++loadVersion;
        service = backend;
        owner = backend.Username;
        this.modelId = modelId;
        this.effort = string.IsNullOrWhiteSpace(effort) ? "none" : effort;
        activeTab = NormalizeTab(tab);
        home = null;
        queue = null;
        graph = null;
        history = null;
        forgetting = null;
        retests = null;
        graphFocus = "";
        graphSubject = "";
        busy = false;
        ResetEvidenceState();
        ResetGrowthState();
        ResetSession();
        HideSession();
        ShowLoadingState();
        CoachStatus.Text = "";
        _ = LoadAsync(version, initial: true);
    }

    /// <summary>Updates the AI model used by this page without reloading it.</summary>
    internal void UpdateModel(string? modelId, string? effort)
    {
        this.modelId = modelId;
        this.effort = string.IsNullOrWhiteSpace(effort) ? "none" : effort;
    }

    public void Close(bool force = false)
    {
        if (!force && (variantGenerationActive || variantPreserve))
        {
            // 停靠：轮询/等待仍使用原会话令牌继续；主窗口仅隐藏本页。
            variantPreserve = true;
            return;
        }
        closed?.Cancel();
        closed?.Dispose();
        closed = null;
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        sessionCts = null;
        loadVersion++;
        AbandonVariantRun();
        variantGenerationActive = false;
        variantPreserve = false;
        service = null;
        owner = null;
        busy = false;
        ResetEvidenceState();
        ResetGrowthState();
        home = null;
        queue = null;
        graph = null;
        history = null;
        forgetting = null;
        retests = null;
        ResetSession();
        HideSession();
        TodayTaskList.Children.Clear();
        QueueList.Children.Clear();
        GraphSubjects.Children.Clear();
        GraphSubjectInfo.Text = "";
        GraphSubjectInfo.Visibility = Visibility.Collapsed;
        GraphList.Children.Clear();
        GraphDetail.Children.Clear();
        MasteryList.Children.Clear();
        RiskList.Children.Clear();
        RetestHistory.Children.Clear();
        SessionBody.Children.Clear();
    }

    private static string NormalizeTab(string? tab) => tab switch
    {
        "queue" or "graph" or "mastery" or "risk" or "retest" => tab,
        _ => "today",
    };

    private async Task LoadAsync(int version, bool initial = false)
    {
        if (service is not { } backend || !Current) return;
        var ct = closed?.Token ?? CancellationToken.None;
        if (initial) ShowLoadingState();
        CoachStatus.Text = "正在更新学习计划…";
        try
        {
            var homeTask = backend.CoachHome(ct);
            var queueTask = backend.CoachQueue(ct);
            var graphTask = backend.CoachGraph(graphFocus.Length > 0 ? graphFocus : null,
                graphSubject.Length > 0 ? graphSubject : null, ct);
            var historyTask = backend.CoachHistory(ct);
            var riskTask = backend.CoachForgetting(ct);
            var retestTask = backend.CoachRetests(ct);
            await Task.WhenAll(homeTask, queueTask, graphTask, historyTask, riskTask, retestTask);
            if (version != loadVersion || !Current || ct.IsCancellationRequested) return;
            home = homeTask.Result;
            queue = queueTask.Result;
            graph = graphTask.Result;
            history = historyTask.Result;
            forgetting = riskTask.Result;
            retests = retestTask.Result;
            RevealContent();
            _ = LoadEvidenceAsync(version);
            _ = LoadGrowthAsync(version);
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired)
        {
            if (version == loadVersion && Current) ShowError("登录已失效，请重新登录。");
        }
        catch (Exception ex)
        {
            if (version == loadVersion && Current) ShowError(ex is ServiceError ? ex.Message : "无法读取学习计划，请检查本地数据。");
        }
    }

    private void RevealContent()
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;
        RenderAll();
        Motion.Enter(ContentScroll, 7, Motion.Page);
    }

    private void ShowLoadingState()
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        LoadingPanel.Visibility = Visibility.Visible;
        Motion.Enter(LoadingPanel, 4, Motion.Reveal);
    }

    private void ShowError(string message)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorText.Text = message;
        CoachStatus.Text = "读取失败";
        Motion.Enter(ErrorPanel, 5, Motion.Reveal);
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => Reload();

    private void RetryClick(object sender, RoutedEventArgs e) => Reload();

    private void Reload()
    {
        if (!Current || closed == null) return;
        _ = LoadAsync(++loadVersion, initial: true);
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        if (variantGenerationActive)
        {
            variantPreserve = true;
        }
        else
        {
            Close(force: true);
        }
        Back?.Invoke();
    }

    // ---------------------------------------------------------------- tabs & rendering

    private void TabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab } || !Current) return;
        if (variantGenerationActive)
        {
            SessionStatus.Text = "变式题仍在后台生成，完成后会自动显示；如需停止请点「取消本次生成」。";
            return;
        }
        var hadSession = SessionPanel.Visibility == Visibility.Visible;
        ExitSessionInternal(reload: false);
        var next = NormalizeTab(tab);
        var animate = next != activeTab || hadSession;
        activeTab = next;
        ShowActiveTab(animate);
        RenderActive();
    }

    private FrameworkElement ActivePage() => activeTab switch
    {
        "queue" => QueuePage,
        "graph" => GraphPage,
        "mastery" => MasteryPage,
        "risk" => RiskPage,
        "retest" => RetestPage,
        _ => TodayPage,
    };

    private void ShowActiveTab(bool animate = false)
    {
        TodayPage.Visibility = activeTab == "today" ? Visibility.Visible : Visibility.Collapsed;
        QueuePage.Visibility = activeTab == "queue" ? Visibility.Visible : Visibility.Collapsed;
        GraphPage.Visibility = activeTab == "graph" ? Visibility.Visible : Visibility.Collapsed;
        MasteryPage.Visibility = activeTab == "mastery" ? Visibility.Visible : Visibility.Collapsed;
        RiskPage.Visibility = activeTab == "risk" ? Visibility.Visible : Visibility.Collapsed;
        RetestPage.Visibility = activeTab == "retest" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, button) in tabButtons)
        {
            var active = key == activeTab;
            button.Background = active ? ActiveTabBrush : Brushes.Transparent;
            button.Foreground = active ? TealBrush : InkBrush;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        if (animate) Motion.Enter(ActivePage(), 8, Motion.Page);
    }

    private void RenderAll()
    {
        ShowActiveTab();
        RenderToday();
        RenderQueue();
        RenderGraph();
        RenderGrowth();
        RenderMastery();
        RenderRisk();
        RenderRetest();
        RenderActive();
    }

    private void RenderActive()
    {
        if (home == null) return;
        CoachStatus.Text = BuildStatusText();
    }

    private string BuildStatusText()
    {
        if (home == null) return "";
        var parts = new List<string>
        {
            $"今日 {home.Done}/{home.Total} 项已完成",
            $"到期复习 {home.DueCount}",
            $"薄弱知识点 {home.WeakCount}",
        };
        if (home.Streak > 0) parts.Add($"连续学习 {home.Streak} 天");
        if (home.RetestDue) parts.Add("阶段复测已到期");
        if (home.RetestPending) parts.Add("有未完成的复测");
        return string.Join(" · ", parts);
    }

    private void RenderToday()
    {
        if (home == null) return;
        TodayHeadline.Text = !home.AllDone && home.RemainingMinutes > 0
            ? $"{home.Greeting}，今天还有 {home.RemainingMinutes} 分钟的学习任务。"
            : home.Headline;
        var percent = home.Total > 0 ? (int)Math.Round(home.Done * 100.0 / home.Total) : 0;
        Motion.Move(TodayProgress, RangeBase.ValueProperty, percent, Motion.Page);
        TodayProgressText.Text = $"{percent}%";
        TodayInsight.Text = home.Insight;
        var stats = new List<string>
        {
            $"到期复习 {home.DueCount} 道",
            $"薄弱知识点 {home.WeakCount} 个",
            $"错题本 {home.MistakeCount} 道",
        };
        if (home.Streak > 0) stats.Add($"连续学习 {home.Streak} 天");
        if (home.RetestPending)
            stats.Add($"有未完成的复测（{home.PendingRetestDate} 开始）");
        else if (home.NextRetest.Length > 0)
            stats.Add(home.RetestDue ? "阶段复测已到期" : $"下次复测 {home.NextRetest}");
        TodayStats.Text = string.Join(" · ", stats);

        TodayTaskList.Children.Clear();
        var nextId = home.Tasks.FirstOrDefault(t => !t.Done)?.Id;
        if (home.Tasks.Length == 0)
        {
            TodayTaskList.Children.Add(Txt("今天没有安排任务，可以直接向学习教练提问。", 13, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 8)));
        }
        foreach (var task in home.Tasks)
        {
            TodayTaskList.Children.Add(TaskRow(task, task.Id == nextId && !task.Done));
        }
        StartButton.Content = home.AllDone ? "再复习一轮" : home.Done > 0 ? "继续学习" : "开始今日学习";
        AutomationProperties.SetName(StartButton, (string)StartButton.Content);
        StartButton.IsEnabled = home.Tasks.Length > 0;
        RenderTodayFocus();
        RenderTodayTrend();
    }

    private Button TaskRow(CoachTask task, bool isNext)
    {
        var row = new Button
        {
            Style = (Style)FindResource("CoachTaskRow"),
            ToolTip = string.IsNullOrWhiteSpace(task.Detail) ? KindLabel(task.Kind) : $"{KindLabel(task.Kind)} · {task.Detail}",
            Tag = task.Id,
        };
        AutomationProperties.SetAutomationId(row, "CoachTask_" + task.Id);
        AutomationProperties.SetName(row, $"{task.Title}，{task.Minutes} 分钟{(task.Done ? "，已完成" : "")}");
        row.Click += (_, _) => _ = StartGuidedAsync(task.Id);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var glyph = Txt(task.Done ? "✓" : isNext ? "▶" : "○", 12.5,
            task.Done ? GreenBrush : isNext ? TealBrush : MutedBrush, semibold: true,
            margin: new Thickness(2, 0, 12, 0));
        glyph.MinWidth = 16;
        grid.Children.Add(glyph);

        var title = Txt(task.Title, 13.5, task.Done ? MutedBrush : InkBrush, semibold: isNext);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var minutes = Txt($"{task.Minutes} 分钟", 12.5, task.Done ? MutedBrush : InkBrush,
            margin: new Thickness(16, 0, 2, 0));
        Grid.SetColumn(minutes, 2);
        grid.Children.Add(minutes);

        row.Content = grid;
        return row;
    }

    private void RenderTodayFocus()
    {
        TodayFocusList.Children.Clear();
        var names = new List<string>();
        void AddName(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name) && names.Count < 2) names.Add(name);
        }
        foreach (var task in home?.Tasks ?? Array.Empty<CoachTask>())
        {
            if (task.Kind is "variant" or "learn") AddName(task.Knowledge);
        }
        foreach (var item in forgetting?.Items ?? Array.Empty<CoachRiskItem>()) AddName(item.Knowledge);
        foreach (var series in history?.Series ?? Array.Empty<CoachHistorySeries>()) AddName(series.Knowledge);

        if (names.Count == 0)
        {
            TodayFocusList.Children.Add(Txt("暂无薄弱知识点，继续保持。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            return;
        }
        foreach (var name in names)
        {
            var box = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            box.Children.Add(Txt(name, 13, InkBrush, semibold: true));
            var mastery = history?.Series.FirstOrDefault(s => s.Knowledge == name)?.Current;
            if (mastery.HasValue)
            {
                box.Children.Add(MiniBar(mastery.Value));
            }
            else
            {
                box.Children.Add(Txt("尚未评估掌握度", 11.5, MutedBrush, margin: new Thickness(0, 4, 0, 0)));
            }
            TodayFocusList.Children.Add(box);
        }
    }

    private void RenderTodayTrend()
    {
        TodayTrendList.Children.Clear();
        var seriesList = (history?.Series ?? Array.Empty<CoachHistorySeries>())
            .Where(s => s.Points is { Length: > 0 })
            .OrderByDescending(s => s.Points[^1].At, StringComparer.Ordinal)
            .Take(2)
            .ToList();
        if (seriesList.Count == 0)
        {
            TodayTrendList.Children.Add(Txt("完成练习后这里会出现趋势。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            return;
        }
        foreach (var series in seriesList)
        {
            var box = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            box.Children.Add(Txt($"{series.Knowledge} · {Math.Round(series.Current * 100)}%", 12.5, InkBrush));
            var points = series.Points.TakeLast(7).ToArray();
            var bars = new Grid { Height = 22, Margin = new Thickness(0, 4, 0, 0) };
            for (var i = 0; i < 7; i++)
                bars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < points.Length; i++)
            {
                var height = Math.Max(3, Math.Clamp(points[i].Value, 0, 1) * 22);
                var bar = new Border
                {
                    Background = TealBrush,
                    Height = height,
                    Opacity = i == points.Length - 1 ? 1.0 : 0.55,
                    CornerRadius = new CornerRadius(1.5),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 3, 0),
                };
                Grid.SetColumn(bar, i);
                bars.Children.Add(bar);
            }
            box.Children.Add(bars);
            TodayTrendList.Children.Add(box);
        }
    }

    private static ProgressBar MiniBar(double value) => new()
    {
        Height = 5,
        Minimum = 0,
        Maximum = 1,
        Value = Math.Clamp(value, 0, 1),
        BorderThickness = new Thickness(0),
        Background = Hex("#E8F1EF"),
        Foreground = TealBrush,
        Margin = new Thickness(0, 5, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static string KindLabel(string kind) => kind switch
    {
        "review" => "错题复习",
        "forget" => "遗忘复习",
        "variant" => "变式训练",
        "learn" => "学习新知",
        "recall" => "回忆测试",
        "diagnostic" => "入门诊断",
        _ => "任务",
    };

    private void RenderQueue()
    {
        if (queue == null) return;
        var counts = queue.Counts;
        QueueSummary.Text = counts.Total == 0
            ? "暂时没有需要复习的内容。"
            : $"共 {counts.Total} 项 · 今日到期 {counts.Due} 项 · 错题 {counts.Mistakes} 道 · 知识点 {counts.Knowledge} 个 · 高遗忘风险 {counts.HighRisk} 项";
        QueueList.Children.Clear();
        if (queue.Items.Length == 0)
        {
            QueueList.Children.Add(Txt("完成一次练习诊断或作业点评后，错题和薄弱知识点会自动进入复习队列。", 13, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
            return;
        }
        foreach (var item in queue.Items)
        {
            QueueList.Children.Add(QueueCard(item));
        }
    }

    private Border QueueCard(CoachQueueItem item)
    {
        var card = RowCard();
        var stack = new StackPanel();

        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(Chip(item.Kind == "mistake" ? "错题" : "知识点", item.Kind == "mistake" ? "#FDF3DE" : "#E4F2EF",
            item.Kind == "mistake" ? "#8A5A00" : "#006C63"));
        head.Children.Add(Txt(item.Title, 14.5, InkBrush, semibold: true, margin: new Thickness(8, 0, 0, 0)));
        if (item.DueToday) head.Children.Add(Chip("今日到期", "#FBEDE8", "#B4432F", new Thickness(8, 0, 0, 0)));
        else if (item.Upcoming) head.Children.Add(Chip($"{Math.Max(0, -item.Overdue)} 天后", "#EEF1F2", "#5B727B", new Thickness(8, 0, 0, 0)));
        if (item.Mastery is double m)
            head.Children.Add(Chip("掌握度 " + Math.Round(m * 100) + "%", item.Mastery < 0.6 ? "#FDF3DE" : "#E8F5EE",
                item.Mastery < 0.6 ? "#8A5A00" : "#1F6B45", new Thickness(8, 0, 0, 0)));
        head.Children.Add(Chip("风险 " + Math.Round(item.Risk * 100) + "%", RiskBg(item.Risk), RiskInk(item.Risk), new Thickness(8, 0, 0, 0)));
        stack.Children.Add(head);
        stack.Children.Add(Txt(item.Reason, 12, MutedBrush, wrap: true, margin: new Thickness(0, 5, 0, 0)));
        if (item.Kind == "mistake" && item.Question.Length > 0)
            stack.Children.Add(Txt(item.Question, 13, InkBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
        var start = Btn(item.Kind == "mistake" ? "开始复习" : "无提示回忆", "PrimaryCompact",
            () => _ = StartSingleReviewAsync(item), "CoachQueueReview_" + item.Id);
        start.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(start);
        if (item.Kind == "mistake")
        {
            var variant = Btn("变式训练", "SecondaryCompact",
                () => _ = StartVariantAsync(item.MistakeId, item.Knowledge, item.Topic, item.ErrorType, false),
                "CoachQueueVariant_" + item.Id);
            actions.Children.Add(variant);
        }
        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private void RenderGraph()
    {
        if (graph == null) return;
        GraphSubjects.Children.Clear();
        GraphList.Children.Clear();
        GraphDetail.Children.Clear();
        RenderGraphSubjects();
        foreach (var node in graph.Nodes)
        {
            GraphList.Children.Add(GraphNodeButton(node));
        }
        RenderGraphDetail();
        RenderGrowthViews();
    }

    private void RenderGraphSubjects()
    {
        if (graph == null) return;
        var subjects = graph.Subjects ?? Array.Empty<CoachGraphSubject>();
        var previousInfo = GraphSubjectInfo.Visibility == Visibility.Visible ? GraphSubjectInfo.Text : "";
        if (subjects.Length == 0)
        {
            GraphSubjectInfo.Visibility = Visibility.Collapsed;
            return;
        }
        GraphSubjects.Children.Add(SubjectChip("全部", "", graph.Nodes.Length));
        foreach (var item in subjects)
            GraphSubjects.Children.Add(SubjectChip(item.Name, item.Name, item.Concepts));
        if (graphSubject.Length == 0)
        {
            var learned = subjects.Sum(item => item.Learned);
            GraphSubjectInfo.Text = $"共 {subjects.Length} 个学科、{graph.Nodes.Length} 个知识点，已学 {learned} 个；选择上方学科可只看该学科。";
        }
        else
        {
            var meta = subjects.FirstOrDefault(item => item.Name == graphSubject);
            if (meta != null)
            {
                var course = meta.Sources != null && meta.Sources.Contains("course") ? " · 含课程专属内容" : "";
                var description = meta.Description.Length > 0 ? "\n" + meta.Description : "";
                GraphSubjectInfo.Text = $"{meta.Title}{course} · {meta.Concepts} 个知识点 · 已学 {meta.Learned} · 错题 {meta.Mistakes}{description}";
            }
        }
        GraphSubjectInfo.Visibility = Visibility.Visible;
        if (GraphSubjectInfo.Text != previousInfo) Motion.Enter(GraphSubjectInfo, 3, Motion.Reveal);
    }

    private Button SubjectChip(string label, string subject, int count)
    {
        var active = graphSubject == subject;
        var button = new Button
        {
            Style = (Style)FindResource("NavRow"),
            Tag = subject,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(12, 5, 12, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = active ? ChipBrush : Brushes.Transparent,
            BorderBrush = active ? TealBrush : LineBrush,
            BorderThickness = new Thickness(1),
        };
        AutomationProperties.SetAutomationId(button, subject.Length == 0 ? "CoachSubject_all" : "CoachSubject_" + subject);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Txt(label, 13, active ? TealBrush : InkBrush, semibold: true));
        row.Children.Add(Txt(count.ToString(), 11.5, active ? TealBrush : MutedBrush, semibold: true, margin: new Thickness(6, 0, 0, 0)));
        button.Content = row;
        button.Click += (_, _) => _ = SelectGraphSubjectAsync(subject);
        return button;
    }

    private async Task SelectGraphSubjectAsync(string subject)
    {
        if (!Current || service is not { } backend) return;
        if (graphSubject == subject) return;
        var ct = closed?.Token ?? CancellationToken.None;
        graphSubject = subject;
        graphFocus = "";
        try
        {
            var result = await backend.CoachGraph(null, graphSubject.Length > 0 ? graphSubject : null, ct);
            if (!Current || ct.IsCancellationRequested) return;
            graph = result;
            RenderGraph();
            Motion.Enter(GraphList, 6, Motion.Page);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            CoachStatus.Text = ex.Message;
        }
        catch (OperationCanceledException) { }
    }

    private Button GraphNodeButton(CoachGraphNode node)
    {
        var focused = node.Name == graphFocus;
        var button = new Button
        {
            Style = (Style)FindResource("NavRow"),
            Tag = node.Name,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(10, 5, 10, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = focused ? ChipBrush : Brushes.Transparent,
        };
        AutomationProperties.SetAutomationId(button, "CoachNode_" + node.Name);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (graphSubject.Length == 0 && !string.IsNullOrWhiteSpace(node.Subject))
            row.Children.Add(Txt(node.Subject, 10.5, MutedBrush, margin: new Thickness(0, 0, 5, 0)));
        row.Children.Add(Txt(node.Name, 13, focused ? TealBrush : InkBrush, semibold: true));
        var (pctText, pctBrush) = node.Mastery is double v
            ? (Math.Round(v * 100) + "%", v < 0.6 ? AmberInk : TealBrush)
            : ("未学", MutedBrush);
        row.Children.Add(Txt(pctText, 11.5, pctBrush, semibold: true, margin: new Thickness(6, 0, 0, 0)));
        if (node.MistakeCount > 0)
            row.Children.Add(Txt($"· {node.MistakeCount} 错题", 11, AmberInk, margin: new Thickness(5, 0, 0, 0)));
        button.Content = row;
        button.Click += (_, _) => _ = FocusGraphAsync(node.Name);
        return button;
    }

    private async Task FocusGraphAsync(string name)
    {
        if (!Current || service is not { } backend) return;
        var ct = closed?.Token ?? CancellationToken.None;
        graphFocus = name;
        try
        {
            var result = await backend.CoachGraph(name, graphSubject.Length > 0 ? graphSubject : null, ct);
            if (!Current || ct.IsCancellationRequested) return;
            graph = result;
            RenderGraph();
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            CoachStatus.Text = ex.Message;
        }
        catch (OperationCanceledException) { }
    }

    private void RenderGraphDetail()
    {
        GraphDetail.Children.Clear();
        if (graph == null) return;
        if (graph.Focus.Length == 0)
        {
            GraphDetail.Children.Add(Txt("选择一个知识点", 15, InkBrush, semibold: true));
            GraphDetail.Children.Add(Txt("上方选择学科后，左侧列出该学科的知识点与你学习档案中的内容。点击后在这里查看前置知识链、掌握度与先修建议。",
                13, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
            var counts = graph.Nodes.GroupBy(n => n.Status).ToDictionary(g => g.Key, g => g.Count());
            var summary = $"已掌握 {counts.GetValueOrDefault("mastered")} · 巩固中 {counts.GetValueOrDefault("learning")} · 薄弱 {counts.GetValueOrDefault("weak")} · 未学 {counts.GetValueOrDefault("new")}";
            GraphDetail.Children.Add(Txt(summary, 12.5, TealBrush, wrap: true, semibold: true, margin: new Thickness(0, 14, 0, 0)));
            Motion.Enter(GraphDetail, 6, Motion.Page);
            return;
        }
        var focusNode = graph.Nodes.FirstOrDefault(n => n.Name == graph.Focus);
        GraphDetail.Children.Add(Txt("前置追溯：" + graph.Focus, 17, InkBrush, semibold: true, wrap: true));
        if (graph.Advice.Length > 0)
        {
            var advice = new Border
            {
                Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 10),
                Margin = new Thickness(0, 9, 0, 0),
                Child = Txt(graph.Advice, 13, InkBrush, wrap: true),
            };
            GraphDetail.Children.Add(advice);
        }
        if (graph.Trace.Length > 0)
        {
            GraphDetail.Children.Add(Txt("学习路径（先修 → 目标）", 12.5, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
            for (var i = 0; i < graph.Trace.Length; i++)
            {
                var step = graph.Trace[i];
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 5) };
                row.Children.Add(Txt(i == 0 ? "●" : "↓", 13, MutedBrush, margin: new Thickness(2, 0, 8, 0)));
                row.Children.Add(Txt(step.Name, 13.5, InkBrush, semibold: true));
                var (bg, fg, label) = step.Relation == "target"
                    ? (step.Ready ? "#E8F5EE" : "#FDF3DE", step.Ready ? "#1F6B45" : "#8A5A00", "目标")
                    : step.Ready ? ("#E8F5EE", "#1F6B45", "已具备") : ("#FBEDE8", "#B4432F", "待补");
                row.Children.Add(Chip(label, bg, fg, new Thickness(8, 0, 0, 0)));
                row.Children.Add(Chip("掌握度 " + step.MasteryLabel, "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
                GraphDetail.Children.Add(row);
            }
        }
        if (focusNode != null)
        {
            var metaParts = new[] { focusNode.Subject, focusNode.Stage, focusNode.Strand }
                .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct().ToArray();
            if (metaParts.Length > 0)
                GraphDetail.Children.Add(Txt(string.Join(" · ", metaParts), 12.5, MutedBrush, margin: new Thickness(0, 10, 0, 0)));
            if (focusNode.Summary.Length > 0)
                GraphDetail.Children.Add(Txt(focusNode.Summary, 13, InkBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
            if (focusNode.KeyPoints.Length > 0)
            {
                GraphDetail.Children.Add(Txt("核心要点", 12.5, TealBrush, semibold: true, margin: new Thickness(0, 12, 0, 4)));
                foreach (var point in focusNode.KeyPoints)
                    GraphDetail.Children.Add(Txt("• " + point, 13, InkBrush, wrap: true, margin: new Thickness(2, 0, 0, 3)));
            }
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var practice = Btn("针对这个知识点做变式训练", "PrimaryCompact",
                () => _ = StartVariantAsync(null, focusNode.Name, focusNode.Name, "", false), "CoachGraphVariant");
            practice.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(practice);
            actions.Children.Add(Btn("无提示回忆", "SecondaryCompact",
                () => _ = StartKnowledgeReviewAsync(focusNode.Name), "CoachGraphRecall"));
            GraphDetail.Children.Add(actions);
        }
        Motion.Enter(GraphDetail, 6, Motion.Page);
    }

    private void RenderMastery()
    {
        if (history == null) return;
        MasteryList.Children.Clear();
        if (history.Series.Length == 0)
        {
            MasteryList.Children.Add(Txt("还没有掌握度记录。完成练习诊断、错题复习、变式训练或阶段复测后，这里会出现变化曲线。", 13, MutedBrush, wrap: true));
            return;
        }
        foreach (var series in history.Series)
            MasteryList.Children.Add(MasteryCard(series));
    }

    private Border MasteryCard(CoachHistorySeries series)
    {
        var card = RowCard();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Txt(series.Knowledge, 14, InkBrush, semibold: true));
        left.Children.Add(Chip(series.StatusLabel, StatusBg(series.Status), StatusInk(series.Status), new Thickness(0, 5, 0, 0)));
        grid.Children.Add(left);

        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        middle.Children.Add(Sparkline(series.Points));
        var first = series.Points.Length > 0 ? series.Points[0].Date : "";
        var last = series.Points.Length > 0 ? series.Points[^1].Date : "";
        middle.Children.Add(Txt($"{series.Points.Length} 次观测 · {first} → {last}", 11.5, MutedBrush, margin: new Thickness(0, 3, 0, 0)));
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(Txt(Math.Round(series.Current * 100) + "%", 20, InkBrush, semibold: true));
        if (series.Interval is { Length: 2 })
            right.Children.Add(Txt($"{Math.Round(series.Interval[0] * 100)}–{Math.Round(series.Interval[1] * 100)}%",
                11.5, MutedBrush, margin: new Thickness(0, 2, 0, 0)));
        right.Children.Add(Chip(ConfidenceLabel(series.Confidence), ConfidenceBg(series.Confidence),
            ConfidenceInk(series.Confidence), new Thickness(0, 4, 0, 0)));
        var (arrow, color, text) = series.Trend switch
        {
            "up" => ("▲", GreenBrush, $"+{Math.Round(series.Change7d * 100)}%"),
            "down" => ("▼", WarnBrush, $"{Math.Round(series.Change7d * 100)}%"),
            _ => ("—", MutedBrush, "持平"),
        };
        var deltaRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        deltaRow.Children.Add(Txt(arrow, 10, color, margin: new Thickness(0, 0, 4, 0)));
        deltaRow.Children.Add(Txt(text + " / 7天", 12, color, semibold: true));
        right.Children.Add(deltaRow);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var stack = new StackPanel();
        stack.Children.Add(grid);
        var evidence = EvidenceLine(series.Evidence);
        if (evidence.Length > 0)
            stack.Children.Add(Txt(evidence, 12, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        return card;
    }

    private static Canvas Sparkline(CoachHistoryPoint[] points)
    {
        const double width = 220, height = 38, padX = 5, padY = 5;
        var canvas = new Canvas { Width = width, Height = height, Background = Brushes.Transparent, ClipToBounds = false };
        if (points.Length == 0) return canvas;
        double X(int i) => points.Length == 1 ? width / 2 : padX + (width - padX * 2) * i / (points.Length - 1);
        double Y(double value) => height - padY - Math.Clamp(value, 0, 1) * (height - padY * 2);

        // 半透明区间带：上沿 high、下沿 low。
        var bandFill = new SolidColorBrush(((SolidColorBrush)TealBrush).Color) { Opacity = 0.18 };
        var band = new Polygon { Fill = bandFill };
        for (var i = 0; i < points.Length; i++) band.Points.Add(new Point(X(i), Y(points[i].High)));
        for (var i = points.Length - 1; i >= 0; i--) band.Points.Add(new Point(X(i), Y(points[i].Low)));
        canvas.Children.Add(band);

        var line = new Polyline { Stroke = TealBrush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        for (var i = 0; i < points.Length; i++) line.Points.Add(new Point(X(i), Y(points[i].Value)));
        canvas.Children.Add(line);
        for (var i = 0; i < points.Length; i++)
        {
            var legacy = points[i].Model != "v2";
            var last = i == points.Length - 1;
            var dot = new Ellipse
            {
                Width = last ? 7 : 4,
                Height = last ? 7 : 4,
                Fill = legacy ? Brushes.Transparent : (last ? TealBrush : Brushes.White),
                Stroke = TealBrush,
                StrokeThickness = 1.4,
                ToolTip = PointTooltip(points[i]),
            };
            Canvas.SetLeft(dot, X(i) - dot.Width / 2);
            Canvas.SetTop(dot, Y(points[i].Value) - dot.Height / 2);
            canvas.Children.Add(dot);
        }
        return canvas;
    }

    private static string PointTooltip(CoachHistoryPoint point)
    {
        var head = $"{point.Date} · {point.Source} · 掌握度 {Math.Round(point.Value * 100)}%";
        if (point.Model != "v2") return head + " · 旧算法";
        var difficulty = point.Difficulty is double value ? DifficultyLabel(value) : "难度未知";
        var count = point.Items > 0 ? $"{point.Items} 题" : point.Source == "学习档案" ? "档案更新" : "自评";
        return $"{head} · {difficulty} · {count} · 证据质量 {Math.Round((point.Quality ?? 0) * 100)}%";
    }

    private static string EvidenceLine(CoachEvidence? evidence)
    {
        if (evidence == null) return "";
        var parts = new List<string>();
        if (evidence.Graded > 0)
        {
            var bits = new List<string>();
            if (evidence.Bands != null)
            {
                if (evidence.Bands.Hard > 0) bits.Add($"挑战 {evidence.Bands.Hard}");
                if (evidence.Bands.Medium > 0) bits.Add($"中档 {evidence.Bands.Medium}");
                if (evidence.Bands.Easy > 0) bits.Add($"基础 {evidence.Bands.Easy}");
            }
            parts.Add(bits.Count > 0 ? $"判分 {evidence.Graded} 题（{string.Join(" / ", bits)}）" : $"判分 {evidence.Graded} 题");
        }
        if (evidence.Self > 0) parts.Add($"自评 {evidence.Self} 次");
        if (evidence.Legacy > 0) parts.Add($"旧算法 {evidence.Legacy} 次");
        return string.Join(" · ", parts);
    }

    private void RenderRisk()
    {
        if (forgetting == null) return;
        RiskHint.Text = $"高风险 {forgetting.Summary.High} 个 · 中风险 {forgetting.Summary.Medium} 个 · 低风险 {forgetting.Summary.Low} 个。风险按遗忘曲线估算：记忆强度随天数指数衰减，保留率越低越可能已经遗忘；每次复习后强度会按作答结果重新调整。";
        RiskList.Children.Clear();
        if (forgetting.Items.Length == 0)
        {
            RiskList.Children.Add(Txt("还没有可评估的知识点。先完成一次练习诊断。", 13, MutedBrush, wrap: true));
            return;
        }
        foreach (var item in forgetting.Items)
            RiskList.Children.Add(RiskCard(item));
    }

    private Border RiskCard(CoachRiskItem item)
    {
        var card = RowCard();
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(Txt(item.Title, 14.5, InkBrush, semibold: true));
        head.Children.Add(Chip("风险 " + RiskLevelLabel(item.Level), RiskBg(item.Risk), RiskInk(item.Risk), new Thickness(8, 0, 0, 0)));
        head.Children.Add(Chip(Math.Round(item.Risk * 100) + "%", "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        head.Children.Add(Chip(ConfidenceLabel(item.Confidence), ConfidenceBg(item.Confidence), ConfidenceInk(item.Confidence), new Thickness(6, 0, 0, 0)));
        stack.Children.Add(head);
        stack.Children.Add(Txt(item.Reason, 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 5, 0, 0)));
        if (item.Due.Length > 0)
            stack.Children.Add(Txt($"下次复习：{item.Due}（间隔 {item.Interval} 天）", 12.5, MutedBrush, margin: new Thickness(0, 4, 0, 0)));

        var bar = new Grid { Height = 6, Margin = new Thickness(0, 8, 0, 0) };
        var ratio = Math.Clamp(item.Risk, 0.02, 1);
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
        var track = new Border { Background = NeutralBrush, CornerRadius = new CornerRadius(3) };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        var fill = new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = RiskInk(item.Risk),
        };
        Grid.SetColumn(fill, 0);
        bar.Children.Add(fill);
        stack.Children.Add(bar);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
        var review = Btn("立即复习", "PrimaryCompact", () => _ = StartKnowledgeReviewAsync(item.Knowledge), "CoachRiskReview_" + item.Knowledge);
        review.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(review);
        actions.Children.Add(Btn("变式训练", "SecondaryCompact",
            () => _ = StartVariantAsync(null, item.Knowledge, item.Knowledge, "", false), "CoachRiskVariant_" + item.Knowledge));
        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private void RenderRetest()
    {
        if (retests == null) return;
        RetestHint.Text = $"阶段性复测每 {retests.IntervalDays} 天建议一次，覆盖薄弱、到期与已掌握的知识点；提交后对比复测前后的掌握度。";
        var pending = retests.Pending && retests.PendingRetest != null;
        var nextText = !retests.HasData && !pending
            ? "还没有学习记录，可以先做一次入门诊断。"
            : retests.NextRetest.Length == 0
                ? "完成一次练习后即可开始复测。"
                : retests.Due ? $"建议现在复测（计划日期 {retests.NextRetest}）" : $"下次建议复测：{retests.NextRetest}";
        if (pending)
            nextText += $" · 有一份 {retests.PendingRetest!.Date} 开始的未完成复测（{retests.PendingRetest.Total} 题），可继续作答";
        RetestNext.Text = nextText;
        RetestStartButton.Content = pending ? "继续未完成的复测" : retests.Due || !retests.HasData ? "开始阶段复测" : "提前复测";
        AutomationProperties.SetName(RetestStartButton, RetestStartButton.Content as string ?? "开始阶段复测");
        RetestHistory.Children.Clear();
        if (retests.Retests.Length == 0)
        {
            RetestHistory.Children.Add(Txt("还没有复测记录。", 13, MutedBrush, wrap: true));
            return;
        }
        foreach (var row in retests.Retests)
        {
            var card = RowCard();
            var stack = new StackPanel();
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(Txt(row.Date + " 复测", 14, InkBrush, semibold: true));
            head.Children.Add(Chip($"{row.Correct}/{row.Total} · {row.Score}%", row.Score >= 80 ? "#E8F5EE" : row.Score >= 60 ? "#FDF3DE" : "#FBEDE8",
                row.Score >= 80 ? "#1F6B45" : row.Score >= 60 ? "#8A5A00" : "#B4432F", new Thickness(8, 0, 0, 0)));
            stack.Children.Add(head);
            if (row.Summary.Length > 0) stack.Children.Add(Txt(row.Summary, 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 5, 0, 0)));
            if (row.Scope.Length > 0) stack.Children.Add(Txt("覆盖知识点：" + string.Join("、", row.Scope), 12, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            card.Child = stack;
            RetestHistory.Children.Add(card);
        }
    }

    // ---------------------------------------------------------------- session: entry points

    private void StartTodayClick(object sender, RoutedEventArgs e) => _ = StartGuidedAsync(null);

    private void StartRetestClick(object sender, RoutedEventArgs e) => _ = StartRetestAsync(false);

    private void RefreshPlanClick(object sender, RoutedEventArgs e) => _ = RefreshPlanAsync();

    private void NewSetClick(object sender, RoutedEventArgs e)
    {
        if (home == null) return;
        var variantTask = home.Tasks.FirstOrDefault(t => t.Kind == "variant" && !t.Done)
                          ?? home.Tasks.FirstOrDefault(t => t.Kind == "variant");
        var knowledge = variantTask?.Knowledge ?? "";
        if (string.IsNullOrWhiteSpace(knowledge))
            knowledge = home.Tasks.FirstOrDefault(t => t.Kind == "learn" && !string.IsNullOrWhiteSpace(t.Knowledge))?.Knowledge ?? "";
        if (string.IsNullOrWhiteSpace(knowledge))
            knowledge = forgetting?.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Knowledge))?.Knowledge ?? "";
        if (string.IsNullOrWhiteSpace(knowledge))
        {
            _ = RefreshPlanAsync();
            return;
        }
        _ = StartVariantAsync(variantTask?.MistakeIds?.FirstOrDefault(), knowledge, knowledge,
            variantTask?.ErrorType ?? "", false);
    }

    private async Task RefreshPlanAsync()
    {
        if (!Current || service is not { } backend || busy) return;
        busy = true;
        CoachStatus.Text = "正在重新安排今日计划…";
        try
        {
            var ct = closed?.Token ?? CancellationToken.None;
            var updated = await backend.CoachRefreshToday(null, ct);
            if (!Current || ct.IsCancellationRequested) return;
            home = updated;
            RenderToday();
            RenderStatusSafe();
            CoachStatus.Text = "已按今天的学习数据重新安排：" + updated.Headline;
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            CoachStatus.Text = ex.Message;
        }
        catch (OperationCanceledException) { }
        finally { busy = false; }
    }

    private async Task StartGuidedAsync(string? fromTaskId)
    {
        if (!Current || home == null || home.Tasks.Length == 0) return;
        ResetSession();
        guidedTasks = home.Tasks.ToList();
        if (fromTaskId != null)
        {
            var index = guidedTasks.FindIndex(t => t.Id == fromTaskId);
            guidedIndex = index >= 0 ? index : 0;
        }
        else
        {
            var firstPending = guidedTasks.FindIndex(t => !t.Done);
            guidedIndex = firstPending >= 0 ? firstPending : 0;
        }
        flow = SessionFlow.Guided;
        guidedDiagnostic = false;
        BeginSession();
        await ShowGuidedTaskAsync();
    }

    private async Task ShowGuidedTaskAsync()
    {
        if (!Current) return;
        while (guidedIndex < guidedTasks.Count && guidedTasks[guidedIndex].Done) guidedIndex++;
        if (guidedIndex >= guidedTasks.Count)
        {
            ShowCompletion();
            return;
        }
        var task = guidedTasks[guidedIndex];
        SessionProgress.Text = $"任务 {guidedIndex + 1}/{guidedTasks.Count} · 预计 {task.Minutes} 分钟";
        switch (task.Kind)
        {
            case "review":
                await StartTaskReviewAsync(task);
                break;
            case "forget":
                await StartDailyAsync(task);
                break;
            case "variant":
                await StartVariantAsync(task.MistakeIds?.FirstOrDefault(), task.Knowledge, task.Knowledge, task.ErrorType, true);
                break;
            case "learn":
                RenderLearnTask(task);
                break;
            case "recall":
                RenderRecallTask(task);
                break;
            case "diagnostic":
                RenderDiagnosticTask(task);
                break;
            default:
                guidedIndex++;
                await ShowGuidedTaskAsync();
                break;
        }
    }

    private async Task StartTaskReviewAsync(CoachTask task)
    {
        if (service is not { } backend) return;
        SessionTitle.Text = task.Title;
        SessionStatus.Text = "正在读取错题…";
        ResetSessionBody();
        try
        {
            var ct = Token;
            var fresh = await backend.CoachQueue(ct);
            if (!Current || ct.IsCancellationRequested) return;
            queue = fresh;
            RenderQueue();
            var ids = task.MistakeIds ?? Array.Empty<string>();
            reviewCards = fresh.Items.Where(i => i.Kind == "mistake" && ids.Contains(i.MistakeId ?? "")).ToList();
            reviewCardIndex = 0;
            SessionStatus.Text = "";
            if (reviewCards.Count == 0)
            {
                SessionBody.Children.Add(Txt("这几道错题已经不在队列中（可能已删除），先跳过这一步。", 13, MutedBrush, wrap: true));
                SessionBody.Children.Add(Btn("继续下一步", "PrimaryCompact", () => { guidedIndex++; _ = ShowGuidedTaskAsync(); }));
                return;
            }
            reviewRevealed = false;
            RenderReviewCard(reviewCards[0], guided: true);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            SessionStatus.Text = ex.Message;
        }
        catch (OperationCanceledException) { }
    }

    private void RenderDiagnosticTask(CoachTask task)
    {
        SessionTitle.Text = task.Title;
        ResetSessionBody();
        SessionBody.Children.Add(Txt("用几道覆盖基础与常见易错点的题，摸清你的起点。做完后会得到各知识点的掌握度，并写进今天的计划。", 14, InkBrush, wrap: true, lineHeight: 24));
        SessionBody.Children.Add(Txt("共 5 道题，预计 10 分钟；做不出来也可以先填写能确定的部分。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        actions.Children.Add(Btn("开始诊断", "PrimaryCompact", () => _ = StartRetestAsync(true), "CoachStartDiagnostic"));
        SessionBody.Children.Add(actions);
    }

    private void RenderLearnTask(CoachTask task)
    {
        SessionTitle.Text = task.Title;
        ResetSessionBody();
        var node = graph?.Nodes.FirstOrDefault(n => n.Name == task.Knowledge);
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(Chip("学习新知", "#E4F2EF", "#006C63"));
        if (node != null) head.Children.Add(Chip(node.StatusLabel + (node.Mastery is double m ? " · " + Math.Round(m * 100) + "%" : ""), StatusBg(node.Status), StatusInk(node.Status), new Thickness(8, 0, 0, 0)));
        SessionBody.Children.Add(head);

        if (node != null && node.Prerequisites.Length > 0)
        {
            var prereqRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            prereqRow.Children.Add(Txt("先修：", 12.5, MutedBrush, margin: new Thickness(0, 3, 4, 6)));
            foreach (var prereq in node.Prerequisites)
            {
                var pnode = graph!.Nodes.FirstOrDefault(n => n.Name == prereq);
                var label = prereq + (pnode?.Mastery is double pv ? $" {Math.Round(pv * 100)}%" : " 未学");
                var ready = pnode?.Mastery is double v && v >= 0.5;
                prereqRow.Children.Add(Chip(label, ready ? "#E8F5EE" : "#FDF3DE", ready ? "#1F6B45" : "#8A5A00", new Thickness(0, 0, 6, 6)));
            }
            SessionBody.Children.Add(prereqRow);
        }

        var summary = node != null && node.Summary.Length > 0 ? node.Summary : task.Detail;
        SessionBody.Children.Add(Txt(summary, 15, InkBrush, wrap: true, lineHeight: 26));
        if (node != null && node.KeyPoints.Length > 0)
        {
            SessionBody.Children.Add(Txt("核心要点", 13, TealBrush, semibold: true, margin: new Thickness(0, 16, 0, 6)));
            foreach (var point in node.KeyPoints)
            {
                var row = new Border
                {
                    Background = RowBrush, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 9),
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = Txt(point, 13.5, InkBrush, wrap: true),
                };
                SessionBody.Children.Add(row);
            }
        }
        if (task.Detail.Length > 0 && task.Detail != summary)
            SessionBody.Children.Add(Txt(task.Detail, 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        var done = Btn("我学完了，继续", "PrimaryCompact", () => _ = CompleteLearnAsync(task), "CoachLearnDone");
        done.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(done);
        actions.Children.Add(Btn("和学习教练讨论这个知识点", "SecondaryCompact",
            () => AskRequested?.Invoke($"请用生活中的例子给我讲清楚「{task.Knowledge}」，再出一道小题检验我是否真的理解。"),
            "CoachLearnAsk"));
        SessionBody.Children.Add(actions);
    }

    private async Task CompleteLearnAsync(CoachTask task)
    {
        if (!Current || service is not { } backend) return;
        SessionStatus.Text = "正在记录学习进度…";
        try
        {
            var ct = Token;
            var updated = await backend.CoachCompleteTask(task.Id, ct);
            if (!Current || ct.IsCancellationRequested) return;
            home = updated;
            guidedTasks = updated.Tasks.ToList();
            guidedIndex = guidedTasks.FindIndex(t => t.Id == task.Id) + 1;
            SessionStatus.Text = "";
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            await ShowGuidedTaskAsync();
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private void RenderRecallTask(CoachTask task)
    {
        var names = task.RecallKnowledge ?? (task.Knowledge.Length > 0 ? task.Knowledge.Split(", ") : Array.Empty<string>());
        var primary = names.FirstOrDefault() ?? "等式性质";
        var item = new CoachQueueItem("kp:" + primary, "knowledge", null, primary, primary, primary, "", "", "", "", "", "",
            0, 1, home?.Date ?? "", 0, true, false, null, 0.5, "无提示回忆", 3, 0.5);
        reviewRevealed = false;
        RenderKnowledgeRecall(item, guided: true);
    }

    private async Task CompleteRecallAsync(string knowledge, string rating, bool guided)
    {
        if (!Current || service is not { } backend) return;
        SessionStatus.Text = "正在记录回忆结果…";
        try
        {
            var ct = Token;
            var result = await backend.CoachReviewDone("kp:" + knowledge, rating, ct);
            if (!Current || ct.IsCancellationRequested) return;
            if (result.Home != null) home = result.Home;
            SessionStatus.Text = "";
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            if (guided && flow == SessionFlow.Guided)
            {
                guidedIndex++;
                await ShowGuidedTaskAsync();
            }
            else
            {
                RenderReviewDoneScreen(result);
            }
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private async Task StartSingleReviewAsync(CoachQueueItem item)
    {
        if (!Current) return;
        ResetSession();
        flow = SessionFlow.SingleReview;
        BeginSession();
        reviewRevealed = false;
        if (item.Kind == "mistake") RenderReviewCard(item, guided: false);
        else RenderKnowledgeRecall(item, guided: false);
        await Task.CompletedTask;
    }

    private async Task StartKnowledgeReviewAsync(string knowledge)
    {
        if (!Current) return;
        ResetSession();
        flow = SessionFlow.SingleReview;
        BeginSession();
        var item = new CoachQueueItem("kp:" + knowledge, "knowledge", null, knowledge, knowledge, knowledge, "", "", "", "", "", "",
            0, 1, home?.Date ?? "", 0, true, false, null, 0.5, "无提示回忆", 3, 0.5);
        reviewRevealed = false;
        RenderKnowledgeRecall(item, guided: false);
        await Task.CompletedTask;
    }

    // ---------------------------------------------------------------- session: review cards

    private void RenderReviewCard(CoachQueueItem item, bool guided)
    {
        SessionTitle.Text = "复习错题";
        ResetSessionBody();

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(Chip(item.Knowledge, "#E4F2EF", "#006C63"));
        if (item.ErrorType.Length > 0) head.Children.Add(Chip(item.ErrorType, "#FDF3DE", "#8A5A00", new Thickness(6, 0, 0, 0)));
        head.Children.Add(Chip("第 " + Math.Max(1, item.Stage) + " 阶段复习", "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        if (item.Mastery is double m) head.Children.Add(Chip("掌握度 " + Math.Round(m * 100) + "%", m < 0.6 ? "#FDF3DE" : "#E8F5EE", m < 0.6 ? "#8A5A00" : "#1F6B45", new Thickness(6, 0, 0, 0)));
        SessionBody.Children.Add(head);

        SessionBody.Children.Add(Txt("题目", 12.5, MutedBrush, semibold: true));
        SessionBody.Children.Add(Txt(item.Question.Length > 0 ? item.Question : item.Title, 16, InkBrush, wrap: true, lineHeight: 26, margin: new Thickness(0, 5, 0, 0)));
        if (item.MyAnswer.Length > 0)
            SessionBody.Children.Add(Txt("上次作答：" + item.MyAnswer, 13, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));

        if (!reviewRevealed)
        {
            var reveal = Btn("先自己回忆，再显示答案", "PrimaryCompact", () =>
            {
                reviewRevealed = true;
                RenderReviewCard(item, guided);
            }, "CoachRevealAnswer");
            reveal.HorizontalAlignment = HorizontalAlignment.Left;
            reveal.Margin = new Thickness(0, 16, 0, 0);
            SessionBody.Children.Add(reveal);
            SessionBody.Children.Add(Txt("先在心里（或草稿纸上）完整做一遍，再对照答案与解析，效果比直接看答案好得多。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 10, 0, 0)));
            return;
        }

        var answerCard = new Border
        {
            Background = RowBrush, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 14, 0, 0),
        };
        var answerStack = new StackPanel();
        AddLabelValue(answerStack, "正确答案：", item.CorrectAnswer.Length > 0 ? item.CorrectAnswer : "见下方解析");
        if (item.Analysis.Length > 0) AddLabelValue(answerStack, "解析：", item.Analysis);
        answerCard.Child = answerStack;
        SessionBody.Children.Add(answerCard);
        SessionBody.Children.Add(RatingRow(guided ? "这次回忆得怎么样？" : "根据回忆情况选择一个反馈：",
            rating => _ = SubmitReviewAsync(item, rating, guided)));
    }

    private void RenderKnowledgeRecall(CoachQueueItem item, bool guided)
    {
        SessionTitle.Text = "无提示回忆";
        ResetSessionBody();

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(Chip("知识点", "#E4F2EF", "#006C63"));
        head.Children.Add(Chip(item.Knowledge, "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        SessionBody.Children.Add(head);
        SessionBody.Children.Add(Txt($"合上笔记，回忆「{item.Knowledge}」的定义、关键步骤和一个易错点。", 16, InkBrush, wrap: true, lineHeight: 26));

        if (!reviewRevealed)
        {
            var note = new TextBox
            {
                Style = (Style)FindResource("FieldTextBox"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 110,
                Margin = new Thickness(0, 14, 0, 0),
                ToolTip = "可以先写下回忆要点，仅用于自己对照，不会上传或评分",
            };
            SessionBody.Children.Add(note);
            SessionBody.Children.Add(Txt("写下关键词（可选），然后显示参考要点对照。", 12, MutedBrush, margin: new Thickness(0, 6, 0, 0)));
            var reveal = Btn("显示参考要点", "PrimaryCompact", () =>
            {
                reviewRevealed = true;
                RenderKnowledgeRecall(item, guided);
            }, "CoachRevealPoints");
            reveal.HorizontalAlignment = HorizontalAlignment.Left;
            reveal.Margin = new Thickness(0, 12, 0, 0);
            SessionBody.Children.Add(reveal);
            return;
        }

        var node = graph?.Nodes.FirstOrDefault(n => n.Name == item.Knowledge);
        var card = new Border
        {
            Background = RowBrush, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 14, 0, 0),
        };
        var stack = new StackPanel();
        if (node != null && node.Summary.Length > 0) AddLabelValue(stack, "概念：", node.Summary);
        var points = node?.KeyPoints ?? Array.Empty<string>();
        if (points.Length > 0)
        {
            stack.Children.Add(Txt("参考要点：", 12.5, MutedBrush, margin: new Thickness(0, 6, 0, 2)));
            foreach (var point in points)
                stack.Children.Add(Txt("• " + point, 13.5, InkBrush, wrap: true, margin: new Thickness(2, 0, 0, 3)));
        }
        else
        {
            stack.Children.Add(Txt("对照课堂笔记或教材，检查自己的回忆是否覆盖定义、例子和易错点。", 13, InkBrush, wrap: true));
        }
        card.Child = stack;
        SessionBody.Children.Add(card);
        SessionBody.Children.Add(RatingRow("这次回忆得怎么样？", rating => _ = CompleteRecallAsync(item.Knowledge, rating, guided)));
    }

    private StackPanel RatingRow(string prompt, Action<string> onPick)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        stack.Children.Add(Txt(prompt, 13.5, InkBrush, semibold: true, margin: new Thickness(0, 0, 0, 8)));
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (rating, label, style) in new[]
                 {
                     ("again", "忘记了", "SecondaryCompact"),
                     ("hard", "有点模糊", "SecondaryCompact"),
                     ("good", "记得", "PrimaryCompact"),
                     ("easy", "很熟练", "PrimaryCompact"),
                 })
        {
            var button = Btn(label, style, () => onPick(rating), "CoachRate_" + rating);
            button.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(button);
        }
        stack.Children.Add(row);
        stack.Children.Add(Txt("「忘记了」会把这道题安排在明天再次复习；「很熟练」会拉长间隔。", 12, MutedBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
        return stack;
    }

    private async Task SubmitReviewAsync(CoachQueueItem item, string rating, bool guided)
    {
        if (!Current || service is not { } backend) return;
        SessionStatus.Text = "正在记录复习结果…";
        try
        {
            var ct = Token;
            var result = await backend.CoachReviewDone(item.Id, rating, ct);
            if (!Current || ct.IsCancellationRequested) return;
            if (result.Home != null) home = result.Home;
            SessionStatus.Text = "";
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            if (guided && flow == SessionFlow.Guided)
            {
                if (item.Kind == "mistake" && reviewCardIndex + 1 < reviewCards.Count)
                {
                    reviewCardIndex++;
                    reviewRevealed = false;
                    RenderReviewCard(reviewCards[reviewCardIndex], guided: true);
                    return;
                }
                guidedIndex++;
                await ShowGuidedTaskAsync();
                return;
            }
            RenderReviewDoneScreen(result);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private void RenderReviewDoneScreen(CoachReviewResult result)
    {
        SessionTitle.Text = "复习已记录";
        ResetSessionBody();
        var card = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt($"{result.Knowledge} · {result.RatingLabel}", 16, InkBrush, semibold: true));
        if (result.Mastery is { } m)
            stack.Children.Add(Txt($"掌握度 {(m.Before is double b ? Math.Round(b * 100) + "%" : "未记录")} → {Math.Round(m.After * 100)}%（{(m.Delta >= 0 ? "+" : "")}{Math.Round(m.Delta * 100)}%）",
                13.5, InkBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        stack.Children.Add(Txt($"下次复习：{result.NextReview}（间隔 {result.Interval} 天） · 队列里还有 {result.DueCount} 道到期错题", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        SessionBody.Children.Add(card);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        var back = Btn("返回今日", "PrimaryCompact", () => ExitSession("today"), "CoachReviewBackToday");
        back.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(back);
        actions.Children.Add(Btn("查看复习队列", "SecondaryCompact", () => ExitSession("queue"), "CoachReviewBackQueue"));
        SessionBody.Children.Add(actions);
    }

    // ---------------------------------------------------------------- session: variant training

    private Dictionary<string, object?> VariantBody(string? mistakeId, string? knowledge, string? topic, string? errorType) =>
        new()
        {
            ["mistakeId"] = mistakeId ?? "",
            ["knowledge"] = knowledge ?? "",
            ["topic"] = topic ?? "",
            ["errorType"] = errorType ?? "",
            ["count"] = 3,
            ["model"] = modelId ?? "",
            ["effort"] = string.IsNullOrWhiteSpace(effort) ? "none" : effort,
        };

    private string VariantPrimaryLabel() => variantOption?.Mode switch
    {
        "use" => "使用这个已有版本",
        "wait" when variantOption.Kind == "diagnosis" => "确认授权并等待本次诊断",
        "wait" => "等待这个任务完成",
        _ => "确认授权并生成",
    };

    private void SelectVariantOption(Round2DependencyOption? option)
    {
        if (variantBusy || !Current) return;
        variantOption = option;
        if (variantPreview != null) RenderVariantPreview(variantPreview, variantChoices);
    }

    private async Task StartVariantAsync(string? mistakeId, string? knowledge, string? topic, string? errorType, bool fromGuided)
    {
        if (!Current || service is not { } backend) return;
        if (!fromGuided)
        {
            ResetSession();
            flow = SessionFlow.Variant;
            BeginSession();
        }
        SessionTitle.Text = "错题变式训练";
        SessionProgress.Text = "";
        ResetSessionBody();
        variantSource = (mistakeId, knowledge, topic, errorType);
        variantOption = null;
        variantChoices = null;
        variantPreview = null;
        variantTaskId = "";
        variantWaiterId = "";
        variantCancelRequested = false;
        variantRunningText = null;
        var ct = Token;
        try
        {
            // 离线或未选择模型：明确告知使用本地模板（不调用模型、不产生费用），不伪造授权。
            if (backend.Offline || string.IsNullOrWhiteSpace(modelId))
            {
                VariantPhase = "local";
                RenderVariantLocalNotice("当前离线或未选择模型：将使用本地模板出题，不调用模型，不产生费用。");
                await LoadTemplateVariantAsync(mistakeId, knowledge, topic, errorType, ct);
                return;
            }
            VariantPhase = "previewing";
            SessionStatus.Text = "正在读取发送说明与费用提示…";
            var body = VariantBody(mistakeId, knowledge, topic, errorType);
            var preview = await backend.TaskVariantPreview(body, ct);
            if (!Current || ct.IsCancellationRequested) return;
            variantPreview = preview;
            if (!preview.AiSupported || !preview.RequiresAuthorization)
            {
                VariantPhase = "local";
                RenderVariantLocalNotice(string.IsNullOrWhiteSpace(preview.CostNotice)
                    ? "本题型使用本地模板生成，不调用模型，不产生费用。" : preview.CostNotice);
                await LoadTemplateVariantAsync(mistakeId, knowledge, topic, errorType, ct);
                return;
            }
            Round2DependencyChoices? choices = null;
            try { choices = await backend.TaskDependencyChoices(body, ct); }
            catch (Exception ex) when (ex is ServiceError or AuthRequired) { choices = null; }
            if (!Current || ct.IsCancellationRequested) return;
            variantChoices = choices;
            VariantPhase = "confirm";
            SessionStatus.Text = "";
            RenderVariantPreview(preview, choices);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            if (Current) ShowVariantError(ex.Message);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadTemplateVariantAsync(string? mistakeId, string? knowledge, string? topic, string? errorType, CancellationToken ct)
    {
        if (service is not { } backend) return;
        SessionStatus.Text = "正在用本地模板生成同类变式题…";
        try
        {
            var session = await backend.CoachVariants(mistakeId, knowledge, topic, errorType, 3, ct);
            if (!Current || ct.IsCancellationRequested) return;
            ShowVariantSession(session);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            if (Current) ShowVariantError(ex.Message);
        }
        catch (OperationCanceledException) { }
    }

    private void ShowVariantSession(CoachVariantSession session)
    {
        variantSession = session;
        variantIndex = 0;
        variantAnswers.Clear();
        variantRunningText = null;
        variantTaskId = "";
        variantWaiterId = "";
        SessionStatus.Text = "";
        VariantPhase = "question";
        RenderVariantQuestion();
    }

    private void ShowVariantError(string message)
    {
        VariantPhase = "error";
        variantRunningText = null;
        variantTaskId = "";
        variantWaiterId = "";
        SessionStatus.Text = message;
        SessionBody.Children.Clear();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var src = variantSource;
        if (!string.IsNullOrWhiteSpace(src.Knowledge ?? src.Topic))
        {
            var retry = Btn("重新查看发送说明", "PrimaryCompact",
                () => _ = StartVariantAsync(src.MistakeId, src.Knowledge, src.Topic, src.ErrorType, flow == SessionFlow.Guided),
                "CoachVariantRetryPreview");
            retry.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(retry);
        }
        actions.Children.Add(Btn("返回", "SecondaryCompact", () => ExitSession(activeTab), "CoachVariantErrorBack"));
        SessionBody.Children.Add(actions);
    }

    private void ShowVariantCancelled()
    {
        VariantPhase = "cancelled";
        variantRunningText = null;
        variantTaskId = "";
        variantWaiterId = "";
        SessionStatus.Text = "已取消生成。不会继续调用模型，也不会自动改用本地模板。";
        SessionBody.Children.Clear();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var src = variantSource;
        var again = Btn("重新查看发送说明", "PrimaryCompact",
            () => _ = StartVariantAsync(src.MistakeId, src.Knowledge, src.Topic, src.ErrorType, flow == SessionFlow.Guided),
            "CoachVariantCancelledAgain");
        again.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(again);
        actions.Children.Add(Btn("返回", "SecondaryCompact", () => ExitSession(activeTab), "CoachVariantCancelledBack"));
        SessionBody.Children.Add(actions);
    }

    private void RenderVariantLocalNotice(string notice)
    {
        SessionStatus.Text = "";
        SessionBody.Children.Clear();
        var card = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.Child = Txt(notice, 13.5, InkBrush, wrap: true);
        SessionBody.Children.Add(card);
    }

    private void RenderVariantPreview(Round2VariantPreview preview, Round2DependencyChoices? choices)
    {
        SessionTitle.Text = "错题变式训练";
        SessionProgress.Text = "";
        SessionStatus.Text = "";
        variantRunningText = null;
        SessionBody.Children.Clear();
        var card = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt("模型生成前，请确认接收方、资料范围与费用", 16, InkBrush, semibold: true, wrap: true));
        if (preview.Recipient is { } r)
        {
            stack.Children.Add(Txt($"接收方：{r.ProviderName}（{r.ModelName} · {r.Model}）", 13.5, InkBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
            if (!string.IsNullOrWhiteSpace(r.Endpoint))
                stack.Children.Add(Txt($"接口地址：{r.Endpoint}", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 3, 0, 0)));
        }
        stack.Children.Add(Txt($"发送次数上限：{preview.RequestLimit} 次 · 本次授权有效 {Math.Max(1, preview.ExpiresInSeconds)} 秒",
            13.5, InkBrush, wrap: true, margin: new Thickness(0, 8, 0, 0)));
        card.Child = stack;
        SessionBody.Children.Add(card);

        SessionBody.Children.Add(Txt("将发送的资料", 13, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
        foreach (var field in preview.Fields ?? Array.Empty<Round2Field>())
        {
            var row = RowCard();
            var inner = new StackPanel();
            inner.Children.Add(Txt(field.Label, 12.5, MutedBrush, semibold: true));
            inner.Children.Add(Txt(field.Value, 13.5, InkBrush, wrap: true, margin: new Thickness(0, 3, 0, 0)));
            row.Child = inner;
            SessionBody.Children.Add(row);
        }
        foreach (var notice in new[] { preview.CostNotice, preview.DataNotice, preview.RetryNotice, preview.FallbackNotice })
            if (!string.IsNullOrWhiteSpace(notice))
                SessionBody.Children.Add(Txt(notice, 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 5, 0, 0)));

        var options = choices?.Options ?? Array.Empty<Round2DependencyOption>();
        if (options.Length > 0)
        {
            SessionBody.Children.Add(Txt("相关任务与已有版本", 13, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
            if (!string.IsNullOrWhiteSpace(choices!.Reason))
                SessionBody.Children.Add(Txt(choices.Reason, 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 0, 0, 6)));
            var direct = Btn((variantOption == null ? "✓ " : "") + "直接生成新的变式题", "SecondaryCompact",
                () => SelectVariantOption(null), "CoachVariantOptionDirect");
            direct.Margin = new Thickness(0, 0, 0, 6);
            direct.HorizontalAlignment = HorizontalAlignment.Left;
            SessionBody.Children.Add(direct);
            for (var i = 0; i < options.Length; i++)
            {
                var option = options[i];
                var chosen = variantOption?.Id == option.Id;
                var button = Btn((chosen ? "✓ " : "") + option.Label, "SecondaryCompact",
                    () => SelectVariantOption(option), "CoachVariantOption_" + i);
                button.Margin = new Thickness(0, 0, 0, 6);
                button.HorizontalAlignment = HorizontalAlignment.Left;
                SessionBody.Children.Add(button);
            }
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        var confirm = Btn(VariantPrimaryLabel(), "PrimaryCompact", () => _ = ConfirmVariantAsync(), "CoachVariantConfirm");
        confirm.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(confirm);
        actions.Children.Add(Btn("取消", "SecondaryCompact", () => ExitSession(activeTab), "CoachVariantPreviewCancel"));
        SessionBody.Children.Add(actions);
    }

    private void RenderVariantRunning(Round2TaskView task)
    {
        var label = task.State switch
        {
            "queued" => $"已排队（第 {Math.Max(1, task.QueuePosition)} 位），等待运行中的任务完成…",
            "running" => "正在调用模型生成并验证变式题…",
            _ => "正在等待生成结果…",
        };
        if (variantRunningText != null && variantTaskId == task.Id)
        {
            variantRunningText.Text = label;
            return;
        }
        SessionTitle.Text = "错题变式训练";
        SessionProgress.Text = "";
        SessionStatus.Text = "";
        SessionBody.Children.Clear();
        var card = RowCard();
        var stack = new StackPanel();
        variantRunningText = Txt(label, 14, InkBrush, wrap: true);
        stack.Children.Add(variantRunningText);
        stack.Children.Add(Txt("生成任务在后台运行，可切换到其他页面；完成后会提示，回来可继续查看和作答。只有点「取消本次生成」或停止退出才会取消。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        SessionBody.Children.Add(card);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        actions.Children.Add(Btn("取消本次生成", "SecondaryCompact", () => _ = CancelVariantTaskAsync(), "CoachVariantCancelTask"));
        SessionBody.Children.Add(actions);
    }

    private async Task ConfirmVariantAsync()
    {
        if (!Current || service is not { } backend || variantPreview is not { } preview || variantBusy) return;
        if (!preview.RequiresAuthorization) return;
        variantBusy = true;
        variantCancelRequested = false;
        variantGenerationActive = true;
        variantPreserve = false;
        BackgroundChanged?.Invoke();
        var src = variantSource;
        try
        {
            var ct = Token;
            var option = variantOption;
            var body = VariantBody(src.MistakeId, src.Knowledge, src.Topic, src.ErrorType);
            if (option?.Mode == "use")
            {
                body["dependency"] = new Dictionary<string, object?>
                {
                    ["mode"] = "use", ["kind"] = "version", ["taskId"] = option.TaskId, ["versionId"] = option.VersionId,
                };
                SessionStatus.Text = "正在读取已有版本…";
                var used = await backend.TaskVariantSubmit(body, ct);
                if (!Current || ct.IsCancellationRequested) return;
                if (used.Task?.Result is { } reusedSession)
                {
                    variantTaskId = used.Task.Id;
                    ShowVariantSession(reusedSession);
                }
                else ShowVariantError("所选版本暂无可用结果，请重新选择。");
                EndVariantGeneration(notify: false, isError: used.Task?.Result == null, keepResult: false);
                return;
            }
            if (option?.Mode == "wait" && option.Kind == "task")
            {
                body["dependency"] = new Dictionary<string, object?>
                {
                    ["mode"] = "wait", ["kind"] = "task", ["taskId"] = option.TaskId,
                };
                SessionStatus.Text = "正在登记等待…";
                var waiting = await backend.TaskVariantSubmit(body, ct);
                if (!Current || ct.IsCancellationRequested) return;
                if (waiting.Waiter is { } waiter) { variantWaiterId = waiter.Id; await WaitForWaiterAsync(waiter, ct); }
                else if (waiting.Task?.Result is { } readySession)
                {
                    ShowVariantSession(readySession);
                    EndVariantGeneration(notify: false, isError: false, keepResult: false);
                }
                else
                {
                    ShowVariantError("等待登记失败，请重新选择。");
                    EndVariantGeneration(notify: false, isError: true, keepResult: false);
                }
                return;
            }
            // 直接生成，或等待本次诊断：等待诊断的授权指纹绑定依赖，须按依赖重新预览后再确认授权。
            var previewForAuth = preview;
            if (option?.Mode == "wait" && option.Kind == "diagnosis")
            {
                body["dependency"] = new Dictionary<string, object?>
                {
                    ["mode"] = "wait", ["kind"] = "diagnosis", ["jobId"] = option.JobId, ["itemId"] = option.ItemId,
                };
                SessionStatus.Text = "正在读取等待诊断的发送说明…";
                previewForAuth = await backend.TaskVariantPreview(body, ct);
                if (!Current || ct.IsCancellationRequested) return;
                variantPreview = previewForAuth;
            }
            SessionStatus.Text = "正在创建授权…";
            var authBody = new Dictionary<string, object?>(body)
            {
                ["confirm"] = true,
                ["fingerprint"] = previewForAuth.Fingerprint,
            };
            var auth = await backend.TaskVariantAuthorize(authBody, ct);
            if (!Current || ct.IsCancellationRequested) return;
            if (!auth.Authorized || string.IsNullOrEmpty(auth.AuthorizationId))
            {
                RenderVariantLocalNotice(string.IsNullOrWhiteSpace(auth.Message)
                    ? "本题型使用本地模板生成，不调用模型，不产生费用。" : auth.Message);
                await LoadTemplateVariantAsync(src.MistakeId, src.Knowledge, src.Topic, src.ErrorType, ct);
                EndVariantGeneration(notify: false, isError: false, keepResult: false);
                return;
            }
            SessionStatus.Text = "正在提交生成任务…";
            body["authorizationId"] = auth.AuthorizationId;
            body["submissionId"] = Guid.NewGuid().ToString("N");
            body["newVersion"] = false;
            variantTaskId = "";
            var submit = await backend.TaskVariantSubmit(body, ct);
            if (!Current || ct.IsCancellationRequested) return;
            if (submit.Waiting && submit.Waiter is { } w) { variantWaiterId = w.Id; await WaitForWaiterAsync(w, ct); return; }
            if (submit.Task is not { } task)
            {
                ShowVariantError("提交后未返回任务，请稍后重试。");
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            variantTaskId = task.Id;
            VariantPhase = "running";
            variantRunningText = null;
            RenderVariantRunning(task);
            await PollVariantTaskAsync(task.Id, ct);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            if (Current) ShowVariantError(ex.Message);
            if (variantGenerationActive) EndVariantGeneration(notify: true, isError: true, keepResult: true);
        }
        catch (OperationCanceledException) { }
        finally { variantBusy = false; }
    }

    private async Task PollVariantTaskAsync(string taskId, CancellationToken ct)
    {
        if (service is not { } backend) return;
        while (!ct.IsCancellationRequested && variantGenerationActive && variantTaskId == taskId)
        {
            await Task.Delay(300, ct);
            if (variantCancelRequested || variantTaskId != taskId) return;
            Round2TaskView task;
            try { task = await backend.TaskGet(taskId, ct); }
            catch (AuthRequired ex)
            {
                if (Current) ShowVariantError(ex.Message);
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            catch (ServiceError ex)
            {
                if (variantCancelRequested || variantTaskId != taskId) return;
                // 临时查询失败不能清掉任务 id：服务端任务仍在排队/运行，保留跟踪并退避重试。
                if (Current) SessionStatus.Text = "暂时无法读取任务状态，任务仍在后台，稍后自动重试：" + ex.Message;
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            if (!variantGenerationActive || variantCancelRequested || variantTaskId != taskId || ct.IsCancellationRequested) return;
            if (task.State == "completed")
            {
                variantTaskId = "";
                if (task.Result is { } session) ShowVariantSession(session);
                else ShowVariantError("任务已完成，但没有返回可用的变式题。");
                EndVariantGeneration(notify: true, isError: task.Result == null, keepResult: true);
                return;
            }
            if (task.State == "cancelled")
            {
                variantTaskId = "";
                ShowVariantCancelled();
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            if (task.State == "failed")
            {
                variantTaskId = "";
                ShowVariantError(string.IsNullOrWhiteSpace(task.Error)
                    ? "变式生成未完成，未自动改用本地模板。请稍后重试。" : task.Error);
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            RenderVariantRunning(task);
        }
    }

    private async Task CancelVariantTaskAsync()
    {
        if (service is not { } backend || string.IsNullOrEmpty(variantTaskId)) return;
        var id = variantTaskId;
        SessionStatus.Text = "正在取消生成…";
        try
        {
            var result = await backend.TaskCancel(id, CancellationToken.None);
            variantCancelRequested = true;
            variantTaskId = "";
            if (result?.Task is { State: "completed", Result: { } completed } &&
                (service is null || ReferenceEquals(backend, service)))
            {
                variantCancelRequested = false;
                ShowVariantSession(completed);
                EndVariantGeneration(notify: true, isError: false, keepResult: true);
                return;
            }
            if (!Current) { EndVariantGeneration(notify: false, isError: false, keepResult: false); return; }
            ShowVariantCancelled();
            EndVariantGeneration(notify: false, isError: false, keepResult: false);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            if (Current) SessionStatus.Text = ex.Message;
        }
    }

    private async Task WaitForWaiterAsync(Round2WaiterView waiter, CancellationToken ct)
    {
        if (service is not { } backend) return;
        VariantPhase = "waiting";
        variantWaiterId = waiter.Id;
        var id = waiter.Id;
        SessionTitle.Text = "错题变式训练";
        SessionProgress.Text = "";
        SessionStatus.Text = "";
        variantRunningText = null;
        SessionBody.Children.Clear();
        var card = RowCard();
        var stack = new StackPanel();
        var text = Txt($"等待中：{waiter.Title}", 14, InkBrush, wrap: true);
        stack.Children.Add(text);
        stack.Children.Add(Txt("等待不会占用生成队列；前置任务完成且结果可用时才会继续，失败、取消或被新版本取代时会暂停并说明原因。",
            12.5, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        SessionBody.Children.Add(card);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        actions.Children.Add(Btn("取消等待", "SecondaryCompact", () => _ = CancelWaiterAsync(), "CoachVariantCancelWait"));
        SessionBody.Children.Add(actions);
        while (!ct.IsCancellationRequested && variantGenerationActive && variantWaiterId == id)
        {
            await Task.Delay(300, ct);
            if (variantCancelRequested || variantWaiterId != id) return;
            Round2DependencyList list;
            try { list = await backend.TaskDependencies(waiter.SourceKey.Length > 0 ? waiter.SourceKey : null, ct); }
            catch (AuthRequired ex)
            {
                if (Current) SessionStatus.Text = ex.Message;
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            catch (ServiceError ex)
            {
                if (variantCancelRequested || variantWaiterId != id) return;
                if (Current) SessionStatus.Text = "暂时无法读取等待状态，仍保留等待，稍后自动重试：" + ex.Message;
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            var current = list.Items?.FirstOrDefault(item => item.Id == id);
            if (!variantGenerationActive || variantCancelRequested || variantWaiterId != id || ct.IsCancellationRequested) return;
            if (current == null)
            {
                ShowVariantError("等待记录已不可用，请重新选择。");
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            if (current.State == "released")
            {
                variantWaiterId = "";
                text.Text = "前置步骤已完成，正在读取生成结果…";
                if (string.IsNullOrEmpty(current.TaskId))
                {
                    ShowVariantError("等待已释放，但没有找到对应任务。");
                    EndVariantGeneration(notify: true, isError: true, keepResult: true);
                    return;
                }
                variantTaskId = current.TaskId;
                Round2TaskView task;
                try { task = await backend.TaskGet(current.TaskId, ct); }
                catch (Exception ex) when (ex is ServiceError or AuthRequired)
                {
                    if (Current) ShowVariantError(ex.Message);
                    EndVariantGeneration(notify: true, isError: true, keepResult: true);
                    return;
                }
                if (!variantGenerationActive || variantCancelRequested || variantTaskId != current.TaskId || ct.IsCancellationRequested) return;
                if (task.State == "completed" && task.Result is { } session)
                {
                    variantTaskId = "";
                    ShowVariantSession(session);
                    EndVariantGeneration(notify: true, isError: false, keepResult: true);
                    return;
                }
                variantRunningText = null;
                RenderVariantRunning(task);
                await PollVariantTaskAsync(current.TaskId, ct);
                return;
            }
            if (current.State == "cancelled")
            {
                variantWaiterId = "";
                ShowVariantCancelled();
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
            if (current.State == "paused")
            {
                variantWaiterId = "";
                ShowVariantError(string.IsNullOrWhiteSpace(current.Reason) ? "等待已暂停，未发起后续生成。" : current.Reason);
                EndVariantGeneration(notify: true, isError: true, keepResult: true);
                return;
            }
        }
    }

    private async Task CancelWaiterAsync()
    {
        if (service is not { } backend || string.IsNullOrEmpty(variantWaiterId)) return;
        var id = variantWaiterId;
        SessionStatus.Text = "正在取消等待…";
        try
        {
            var result = await backend.TaskCancelWaiter(id, CancellationToken.None);
            variantWaiterId = "";
            if (result is { Cancelled: false, Waiter.State: "released" } && Current)
            {
                // 用户点取消时前置任务刚好释放：不丢已完成/已排队的原任务，恢复原等待链路由用户继续决定。
                await WaitForWaiterAsync(result.Waiter, Token);
                return;
            }
            if (!Current) { EndVariantGeneration(notify: false, isError: false, keepResult: false); return; }
            ShowVariantCancelled();
            EndVariantGeneration(notify: false, isError: false, keepResult: false);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            if (Current) SessionStatus.Text = ex.Message;
        }
    }

    /// <summary>一次已确认的后台变式操作到达终态；只通知一次，并保留结果供返回恢复。</summary>
    private void EndVariantGeneration(bool notify, bool isError, bool keepResult)
    {
        if (!variantGenerationActive) return;
        variantGenerationActive = false;
        variantPreserve = keepResult;
        BackgroundChanged?.Invoke();
        if (notify) TaskCompleted?.Invoke("variant", "错题变式训练", isError, "", "variant");
    }

    /// <summary>显式停止并退出：取消当前变式任务或等待，取消后不重试、不回退模板。</summary>
    internal async Task CancelBackground()
    {
        var backend = service;
        var taskId = variantTaskId;
        var waiterId = variantWaiterId;
        variantCancelRequested = true;
        variantTaskId = "";
        variantWaiterId = "";
        variantGenerationActive = false;
        variantPreserve = false;
        BackgroundChanged?.Invoke();
        try
        {
            if (backend != null && taskId.Length > 0) await backend.TaskCancel(taskId, CancellationToken.None);
            if (backend != null && waiterId.Length > 0) await backend.TaskCancelWaiter(waiterId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ServiceError or System.Net.Http.HttpRequestException or AuthRequired) { }
        if (Current && flow == SessionFlow.Variant && VariantPhase is "running" or "waiting")
            ShowVariantCancelled();
    }

    internal void ForceClose() => Close(force: true);

    private void AbandonVariantRun()
    {
        var taskId = variantTaskId;
        var waiterId = variantWaiterId;
        variantTaskId = "";
        variantWaiterId = "";
        var wasActive = variantGenerationActive;
        var wasPreserved = variantPreserve;
        variantGenerationActive = false;
        variantPreserve = false;
        if (wasActive || wasPreserved) BackgroundChanged?.Invoke();
        if (service is not { } backend) return;
        if (!string.IsNullOrEmpty(taskId)) _ = CancelVariantQuietlyAsync(backend, taskId, null);
        if (!string.IsNullOrEmpty(waiterId)) _ = CancelVariantQuietlyAsync(backend, null, waiterId);
    }

    private static async Task CancelVariantQuietlyAsync(Backend backend, string? taskId, string? waiterId)
    {
        try
        {
            if (taskId != null) await backend.TaskCancel(taskId, CancellationToken.None);
            if (waiterId != null) await backend.TaskCancelWaiter(waiterId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ServiceError or System.Net.Http.HttpRequestException or AuthRequired) { }
    }

    private void RenderVariantQuestion()
    {
        if (variantSession == null) return;
        var items = variantSession.Items;
        var item = items[variantIndex];
        SessionTitle.Text = "错题变式训练";
        var sourceTag = variantSession.Source switch
        {
            "ai" => " · AI 生成 · 已验证",
            "hybrid" => " · AI + 模板 · 已验证",
            _ => " · 本地模板，不调用模型、不产生费用",
        };
        SessionProgress.Text = $"{variantSession.Knowledge} · 第 {variantIndex + 1}/{items.Length} 题 · 约 {variantSession.Minutes} 分钟{sourceTag}";
        ResetSessionBody();
        SessionBody.Children.Add(QuestionHeader(item));
        var stored = variantAnswers.GetValueOrDefault(item.Id);
        var controls = BuildAnswerControls(item, stored);
        SessionBody.Children.Add(controls.Root);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        if (variantIndex > 0)
        {
            var prev = Btn("上一题", "SecondaryCompact", () =>
            {
                StoreCurrentAnswer(item, controls);
                variantIndex--;
                RenderVariantQuestion();
            }, "CoachVariantPrev");
            prev.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(prev);
        }
        var last = variantIndex == items.Length - 1;
        var next = Btn(last ? "提交答案" : "下一题", "PrimaryCompact", () =>
        {
            StoreCurrentAnswer(item, controls);
            if (last)
            {
                _ = SubmitVariantAsync();
            }
            else
            {
                variantIndex++;
                RenderVariantQuestion();
            }
        }, last ? "CoachVariantSubmit" : "CoachVariantNext");
        actions.Children.Add(next);
        SessionBody.Children.Add(actions);
    }

    private async Task SubmitVariantAsync()
    {
        if (!Current || service is not { } backend || variantSession == null) return;
        var answers = variantSession.Items
            .Select(item => variantAnswers.GetValueOrDefault(item.Id))
            .Select((value, index) => new Dictionary<string, string>
            {
                ["id"] = variantSession.Items[index].Id,
                ["answer"] = value.Answer ?? "",
                ["selfRating"] = value.SelfRating ?? "",
            });
        SessionStatus.Text = "正在判分…";
        try
        {
            var ct = Token;
            var result = await backend.CoachVariantSubmit(variantSession.SessionId, answers, ct);
            if (!Current || ct.IsCancellationRequested) return;
            SessionStatus.Text = "";
            if (result.Home != null) home = result.Home;
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            RenderVariantResult(result);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private void RenderVariantResult(CoachVariantResult result)
    {
        SessionTitle.Text = "变式训练结果";
        SessionProgress.Text = $"{result.Knowledge} · {result.Correct}/{result.Total} 题正确 · {result.Score}%";
        ResetSessionBody();
        SessionBody.Children.Add(ResultSummaryCard(result.Summary, result.Mastery));
        foreach (var item in result.Results)
            SessionBody.Children.Add(ResultItemCard(item));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        if (flow == SessionFlow.Guided)
        {
            actions.Children.Add(Btn("继续今日学习", "PrimaryCompact", () =>
            {
                guidedIndex++;
                _ = ShowGuidedTaskAsync();
            }, "CoachVariantContinue"));
        }
        else
        {
            var back = Btn("返回复习队列", "PrimaryCompact", () => ExitSession("queue"), "CoachVariantBackQueue");
            back.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(back);
            actions.Children.Add(Btn("再练一组", "SecondaryCompact",
                () => _ = StartVariantAsync(null, result.Knowledge, result.Topic, "", false), "CoachVariantAgain"));
        }
        SessionBody.Children.Add(actions);
    }

    // ---------------------------------------------------------------- session: periodic retest

    private async Task StartRetestAsync(bool diagnostic)
    {
        if (!Current || service is not { } backend) return;
        if (!diagnostic)
        {
            ResetSession();
            flow = SessionFlow.Retest;
            BeginSession();
        }
        guidedDiagnostic = diagnostic;
        SessionTitle.Text = diagnostic ? "入门诊断" : "阶段性能力复测";
        SessionProgress.Text = "";
        SessionStatus.Text = "正在按知识点抽题…";
        ResetSessionBody();
        try
        {
            var ct = Token;
            var session = await backend.CoachRetestGenerate(null, 5, ct);
            if (!Current || ct.IsCancellationRequested) return;
            retestSession = session;
            retestIndex = 0;
            retestAnswers.Clear();
            SessionStatus.Text = "";
            RenderRetestQuestion();
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            SessionStatus.Text = ex.Message;
            ResetSessionBody();
            SessionBody.Children.Add(Btn("返回", "SecondaryCompact", () => ExitSession(activeTab)));
        }
        catch (OperationCanceledException) { }
    }

    private void RenderRetestQuestion()
    {
        if (retestSession == null) return;
        var items = retestSession.Items;
        var item = items[retestIndex];
        SessionTitle.Text = retestSession.Title;
        SessionProgress.Text = $"第 {retestIndex + 1}/{items.Length} 题 · 知识点：{item.Knowledge}";
        ResetSessionBody();
        SessionBody.Children.Add(QuestionHeader(item));
        var stored = retestAnswers.GetValueOrDefault(item.Id);
        var controls = BuildAnswerControls(item, stored);
        SessionBody.Children.Add(controls.Root);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        if (retestIndex > 0)
        {
            var prev = Btn("上一题", "SecondaryCompact", () =>
            {
                StoreCurrentAnswer(item, controls);
                retestIndex--;
                RenderRetestQuestion();
            }, "CoachRetestPrev");
            prev.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(prev);
        }
        var last = retestIndex == items.Length - 1;
        var next = Btn(last ? "提交复测" : "下一题", "PrimaryCompact", () =>
        {
            StoreCurrentAnswer(item, controls);
            if (last)
            {
                _ = SubmitRetestAsync();
            }
            else
            {
                retestIndex++;
                RenderRetestQuestion();
            }
        }, last ? "CoachRetestSubmit" : "CoachRetestNext");
        actions.Children.Add(next);
        SessionBody.Children.Add(actions);
    }

    private async Task SubmitRetestAsync()
    {
        if (!Current || service is not { } backend || retestSession == null) return;
        var answers = retestSession.Items
            .Select(item => retestAnswers.GetValueOrDefault(item.Id))
            .Select((value, index) => new Dictionary<string, string>
            {
                ["id"] = retestSession.Items[index].Id,
                ["answer"] = value.Answer ?? "",
                ["selfRating"] = value.SelfRating ?? "",
            });
        SessionStatus.Text = "正在判分并更新掌握度…";
        try
        {
            var ct = Token;
            var result = await backend.CoachRetestSubmit(retestSession.RetestId, answers, ct);
            if (!Current || ct.IsCancellationRequested) return;
            SessionStatus.Text = "";
            if (result.Home != null) home = result.Home;
            if (guidedDiagnostic && flow == SessionFlow.Guided)
            {
                try
                {
                    var updated = await backend.CoachCompleteTask("diagnostic", ct);
                    if (Current && !ct.IsCancellationRequested) home = updated;
                }
                catch (Exception ex) when (ex is ServiceError or AuthRequired) { /* 诊断任务标记失败不阻塞结果展示 */ }
            }
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            RenderRetestResult(result);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private void RenderRetestResult(CoachRetestResult result)
    {
        SessionTitle.Text = guidedDiagnostic ? "入门诊断结果" : "阶段复测结果";
        SessionProgress.Text = $"{result.Correct}/{result.Total} 题正确 · {result.Score}%";
        ResetSessionBody();
        var summaryCard = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt(result.Summary, 14, InkBrush, wrap: true, lineHeight: 23));
        stack.Children.Add(Txt($"下次建议复测：{result.NextRetest}", 12.5, MutedBrush, margin: new Thickness(0, 6, 0, 0)));
        summaryCard.Child = stack;
        SessionBody.Children.Add(summaryCard);

        if (result.Mastery.Length > 0)
        {
            SessionBody.Children.Add(Txt("掌握度变化", 13, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
            foreach (var row in result.Mastery)
                SessionBody.Children.Add(MasteryChangeRow(row));
        }
        if (result.Results.Length > 0)
        {
            SessionBody.Children.Add(Txt("逐题结果", 13, TealBrush, semibold: true, margin: new Thickness(0, 12, 0, 6)));
            foreach (var item in result.Results)
                SessionBody.Children.Add(ResultItemCard(item));
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        if (flow == SessionFlow.Guided)
        {
            actions.Children.Add(Btn("继续今日学习", "PrimaryCompact", () =>
            {
                guidedIndex++;
                _ = ShowGuidedTaskAsync();
            }, "CoachRetestContinue"));
        }
        else
        {
            var back = Btn("返回阶段复测", "PrimaryCompact", () => ExitSession("retest"), "CoachRetestBack");
            back.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(back);
            actions.Children.Add(Btn("返回今日", "SecondaryCompact", () => ExitSession("today")));
        }
        SessionBody.Children.Add(actions);
    }

    // ---------------------------------------------------------------- session: daily forgetting review

    private async Task StartDailyAsync(CoachTask task)
    {
        if (!Current || service is not { } backend) return;
        guidedForget = flow == SessionFlow.Guided;
        SessionTitle.Text = task.Title;
        SessionProgress.Text = "";
        SessionStatus.Text = "正在按遗忘曲线出题…";
        ResetSessionBody();
        try
        {
            var ct = Token;
            var session = await backend.CoachDailyGenerate(task.Count > 0 ? (int?)task.Count : null, ct);
            if (!Current || ct.IsCancellationRequested) return;
            dailySession = session;
            dailyIndex = 0;
            dailyAnswers.Clear();
            SessionStatus.Text = "";
            RenderDailyQuestion();
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            SessionStatus.Text = ex.Message;
            ResetSessionBody();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            if (flow == SessionFlow.Guided)
            {
                var skip = Btn("跳过这一步", "PrimaryCompact",
                    () => { guidedIndex++; _ = ShowGuidedTaskAsync(); }, "CoachDailySkip");
                skip.Margin = new Thickness(0, 0, 8, 0);
                actions.Children.Add(skip);
            }
            actions.Children.Add(Btn("返回", "SecondaryCompact", () => ExitSession(activeTab), "CoachDailyBack"));
            SessionBody.Children.Add(actions);
        }
        catch (OperationCanceledException) { }
    }

    private void RenderDailyQuestion()
    {
        if (dailySession == null || dailySession.Items.Length == 0) return;
        var items = dailySession.Items;
        var item = items[dailyIndex];
        SessionTitle.Text = dailySession.Title;
        SessionProgress.Text = $"第 {dailyIndex + 1}/{items.Length} 题 · 知识点：{item.Knowledge} · 约 {dailySession.Minutes} 分钟";
        ResetSessionBody();
        if (dailyIndex == 0)
        {
            if (dailySession.Scope.Length > 0)
                SessionBody.Children.Add(Txt("今天最容易忘掉的知识点：" + string.Join("、", dailySession.Scope),
                    13, InkBrush, wrap: true));
            if (dailySession.Note.Length > 0)
                SessionBody.Children.Add(Txt(dailySession.Note, 12.5, MutedBrush, wrap: true,
                    margin: new Thickness(0, 4, 0, 12)));
        }
        SessionBody.Children.Add(QuestionHeader(item));
        var stored = dailyAnswers.GetValueOrDefault(item.Id);
        var controls = BuildAnswerControls(item, stored);
        SessionBody.Children.Add(controls.Root);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        if (dailyIndex > 0)
        {
            var prev = Btn("上一题", "SecondaryCompact", () =>
            {
                StoreCurrentAnswer(item, controls);
                dailyIndex--;
                RenderDailyQuestion();
            }, "CoachDailyPrev");
            prev.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(prev);
        }
        var last = dailyIndex == items.Length - 1;
        var next = Btn(last ? "提交答案" : "下一题", "PrimaryCompact", () =>
        {
            StoreCurrentAnswer(item, controls);
            if (last)
            {
                _ = SubmitDailyAsync();
            }
            else
            {
                dailyIndex++;
                RenderDailyQuestion();
            }
        }, last ? "CoachDailySubmit" : "CoachDailyNext");
        actions.Children.Add(next);
        SessionBody.Children.Add(actions);
    }

    private async Task SubmitDailyAsync()
    {
        if (!Current || service is not { } backend || dailySession == null) return;
        var answers = dailySession.Items
            .Select(item => dailyAnswers.GetValueOrDefault(item.Id))
            .Select((value, index) => new Dictionary<string, string>
            {
                ["id"] = dailySession.Items[index].Id,
                ["answer"] = value.Answer ?? "",
                ["selfRating"] = value.SelfRating ?? "",
            });
        SessionStatus.Text = "正在判分并更新记忆强度…";
        try
        {
            var ct = Token;
            var result = await backend.CoachDailySubmit(dailySession.SessionId, answers, ct);
            if (!Current || ct.IsCancellationRequested) return;
            SessionStatus.Text = "";
            if (result.Home != null) home = result.Home;
            RenderToday();
            RenderStatusSafe();
            Changed?.Invoke();
            RenderDailyResult(result);
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired) { SessionStatus.Text = ex.Message; }
        catch (OperationCanceledException) { }
    }

    private void RenderDailyResult(CoachDailyResult result)
    {
        SessionTitle.Text = "今日遗忘复习结果";
        SessionProgress.Text = $"{result.Correct}/{result.Total} 题正确 · {result.Score}%";
        ResetSessionBody();
        var summaryCard = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt(result.Summary, 14, InkBrush, wrap: true, lineHeight: 23));
        summaryCard.Child = stack;
        SessionBody.Children.Add(summaryCard);

        if (result.Schedule.Length > 0)
        {
            SessionBody.Children.Add(Txt("记忆强度与下次复习", 13, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
            foreach (var row in result.Schedule)
            {
                var border = new Border
                {
                    Background = Brushes.White, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 7),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var panel = new StackPanel { Orientation = Orientation.Horizontal };
                panel.Children.Add(Txt(row.Knowledge, 13, InkBrush, semibold: true));
                panel.Children.Add(Txt($"记忆强度 {Math.Round(row.Stability, 1)} 天 · 下次复习 {row.Due}（间隔 {row.Interval} 天）",
                    12.5, MutedBrush, margin: new Thickness(8, 0, 0, 0)));
                border.Child = panel;
                SessionBody.Children.Add(border);
            }
        }
        if (result.Mastery.Length > 0)
        {
            SessionBody.Children.Add(Txt("掌握度变化", 13, TealBrush, semibold: true, margin: new Thickness(0, 10, 0, 6)));
            foreach (var row in result.Mastery)
                SessionBody.Children.Add(MasteryChangeRow(row));
        }
        if (result.Results.Length > 0)
        {
            SessionBody.Children.Add(Txt("逐题结果", 13, TealBrush, semibold: true, margin: new Thickness(0, 12, 0, 6)));
            foreach (var item in result.Results)
                SessionBody.Children.Add(ResultItemCard(item));
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        if (flow == SessionFlow.Guided)
        {
            actions.Children.Add(Btn("继续今日学习", "PrimaryCompact", () =>
            {
                guidedIndex++;
                _ = ShowGuidedTaskAsync();
            }, "CoachDailyContinue"));
        }
        else
        {
            actions.Children.Add(Btn("返回今日", "PrimaryCompact", () => ExitSession("today"), "CoachDailyBackToday"));
        }
        SessionBody.Children.Add(actions);
    }

    // ---------------------------------------------------------------- session: shared question UI

    private StackPanel QuestionHeader(CoachVariantItem item)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(Chip(item.Knowledge, "#E4F2EF", "#006C63"));
        if (item.Focus.Length > 0) head.Children.Add(Chip(item.Focus, "#FDF3DE", "#8A5A00", new Thickness(6, 0, 0, 0)));
        head.Children.Add(Chip(item.Type switch { "choice" => "选择题", "selfcheck" => "自评题", _ => "填空题" }, "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        stack.Children.Add(head);
        stack.Children.Add(Txt(item.Stem, 16, InkBrush, wrap: true, lineHeight: 27));
        return stack;
    }

    private sealed class AnswerControls
    {
        public StackPanel Root { get; init; } = new();
        public bool IsSelfCheck { get; init; }
        public bool IsChoice { get; init; }
    }

    private AnswerControls BuildAnswerControls(CoachVariantItem item, (string Answer, string SelfRating) stored)
    {
        var root = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        answerBox = null;
        choiceButtons = null;
        pendingSelfRating = stored.SelfRating ?? "";
        selfReferencePanel = null;

        if (item.Type == "choice")
        {
            choiceButtons = new List<RadioButton>();
            var group = "coach_" + Guid.NewGuid().ToString("N");
            var options = item.Options ?? Array.Empty<string>();
            var letters = new[] { "A", "B", "C", "D", "E", "F" };
            for (var i = 0; i < options.Length; i++)
            {
                var letter = i < letters.Length ? letters[i] : ((char)('A' + i)).ToString();
                var radio = new RadioButton
                {
                    Content = $"{letter}.  {options[i]}",
                    GroupName = group,
                    FontSize = 14.5,
                    Margin = new Thickness(0, 0, 0, 8),
                    Tag = letter,
                    IsChecked = string.Equals(stored.Answer, letter, StringComparison.OrdinalIgnoreCase),
                };
                AutomationProperties.SetAutomationId(radio, "CoachChoice_" + letter);
                AutomationProperties.SetName(radio, $"{letter}. {options[i]}");
                choiceButtons.Add(radio);
                root.Children.Add(radio);
            }
            return new AnswerControls { Root = root, IsChoice = true };
        }

        if (item.Type == "selfcheck")
        {
            root.Children.Add(Txt("写下你的解题过程或关键步骤（仅自己对照，不会上传评分）：", 12.5, MutedBrush, margin: new Thickness(0, 0, 0, 6)));
            answerBox = new TextBox
            {
                Style = (Style)FindResource("FieldTextBox"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 100,
                MaxLength = 2000,
                Text = stored.Answer ?? "",
            };
            AutomationProperties.SetAutomationId(answerBox, "CoachAnswerInput");
            AutomationProperties.SetName(answerBox, "解题过程（仅自己对照）");
            root.Children.Add(answerBox);
            selfReferencePanel = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
            var referenceText = (item.Reference ?? "").Trim();
            if (referenceText.Length == 0)
                referenceText = "暂无参考答案，请对照课堂笔记或教材自评。";
            var referenceCard = new Border
            {
                Background = ChipBrush,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(13, 10, 13, 11),
            };
            var referenceStack = new StackPanel();
            referenceStack.Children.Add(Txt("参考答案", 12.5, TealBrush, semibold: true));
            var referenceBlock = Txt(referenceText, 13.5, InkBrush, wrap: true, lineHeight: 22,
                margin: new Thickness(0, 4, 0, 0));
            AutomationProperties.SetAutomationId(referenceBlock, "CoachReferenceText");
            AutomationProperties.SetName(referenceBlock, "参考答案：" + referenceText);
            referenceStack.Children.Add(referenceBlock);
            referenceCard.Child = referenceStack;
            selfReferencePanel.Children.Add(referenceCard);
            Button? reveal = null;
            reveal = Btn("查看参考答案并自评", "SecondaryCompact", () =>
            {
                selfReferencePanel.Visibility = Visibility.Visible;
                if (reveal != null) reveal.Visibility = Visibility.Collapsed;
            }, "CoachShowReference");
            reveal.HorizontalAlignment = HorizontalAlignment.Left;
            reveal.Margin = new Thickness(0, 10, 0, 0);
            root.Children.Add(reveal);
            root.Children.Add(selfReferencePanel);
            var prompt = Txt("对照参考答案后，如实选择一个自评结果：", 12.5, MutedBrush, margin: new Thickness(0, 12, 0, 6));
            root.Children.Add(prompt);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (rating, label) in new[] { ("correct", "做对了"), ("partial", "部分正确"), ("wrong", "没做对") })
            {
                var choice = new RadioButton
                {
                    Content = label,
                    GroupName = "self_" + item.Id,
                    FontSize = 13.5,
                    Margin = new Thickness(0, 0, 16, 0),
                    Tag = rating,
                    IsChecked = pendingSelfRating == rating,
                };
                AutomationProperties.SetAutomationId(choice, "CoachSelfRate_" + rating);
                AutomationProperties.SetName(choice, label);
                choice.Checked += (_, _) => pendingSelfRating = rating;
                row.Children.Add(choice);
            }
            root.Children.Add(row);
            return new AnswerControls { Root = root, IsSelfCheck = true };
        }

        answerBox = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            Height = 44,
            MaxLength = 2000,
            FontSize = 15,
            Text = stored.Answer ?? "",
            ToolTip = "填写答案；多个解用逗号隔开，例如 x = 4 或 1,2",
        };
        AutomationProperties.SetAutomationId(answerBox, "CoachAnswerInput");
        AutomationProperties.SetName(answerBox, "填写答案");
        root.Children.Add(answerBox);
        root.Children.Add(Txt("填写答案（可写 x = 4，多个解用逗号隔开），提交后立即判分并给出解析。", 12, MutedBrush, margin: new Thickness(0, 6, 0, 0)));
        return new AnswerControls { Root = root };
    }

    private void StoreCurrentAnswer(CoachVariantItem item, AnswerControls controls)
    {
        var answer = "";
        if (controls.IsChoice)
        {
            answer = choiceButtons?.FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "";
        }
        else if (answerBox != null)
        {
            answer = answerBox.Text.Trim();
        }
        var rating = controls.IsSelfCheck ? pendingSelfRating : "";
        Dictionary<string, (string Answer, string SelfRating)> target;
        if (flow == SessionFlow.Guided && guidedForget) target = dailyAnswers;
        else if (flow == SessionFlow.Retest || (flow == SessionFlow.Guided && guidedDiagnostic)) target = retestAnswers;
        else target = variantAnswers;
        target[item.Id] = (answer, rating);
    }

    private Border ResultSummaryCard(string summary, CoachMasteryChange? mastery)
    {
        var card = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt(summary, 14, InkBrush, wrap: true, lineHeight: 23));
        if (mastery != null) stack.Children.Add(MasteryChangeRow(mastery));
        card.Child = stack;
        return card;
    }

    private Border MasteryChangeRow(CoachMasteryChange row)
    {
        var border = new Border
        {
            Background = Brushes.White, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 7),
            Margin = new Thickness(0, 8, 0, 0),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(Txt(row.Knowledge, 13, InkBrush, semibold: true));
        var before = row.Before is double b ? Math.Round(b * 100) + "%" : "未记录";
        panel.Children.Add(Txt($"  {before} → {Math.Round(row.After * 100)}%", 13, InkBrush, margin: new Thickness(6, 0, 0, 0)));
        var color = row.Delta > 0 ? GreenBrush : row.Delta < 0 ? WarnBrush : MutedBrush;
        var delta = (row.Delta >= 0 ? "+" : "") + Math.Round(row.Delta * 100) + "%";
        panel.Children.Add(Txt(delta, 13, color, semibold: true, margin: new Thickness(8, 0, 0, 0)));
        border.Child = panel;
        return border;
    }

    private Border ResultItemCard(CoachVariantResultItem item)
    {
        var card = RowCard();
        var stack = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var (bg, fg, label) = item.Verdict switch
        {
            "correct" => ("#E8F5EE", "#1F6B45", "正确"),
            "partial" => ("#FDF3DE", "#8A5A00", "部分正确"),
            _ => ("#FBEDE8", "#B4432F", "错误"),
        };
        head.Children.Add(Chip(label, bg, fg));
        if (item.Knowledge.Length > 0) head.Children.Add(Chip(item.Knowledge, "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        if (item.Focus.Length > 0) head.Children.Add(Chip(item.Focus, "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));
        stack.Children.Add(head);
        stack.Children.Add(Txt(item.Stem, 14, InkBrush, wrap: true, margin: new Thickness(0, 7, 0, 0)));
        var your = item.YourAnswer.Length > 0 ? item.YourAnswer : "（未作答）";
        AddLabelValue(stack, "你的答案：", your);
        if (item.Answer.Length > 0) AddLabelValue(stack, "参考答案：", item.Answer);
        if (item.Explanation.Length > 0) AddLabelValue(stack, "解析：", item.Explanation);
        // 只有确定性判分判错的自由文本答案才提供第二层 AI 复核（模型调用数学工具核验）；
        // 数学上可判定的错误直接由确定性判分负责，不在这里重复调用模型。
        if (item.Type == "fill" && !item.Correct && !string.IsNullOrWhiteSpace(item.YourAnswer) &&
            (item.Method == "text" || item.Method.Length == 0) &&
            !string.IsNullOrWhiteSpace(modelId) && service is { Offline: false })
        {
            var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            Button? reviewButton = null;
            reviewButton = Btn("AI 复核这道题", "SecondaryCompact",
                () => _ = ReviewAnswerAsync(item, panel, reviewButton!), "CoachAiReview");
            panel.Children.Add(reviewButton);
            stack.Children.Add(panel);
        }
        card.Child = stack;
        return card;
    }

    private async Task ReviewAnswerAsync(CoachVariantResultItem item, StackPanel panel, Button button)
    {
        if (!Current || service is not { } backend || string.IsNullOrWhiteSpace(modelId)) return;
        button.IsEnabled = false;
        var status = Txt("正在请模型调用数学工具复核…", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0));
        panel.Children.Add(status);
        try
        {
            var ct = Token;
            var accept = item.Reference.Length > 0 && item.Reference != item.Answer
                ? new[] { item.Answer, item.Reference }
                : new[] { item.Answer };
            var result = await backend.CoachGradeReview(item.Stem, item.Answer, accept, item.YourAnswer,
                item.Type, item.Knowledge, modelId!, effort, ct);
            if (!Current || ct.IsCancellationRequested) return;
            panel.Children.Remove(status);
            var text = result == null
                ? "AI 复核暂时不可用，已保留原来的确定性判分。"
                : result.Source == "ai-tool"
                    ? $"AI 复核意见：{VerdictLabel(result.Verdict)}（{result.Reason}）"
                    : $"确定性判分已给出结论：{VerdictLabel(result.Verdict)}（{result.Reason}）";
            var block = Txt(text, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 6, 0, 0));
            AutomationProperties.SetAutomationId(block, "CoachAiReviewResult");
            panel.Children.Add(block);
            button.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired)
        {
            panel.Children.Remove(status);
            panel.Children.Add(Txt(ex.Message, 12.5, AmberInk, wrap: true, margin: new Thickness(0, 6, 0, 0)));
            button.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
    }

    private static string VerdictLabel(string verdict) => verdict switch
    {
        "correct" => "正确",
        "partial" => "部分正确",
        _ => "错误",
    };

    // ---------------------------------------------------------------- session: lifecycle & helpers

    private void BeginSession()
    {
        CollapseGrowthRemindersForNewTask();
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        sessionCts = closed != null ? CancellationTokenSource.CreateLinkedTokenSource(closed.Token) : new CancellationTokenSource();
        SessionPanel.Visibility = Visibility.Visible;
        ContentScroll.Visibility = Visibility.Collapsed;
        SessionStatus.Text = "";
        suppressSessionReveal = true;
        SessionBody.Children.Clear();
        SessionScroll.ScrollToTop();
        Motion.Enter(SessionPanel, 10, Motion.Page);
    }

    /// <summary>
    /// Clears the session body and reveals the replacement content once layout catches up. The
    /// first render after <see cref="BeginSession"/> is covered by the panel entrance itself.
    /// </summary>
    private void ResetSessionBody()
    {
        SessionBody.Children.Clear();
        if (suppressSessionReveal)
        {
            suppressSessionReveal = false;
            return;
        }
        if (sessionRevealPending || !Motion.Enabled || !IsLoaded || SessionPanel.Visibility != Visibility.Visible) return;
        sessionRevealPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            sessionRevealPending = false;
            if (!IsLoaded || SessionPanel.Visibility != Visibility.Visible || SessionBody.Children.Count == 0) return;
            Motion.Enter(SessionBody, 7, Motion.Page);
        }));
    }

    private void ResetSession()
    {
        // 离开会话时，仍在运行/等待的变式任务要显式取消，绝不在后台无人查看时继续调用模型。
        AbandonVariantRun();
        variantPreview = null;
        variantChoices = null;
        variantOption = null;
        variantSource = (null, null, null, null);
        variantTaskId = "";
        variantWaiterId = "";
        variantBusy = false;
        variantCancelRequested = false;
        variantRunningText = null;
        VariantPhase = "";
        flow = SessionFlow.None;
        guidedTasks = new List<CoachTask>();
        guidedIndex = 0;
        guidedDiagnostic = false;
        guidedForget = false;
        reviewRevealed = false;
        reviewCards = new List<CoachQueueItem>();
        reviewCardIndex = 0;
        variantSession = null;
        variantIndex = 0;
        variantAnswers.Clear();
        retestSession = null;
        retestIndex = 0;
        retestAnswers.Clear();
        dailySession = null;
        dailyIndex = 0;
        dailyAnswers.Clear();
        answerBox = null;
        choiceButtons = null;
        pendingSelfRating = "";
        selfReferencePanel = null;
    }

    private void HideSession()
    {
        SessionPanel.Visibility = Visibility.Collapsed;
        suppressSessionReveal = false;
        SessionBody.Children.Clear();
        SessionTitle.Text = "";
        SessionProgress.Text = "";
        SessionStatus.Text = "";
    }

    private void SessionExitClick(object sender, RoutedEventArgs e) => ExitSession(activeTab);

    private void ExitSessionInternal(bool reload)
    {
        if (SessionPanel.Visibility != Visibility.Visible) return;
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        sessionCts = null;
        ResetSession();
        HideSession();
        if (ContentScroll.Visibility != Visibility.Visible && home != null)
            ContentScroll.Visibility = Visibility.Visible;
        if (reload) Reload();
    }

    private void ExitSession(string tab)
    {
        activeTab = NormalizeTab(tab);
        ExitSessionInternal(reload: true);
        ShowActiveTab();
    }

    private void ShowCompletion()
    {
        SessionTitle.Text = "今天的学习完成了";
        SessionProgress.Text = home != null ? $"{home.Done}/{home.Total} 项任务" : "";
        ResetSessionBody();
        var card = new Border
        {
            Background = ChipBrush, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 14),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt(home?.Headline ?? "今天的学习任务已经完成。", 16, InkBrush, semibold: true, wrap: true));
        if (home != null && home.Insight.Length > 0)
            stack.Children.Add(Txt(home.Insight, 13, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        SessionBody.Children.Add(card);

        if (home != null && home.Tasks.Length > 0)
        {
            SessionBody.Children.Add(Txt("今日完成情况", 13, TealBrush, semibold: true, margin: new Thickness(0, 14, 0, 6)));
            foreach (var task in home.Tasks)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 5) };
                row.Children.Add(Txt(task.Done ? "✓" : "○", 13, task.Done ? GreenBrush : MutedBrush, margin: new Thickness(0, 0, 8, 0)));
                row.Children.Add(Txt($"{task.Minutes} 分钟 · {task.Title}", 13.5, task.Done ? InkBrush : MutedBrush));
                SessionBody.Children.Add(row);
            }
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        var ask = Btn("自由提问", "SecondaryCompact", () => AskRequested?.Invoke("根据我今天的复习和变式训练情况，帮我总结一下今天的学习，并给我出一道拔高题。"), "CoachCompletionAsk");
        ask.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(ask);
        actions.Children.Add(Btn("返回今日", "PrimaryCompact", () => ExitSession("today"), "CoachCompletionBack"));
        SessionBody.Children.Add(actions);
    }

    private void RenderStatusSafe()
    {
        CoachStatus.Text = BuildStatusText();
    }

    // ---------------------------------------------------------------- small helpers

    private static Brush Hex(string value) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));

    private static Brush RiskBg(double risk) => risk >= 0.65 ? WarnSoft : risk >= 0.4 ? AmberBrush : GreenSoft;
    private static Brush RiskInk(double risk) => risk >= 0.65 ? WarnBrush : risk >= 0.4 ? AmberInk : GreenBrush;
    private static string RiskLevelLabel(string level) => level switch { "high" => "高", "medium" => "中", _ => "低" };
    private static string ConfidenceLabel(string confidence) => confidence switch
    {
        "high" => "置信 高", "medium" => "置信 中", _ => "置信 低",
    };
    private static string ConfidenceBg(string confidence) => confidence switch
    {
        "high" => "#E8F5EE", "medium" => "#FDF3DE", _ => "#EEF1F2",
    };
    private static string ConfidenceInk(string confidence) => confidence switch
    {
        "high" => "#1F6B45", "medium" => "#8A5A00", _ => "#5B727B",
    };
    private static string DifficultyLabel(double difficulty) =>
        difficulty < 0.35 ? "基础" : difficulty <= 0.65 ? "中档" : "挑战";
    private static Brush StatusBg(string status) => status switch
    {
        "mastered" => GreenSoft,
        "learning" => ChipBrush,
        "weak" => AmberBrush,
        _ => NeutralBrush,
    };
    private static Brush StatusInk(string status) => status switch
    {
        "mastered" => GreenBrush,
        "learning" => TealBrush,
        "weak" => AmberInk,
        _ => MutedBrush,
    };

    private static Border RowCard() => new()
    {
        Background = RowBrush,
        BorderBrush = LineBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(13, 10, 13, 11),
        Margin = new Thickness(0, 0, 0, 8),
    };

    private static TextBlock Txt(string text, double size, Brush brush, bool wrap = false, bool semibold = false,
        Thickness? margin = null, double? lineHeight = null)
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            Foreground = brush,
            FontWeight = semibold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Margin = margin ?? new Thickness(0),
            LineHeight = lineHeight ?? double.NaN,
            LineStackingStrategy = lineHeight.HasValue ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Border Chip(string text, string background, string foreground, Thickness? margin = null)
    {
        return Chip(text, Hex(background), Hex(foreground), margin);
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

    private Button Btn(string text, string styleKey, Action click, string? automationId = null)
    {
        var button = new Button { Content = text, Style = (Style)FindResource(styleKey) };
        if (automationId != null) AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private static void AddLabelValue(StackPanel stack, string label, string value)
    {
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            Margin = new Thickness(0, 6, 0, 0),
            LineHeight = 22,
        };
        block.Inlines.Add(new Run(label) { Foreground = MutedBrush, FontSize = 12 });
        block.Inlines.Add(new Run(value) { Foreground = InkBrush, FontSize = 13.5 });
        stack.Children.Add(block);
    }
}
