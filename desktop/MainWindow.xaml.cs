using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace FinEduApp;

internal record Mode(string Code, string Name, string Question, string Example, bool TeacherOnly = false, bool StudentOnly = false)
{
    public string DisplayName(string? owner) => Code == "tutor" && owner == "teacher" ? "备课讨论" : Name;
}

internal sealed class ChatMessage(string role, string text, string state = "normal", string attachments = "") : INotifyPropertyChanged
{
    private string content = text;
    private string reasoning = "";
    private string status = state;
    private bool failed;

    public string Role { get; } = role;
    /// <summary>Display-only summary of attachments sent with this user message (history stays text-only).</summary>
    public string Attachments { get; } = attachments;
    public string Time { get; private set; } = DateTime.Now.ToString("HH:mm");
    public void MarkAnswered()
    {
        Time = DateTime.Now.ToString("HH:mm");
        Changed(nameof(Time));
    }
    public string Text { get => content; set { if (content == value) return; content = value; Changed(nameof(Text)); } }
    /// <summary>The optional thinking chain that produced this answer; empty when none was returned.</summary>
    public string Reasoning { get => reasoning; set { if (reasoning == value) return; reasoning = value; Changed(nameof(Reasoning)); } }
    public string State { get => status; set { if (status == value) return; status = value; Changed(nameof(State)); } }
    /// <summary>A question whose turn failed or was cancelled; excluded from later history.</summary>
    public bool Failed { get => failed; set { if (failed == value) return; failed = value; Changed(nameof(Failed)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}

internal sealed class Entry(Mode mode, string prompt, string? owner) : INotifyPropertyChanged
{
    public bool Local { get; init; }
    public string? Owner { get; } = owner;
    private JobInfo info = new("", "sending", "", "");
    private string? customTitle;

    public Mode Mode { get; } = mode;
    public bool IsConversation => Mode.Code is "tutor" or "coach";
    public string Prompt { get; } = prompt;
    public ObservableCollection<ChatMessage> Messages { get; } = [];
    public ChatMessage? Pending { get; set; }
    public ChatMessage? PendingUser { get; set; }
    public bool Dropped { get; set; }
    /// <summary>Local files produced for a completed quiz job ("text + file delivery").</summary>
    public DeliveryPackage? Delivery { get; set; }
    public string Title => !string.IsNullOrWhiteSpace(customTitle) ? customTitle! : Prompt.ReplaceLineEndings(" ");
    public string Caption { get; } = $"{mode.DisplayName(owner)} · {DateTime.Now:HH:mm}";
    public JobInfo Info => info;
    public WorkflowStep[]? LastWorkflow { get; private set; }
    public bool AutoDelegate { get; set; }
    public CoachAccess Access { get; set; }
    public bool AutoWriteThisTurn { get; set; }
    public bool DraftDeferred { get; set; }
    public bool DecidingDraft { get; set; }
    public bool AutomaticSave { get; set; }
    public string? DraftResult { get; set; }
    public bool DraftError { get; set; }
    private string? suggestion;
    private string? suggestionJobId;
    private bool suggestionClosed;
    /// <summary>The single smart input suggestion for this turn (memory only, never persisted).</summary>
    public string? Suggestion => suggestion;
    public string? SuggestionJobId => suggestionJobId;
    public bool SuggestionClosed => suggestionClosed;
    public void SetSuggestion(string? text, string jobId)
    {
        suggestion = text;
        suggestionJobId = jobId;
        suggestionClosed = false;
    }
    public void AcceptSuggestion()
    {
        suggestion = null;
        suggestionClosed = true;
    }
    public void DismissSuggestion()
    {
        suggestion = null;
        suggestionClosed = true;
    }
    public void ClearSuggestion()
    {
        suggestion = null;
        suggestionJobId = null;
        suggestionClosed = false;
    }
    public void ClearDrafts() => info = info with { Drafts = null };
    public bool Active => info.State is "sending" or "queued" or "running";
    public string Label => info.State switch
    {
        "sending" => "提交中", "queued" => "排队中", "running" => "生成中",
        "completed" => "已完成", "cancelled" => "已取消", _ => "失败"
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Update(JobInfo value)
    {
        if (!Active) return; // An older poll must not undo a cancellation.
        info = value;
        if (value.Steps is { Length: > 0 }) LastWorkflow = value.Steps;
        else if (value.State == "failed" && LastWorkflow?.Any(s => s.State is "queued" or "running") == true)
            LastWorkflow = LastWorkflow.Select(s => s.State is "queued" or "running" ? s with { State = "failed" } : s).ToArray();
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    /// <summary>Starts a new turn in an existing tutor conversation (the entry was completed).</summary>
    public void BeginTurn()
    {
        DraftDeferred = DraftError = false;
        DraftResult = null;
        ClearSuggestion();
        info = new("", "sending", "", "");
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    public void Rename(string title)
    {
        customTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        PropertyChanged?.Invoke(this, new(nameof(Title)));
    }
}

public partial class MainWindow : Window
{
    private const int MaxEntries = 100;
    private const int MaxActiveTasks = 15;
    // Must stay within backend/api.py: history <= 24 items, each <= 8000 chars,
    // prompt + history <= 28000 chars (POST /jobs body cap 200000 bytes).
    private const int MaxHistoryMessages = 24;
    private const int MaxHistoryMessageChars = 8000;
    private const int MaxHistoryChars = 20000;

    private static readonly Mode[] Options = [
        new("tutor", "备课讨论", "想讨论哪节课？", "准备给初二学生讲一次函数。怎样用一个生活情境导入，让学生自己发现两个量之间的关系？", TeacherOnly: true),
        new("coach", "学习教练", "今天想弄懂什么？", "请用初中生能理解的例子，解释单利与复利的区别，并用 1000 元、年利率 3% 演示三年后的结果。", StudentOnly: true),
        new("lesson", "备课设计", "这节课要教什么？", "为高一学生设计一节 45 分钟的概率入门课，以抽签游戏导入，包含分组活动和随堂评价。", TeacherOnly: true),
        new("quiz", "练习生成", "想练习哪些知识点？", "为初二学生设计 5 道一次函数练习题，难度递增，包含一道生活应用题，答案与题目分开。"),
        new("review", "作业点评", "贴入原题和学生的作答", "原题：解方程 2(x - 3) = 8。学生作答：2x - 3 = 8，所以 x = 5.5。请指出出错步骤，并提供一道巩固练习。"),
    ];
    private readonly Backend service;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ObservableCollection<Entry> entries = [];
    private readonly AppMeta meta = AppMeta.Load();
    private readonly TranslateTransform modeTextOffset = new();
    private ModelInfo[] models = [];
    private ModelInfo? selectedModel;
    private string selectedEffort = "none";
    private string modelNotice = "";
    private bool modelNoticeIsError;
    private bool modelBusy;
    private bool modelCanRefresh;
    private int modelLoad;
    private Status? status;
    private bool teacher;
    private string? activeAccount;
    // The login dialog can replace the backend token before the main view has rebound.
    private bool AccountCurrent => activeAccount != null && activeAccount == service.Username && !service.AuthLost;
    private bool ActiveStudent => AccountCurrent && service.IsStudent;
    private bool Owns(Entry entry) => AccountCurrent && entry.Owner == activeAccount && entry.Local == service.Offline;
    private Mode mode = Options[0];
    private Entry? Selected => History.SelectedItem is Entry entry && entry.Owner == activeAccount ? entry : null;
    private StudyReminders? reminders;
    private readonly DispatcherTimer reminderTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer offlineTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int offlineGeneration, offlineTicks;
    private bool checkingLease;
    private SuggestionSettings suggestionSettings = new(true);
    private string displayedSuggestion = "";
    private bool suggestionHiding;
    private int suggestionAnimation;
    private const int MaxAttachments = 4;
    private const long MaxAttachmentBytes = 8 * 1024 * 1024;
    private readonly ObservableCollection<PendingAttachment> pendingAttachments = [];
    private readonly ApiMultimodalGateway onlineMultimodal = new();
    private readonly OfflineLocalMultimodalGateway offlineMultimodal = new();
    private bool uploadingAttachments;
    /// <summary>Offline sessions use the reserved local-model gateway; online uses API-reported capabilities.</summary>
    private IMultimodalGateway Multimodal => service.Offline ? offlineMultimodal : onlineMultimodal;

    private bool LessonDiscussion => teacher && mode.Code == "tutor";
    /// <summary>教师备课讨论与学生学习教练都是多轮对话模式。</summary>
    private bool Conversational => mode.Code is "tutor" or "coach";
    private bool WorkflowAvailable => !service.Offline && AccountCurrent && CanShow(mode) &&
        (Conversational || mode.Code == "lesson");
    /// <summary>True when the composer is asking a follow-up inside the selected conversation.</summary>
    private bool Following => Conversational && Selected is { IsConversation: true };
    private bool FollowingActive => Conversational && Selected is { IsConversation: true, Active: true };

    internal MainWindow(Backend service, Status status)
    {
        this.service = service;
        this.status = status;
        InitializeComponent();
        AttachmentList.ItemsSource = pendingAttachments;
        suggestionSettings = SuggestionSettings.Load();
        Prompt.AddHandler(TextCompositionManager.PreviewTextInputStartEvent,
            new TextCompositionEventHandler(SuggestionCompositionStarted), true);
        Prompt.SizeChanged += (_, _) =>
        {
            if (SuggestionLayer.Visibility == Visibility.Visible) ApplySuggestionMetrics();
        };
        PermissionMenu.IsVisibleChanged += (_, _) => UpdateSuggestionView(immediate: true);
        PermissionCard.IsVisibleChanged += (_, _) => UpdateSuggestionView(immediate: true);
        PermissionMenu.Changed += SetPermissions;
        PermissionMenu.Dismissed += ClosePermissions;
        Deactivated += (_, _) => ClosePermissions();
        PreviewMouseDown += (_, _) =>
        {
            if (!PermissionMenu.IsMouseOver && !PermissionPill.IsMouseOver) ClosePermissions();
        };
        TaskArea.SizeChanged += ResizeDraft;
        Composer.SizeChanged += ResizeDraft;
        TaskArea.IsVisibleChanged += (_, _) =>
        {
            if (!TaskArea.IsVisible) { ClosePermissions(); CancelSend(); }
        };
        ApplyMeta();
        FitToWorkArea();
        History.ItemsSource = entries;
        Study.PreviewChanged += text => StudyPreview.Text = text;
        Study.Back += ShowTasks;
        Archive.Back += ShowTasks;
        Sharing.Back += ShowTasks;
        Archive.ReminderChanged += SetReminders;
        reminderTimer.Tick += (_, _) => RefreshReminder();
        reminderTimer.Start();
        offlineTimer.Tick += CheckOfflineLease;
        ModelSelector.DelegationChanged += enabled =>
        {
            CancelSend();
            if (WorkflowAvailable && Selected is { } entry && entry.Mode == mode && entry.Owner == activeAccount)
                entry.AutoDelegate = enabled;
            if (!enabled) Workflow.Visibility = Visibility.Collapsed;
            RefreshWorkflow();
        };
        ModelSelector.WorkflowRequested += () => Workflow.Visibility = Visibility.Visible;
        Workflow.StopRequested += StopJob;
        History.PreviewMouseLeftButtonDown += (_, _) => ShowTasks();
        foreach (var button in new[] { NewTaskButton, SharingButton, Account, Settings })
        {
            button.RenderTransform = new TranslateTransform();
            button.MouseEnter += SidebarButtonHover;
            button.MouseLeave += SidebarButtonHover;
        }
        service.Exited += OnBackendExited;
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
        Question.RenderTransform = Hint.RenderTransform = modeTextOffset;
        TutorMode.IsChecked = true;
        ApplyAccountModes();
        UpdateComposer();
        Render();
        RenderModelMenu();
        RefreshInput();
    }

    private void ApplyMeta()
    {
        if (meta.Name.Length > 0) BrandName.Text = meta.Name;
        var title = BrandName.Text;
        if (meta.Version.Length > 0) title += $" v{meta.Version}";
        if (meta.Description.Length > 0) title += $" · {meta.Description}";
        Title = title;
        if (meta.Codename.Length == 0) return;
        // alpha (amber) and beta (mint) are the recognized release stages; anything else is neutral.
        var (background, border, foreground) = meta.Codename switch
        {
            "alpha" => ("#453523", "#8A6430", "#F5C87A"),
            "beta" => ("#1E4543", "#3F7E75", "#96E6CC"),
            _ => ("#244247", "#3F6066", "#C7DBDC")
        };
        VersionPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
        VersionPill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(border));
        VersionPillText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(foreground));
        VersionPillText.Text = meta.Codename.ToUpperInvariant();
        VersionPill.ToolTip = meta.Version.Length > 0
            ? $"{BrandName.Text} v{meta.Version} · {meta.Codename} 版本"
            : $"{BrandName.Text} · {meta.Codename} 版本";
        VersionPill.Visibility = Visibility.Visible;
    }

    private void FitToWorkArea()
    {
        // A 1160x790 default window must stay fully visible on small screens with high scaling.
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateFrame(VisualTreeHelper.GetDpi(this));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateFrame(newDpi);
    }

    private void UpdateFrame(DpiScale scale)
    {
        // Windows maximizes the outer HWND beyond the work area by the sizing frame.
        if (Content is not FrameworkElement root) return;
        if (WindowState != WindowState.Maximized)
        {
            root.Margin = default;
            return;
        }
        const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;
        uint dpi = (uint)Math.Round(scale.PixelsPerInchX);
        int padding = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        double x = (GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + padding) / scale.DpiScaleX;
        double y = (GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + padding) / scale.DpiScaleY;
        root.Margin = new Thickness(x, y, x, y);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            HeaderStack.BeginAnimation(OpacityProperty, Transition(0.3, 1));
            HistoryArea.BeginAnimation(OpacityProperty, Transition(0, 1));
            SidebarFooter.BeginAnimation(OpacityProperty, Transition(0.15, 1));
        }
        Prompt.Focus();
        await ShowStatusAsync();
    }

    private async Task<bool> ReconnectAsync()
    {
        if (service.AuthLost)
        {
            ClearAccount();
            SetAccountState("登录已失效");
        }
        Account.IsEnabled = Settings.IsEnabled = false;
        try
        {
            // A fresh backend needs a new process session; a live one only needs the account again.
            var auth = status == null ? await service.StartAsync(lifetime.Token)
                                      : await service.AuthState(lifetime.Token);
            if (auth.LoadError)
            {
                service.Stop();
                status = null;
                throw new ServiceError("账户数据不可用，请检查本地账户数据库。");
            }
            if (!auth.Authenticated)
            {
                var dialog = new LoginWindow(service, lifetime.Token, this);
                if (dialog.ShowDialog() != true)
                {
                    service.Stop();
                    status = null;
                    ApplyAccountModes();
                    SetAccountState("未登录");
                    KeyState.Text = "尚未登录，请点击左下角账户重新登录。";
                    EmptyText.Text = "尚未登录，请点击左下角账户重新登录。";
                    return false;
                }
            }
            ApplyAccountModes();
            var next = await service.Status(lifetime.Token);
            if (!AccountCurrent || lifetime.IsCancellationRequested) return false;
            status = next;
            return true;
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            KeyState.Text = ex is ServiceError ? ex.Message : "本地服务启动失败，请检查依赖后重启。";
            EmptyText.Text = "本地服务不可用，点击左下角「设置」重试";
            return false;
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { return false; }
        finally
        {
            Account.IsEnabled = true;
            Settings.IsEnabled = true;
            RefreshInput();
        }
    }

    private void OnBackendExited()
    {
        if (lifetime.IsCancellationRequested || status == null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (lifetime.IsCancellationRequested || status == null) return;
            status = null;
            ClearAccount();
            SetAccountState("未登录");
            Account.IsEnabled = true;
            Settings.IsEnabled = true;
            KeyState.Text = "本地服务已断开，点击「设置」重试或重启应用。";
        });
    }

    private void ClearAccount()
    {
        ResetOfflineDisplay();
        activeAccount = null;
        ResetAccountView();
        History.Items.Refresh();
        Study.Connect(null, lifetime.Token);
        StudyButton.Visibility = Visibility.Collapsed;
        reminders = null;
        RefreshReminder();
        ShowTasks();
        foreach (var entry in entries.Where(x => x.Active).ToList())
            ApplyUpdate(entry, new("", "failed", "", "登录或本地服务已断开，请重新登录。"));
        UpdateComposer();
        Render();
        RefreshInput();
    }

    /// <summary>Shows the signed-in account as a built-in user avatar plus the account name.</summary>
    private void SetAccountState(string text, string? automationName = null)
    {
        AccountName.Text = text;
        AutomationProperties.SetName(Account, automationName ?? text);
    }

    private bool CanShow(Mode option) =>
        activeAccount != null && (!service.Offline || option.Code is "coach" or "tutor") &&
        (option.StudentOnly ? activeAccount != "teacher" : (teacher || !option.TeacherOnly));

    private void ShowSharing(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent) return;
        if (Sharing.IsVisible) { ShowTasks(); return; }
        Archive.Close();
        Archive.Visibility = Study.Visibility = TaskArea.Visibility = Visibility.Collapsed;
        Sharing.Open(service, lifetime.Token);
    }

    private void ShowStudy(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent) return;
        Sharing.Close();
        Archive.Close();
        Archive.Visibility = Visibility.Collapsed;
        TaskArea.Visibility = Visibility.Collapsed;
        Study.Visibility = Visibility.Visible;
        Study.Refresh(reloadMemories: true);
    }

    private void ShowTasks()
    {
        Sharing.Close();
        Archive.Close();
        Archive.Visibility = Visibility.Collapsed;
        Study.Visibility = Visibility.Collapsed;
        TaskArea.Visibility = Visibility.Visible;
    }

    private void ResetAccountView()
    {
        ClearAllSuggestions();
        ResetPermissions();
        History.SelectedItem = null;
        foreach (var temporary in entries.Where(x => x.Local).ToArray())
            entries.Remove(temporary);
        menuEntry = null;
        ModelSelector.SetDelegation(false);
        Workflow.Visibility = Visibility.Collapsed;
        // Clear the undo stack as well: Ctrl+Z must not reveal the previous account's prompt.
        var undoLimit = Prompt.UndoLimit;
        Prompt.UndoLimit = 0;
        Prompt.Clear();
        Prompt.UndoLimit = undoLimit;
        ClearModels(activeAccount == null ? "请重新登录。" : "正在检查账户配置…");
    }

    private void ApplyAccountModes()
    {
        ResetOfflineDisplay();
        if (service.Offline)
        {
            offlineTimer.Start();
            SharingLabel.Text = "我的资源";
            SharingButton.ToolTip = "离线查看本人发布的资源";
            AutomationProperties.SetName(SharingButton, "我的资源");
        }
        teacher = service.Username == "teacher";
        // Offline sessions keep the student conversation mode but present it as basic Q&A:
        // no learning-coach skill or archive workflow is available without the online API.
        CoachMode.Content = service.Offline ? "本地问答" : "学习教练";
        TutorMode.Content = service.Offline ? "本地问答" : "备课讨论";
        if (activeAccount != service.Username)
        {
            activeAccount = service.Username;
            ResetAccountView();
        }
        ShowTasks();
        History.Items.Filter = item => item is Entry row && Owns(row) && CanShow(row.Mode);
        StudyButton.Visibility = ActiveStudent ? Visibility.Visible : Visibility.Collapsed;
        Study.Connect(ActiveStudent ? service : null, lifetime.Token);
        StudyNotice.IsEnabled = true;
        reminders = null;
        if (ActiveStudent)
        {
            try { reminders = StudyReminders.Load(DateTime.Now, service.AccountRoot); }
            catch (Exception) { MessageBox.Show(this, "无法读取学习提醒设置，请检查本机数据目录。"); }
        }
        RefreshReminder();
        var signedIn = activeAccount != null;
        var revealModes = signedIn && Modes.Visibility != Visibility.Visible;
        if (signedIn)
        {
            Modes.Visibility = Visibility.Visible;
            ModeAccent.Visibility = Visibility.Visible;
        }
        if (!CanShow(mode))
        {
            (teacher ? TutorMode : CoachMode).IsChecked = true;
            Prompt.Clear();
        }

        // Keep the child indices stable for ModeChanged and SelectJob. UniformGrid
        // divides the row among non-collapsed children, even when its own size is unchanged.
        for (var i = 0; i < Options.Length; i++)
        {
            var button = (RadioButton)Modes.Children[i];
            var available = CanShow(Options[i]);
            button.IsEnabled = available;
            button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!signedIn)
        {
            Modes.Visibility = Visibility.Collapsed;
            ModeAccent.Visibility = Visibility.Collapsed;
        }
        else if (revealModes)
        {
            // The mode row was hidden while signed out; place the accent after its layout exists.
            Dispatcher.BeginInvoke(new Action(() => PositionModeAccent(false)), DispatcherPriority.Loaded);
        }
        menuEntry = null;
        UpdateComposer();
        Render();
    }

    private Task ShowStatusAsync()
    {
        if (status == null) return Task.CompletedTask;
        Account.IsEnabled = true;
        Settings.IsEnabled = true;
        if (service.Username is { } name) SetAccountState(name, $"已登录：{name}");
        else SetAccountState("未登录");
        if (service.Offline)
        {
            CheckOfflineLease(null, EventArgs.Empty);
            return RefreshModelsAsync();
        }
        if (service.GrantedUntil is { } until)
            ApiTitle.Text = $"已授权离线至 {until.LocalDateTime:MM-dd HH:mm}";
        KeyState.Text = status.LoadError ? "密钥无法解密，请前往「设置 → 密钥设置」重新保存。" :
            !status.Configured ? "尚未配置密钥 · 前往「设置 → 密钥设置」配置" :
            status.Stored ? "已配置 · 账户绑定加密保存" : "已配置 · 仅本次运行（加密保存失败）";
        return RefreshModelsAsync();
    }

    private void ResetOfflineDisplay()
    {
        offlineTimer.Stop();
        offlineGeneration++;
        offlineTicks = 0;
        ApiTitle.Text = "DeepSeek API";
        SharingLabel.Text = "共享平台";
        SharingButton.ToolTip = "共享平台 · 文档与技能";
        AutomationProperties.SetName(SharingButton, "共享平台");
    }

    private async void CheckOfflineLease(object? sender, EventArgs e)
    {
        if (service.OfflineUntil is not { } until || lifetime.IsCancellationRequested) return;
        var left = until - DateTimeOffset.UtcNow;
        var generation = offlineGeneration;
        if (left > TimeSpan.Zero && !service.AuthLost)
        {
            ApiTitle.Text = $"离线 · 剩余 {left.Days} 天 {left:hh\\:mm\\:ss}";
            KeyState.Text = $"本地问答 · {until.LocalDateTime:yyyy-MM-dd HH:mm} 到期";
            if (++offlineTicks % 15 != 0 || checkingLease) return;
            checkingLease = true;
            try
            {
                if ((await service.AuthState(lifetime.Token)).Authenticated) return;
            }
            catch (Exception) { /* Cannot confirm a live grant: lock the view. */ }
            finally { checkingLease = false; }
        }
        if (generation != offlineGeneration || !service.Offline || lifetime.IsCancellationRequested) return;
        status = null;
        service.Stop();
        ClearAccount();
        ApplyAccountModes();
        SetAccountState("离线已锁定");
        Account.IsEnabled = Settings.IsEnabled = true;
        KeyState.Text = EmptyText.Text = "离线授权到期或无法验证，请点击账户重新登录。";
    }

    private void ClearModels(string notice)
    {
        ClearPendingAttachments();
        modelLoad++;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        SetModelState(notice, false, false, false);
    }

    private async void ReloadModelsAsync() => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        var previousModelId = selectedModel?.Id;
        var previousEffort = selectedModel?.Levels.Length > 0 ? selectedEffort : null;
        modelLoad++;
        var request = modelLoad;
        var ct = lifetime.Token;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        if (status == null)
        {
            SetModelState("本地服务已断开，点击「设置」重试或重启应用。", false, false, false);
            return;
        }
        if (!service.Offline && !status.Configured)
        {
            SetModelState("配置密钥后加载模型（设置 → 密钥设置）", false, false, false);
            return;
        }
        SetModelState(service.Offline ? "正在检查本地模型…" : "正在读取 DeepSeek 模型列表…", false, true, false);
        try
        {
            var loaded = await service.Models(ct);
            if (request != modelLoad || ct.IsCancellationRequested) return;
            models = loaded;
            var previous = loaded.FirstOrDefault(x => x.Id == previousModelId);
            var next = previous ?? loaded.FirstOrDefault();
            selectedModel = next;
            selectedEffort = next?.ResolveEffort(previous != null ? previousEffort : null) ?? "none";
            PruneUnsupportedAttachments();
            var failure = next == null ? "未找到可用的文本模型，请刷新重试。" : "";
            SetModelState(failure, failure.Length > 0, false, true);
        }
        catch (Exception ex)
        {
            if (request != modelLoad || ct.IsCancellationRequested) return;
            models = [];
            selectedModel = null;
            selectedEffort = "none";
            SetModelState(ex is ServiceError ? ex.Message : "无法读取模型列表，请刷新重试。", true, false,
                service.Offline || status?.Configured == true);
        }
        finally
        {
            if (request == modelLoad && !ct.IsCancellationRequested) RefreshInput();
        }
    }

    private void SetModelState(string notice, bool isError, bool busy, bool canRefresh)
    {
        CancelSend();
        modelNotice = notice;
        modelNoticeIsError = isError;
        modelBusy = busy;
        modelCanRefresh = canRefresh;
        RenderModelMenu();
    }

    private void RenderModelMenu() =>
        ModelSelector.SetState(models, selectedModel, selectedEffort, modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);

    private void PickModel(ModelInfo model)
    {
        selectedEffort = model.ResolveEffort(selectedModel?.Id == model.Id ? selectedEffort : null);
        selectedModel = model;
        PruneUnsupportedAttachments();
        RenderModelMenu();
        RefreshInput();
    }

    private void PickEffort(string effort)
    {
        if (selectedModel == null) return;
        selectedEffort = selectedModel.ResolveEffort(effort);
        RenderModelMenu();
        RefreshInput();
    }

    private void ResetModelSelection()
    {
        var first = models.FirstOrDefault();
        if (first == null) return;
        selectedModel = first;
        selectedEffort = first.ResolveEffort();
        PruneUnsupportedAttachments();
        RenderModelMenu();
        RefreshInput();
    }

    private async void OpenAccount(object sender, RoutedEventArgs e)
    {
        if (Sharing.IsVisible) ShowTasks();
        CancelSend();
        if (status == null || service.AuthLost)
        {
            if (!await ReconnectAsync() || status == null) return;
            await ShowStatusAsync();
            return;
        }
        // Canceling the sign-in dialog keeps the current session.
        try
        {
            var dialog = new LoginWindow(service, lifetime.Token, this, service.Username);
            var result = dialog.ShowDialog();
            if (dialog.LogoutRequested)
            {
                await LogoutAsync();
                return;
            }
            if (result != true) return;
            Account.IsEnabled = Settings.IsEnabled = false;
            try
            {
                foreach (var entry in entries.Where(x => x.Active).ToList())
                    ApplyUpdate(entry, new("", "cancelled", "", "已切换登录会话，任务已取消。"));
                // A switch to offline mode can keep the same username but changes permissions.
                if (activeAccount == service.Username) ResetAccountView();
                status = new Status(false, false, false);
                ApplyAccountModes();
                if (activeAccount is not { } name) return;
                SetAccountState(name, $"已登录：{name}");
                KeyState.Text = "正在检查账户配置…";
                var next = await service.Status(lifetime.Token);
                if (activeAccount != name || !AccountCurrent || lifetime.IsCancellationRequested) return;
                status = next;
            }
            finally { Account.IsEnabled = Settings.IsEnabled = true; }
            await ShowStatusAsync();
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            KeyState.Text = ex is ServiceError ? ex.Message : "切换账户失败，请重试。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task LogoutAsync()
    {
        Account.IsEnabled = false;
        Settings.IsEnabled = false;
        CancelSend();
        // Cancel local work before revoking the token: otherwise an in-flight request can
        // come back 401 and repaint the entry as an auth failure instead of a logout cancellation.
        foreach (var entry in entries.Where(x => x.Active).ToList())
            ApplyUpdate(entry, new("", "cancelled", "", "已退出登录，任务已取消。"));
        status = null;
        Prompt.IsEnabled = false;
        RefreshInput();
        KeyState.Text = "正在退出登录…";
        try
        {
            await service.Logout(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            // Tear down the local session even if the backend already forgot the token.
        }
        service.Stop();
        ApplyAccountModes();
        SetAccountState("未登录");
        KeyState.Text = "已退出登录，点击左下角账户重新登录。";
        ClearModels("已退出登录，请重新登录。");
        RefreshInput();
        if (await ReconnectAsync() && status != null) await ShowStatusAsync();
    }

    private async void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (status == null || service.AuthLost)
        {
            if (Sharing.IsVisible) ShowTasks();
            if (!await ReconnectAsync() || status == null) return;
            await ShowStatusAsync();
            return;
        }
        var dialog = new SettingsWindow(service, status, lifetime.Token) { Owner = this };
        dialog.SuggestionChanged += ApplySuggestionSetting;
        dialog.ShowDialog();
        if (dialog.Changed) { status = dialog.Current; await ShowStatusAsync(); }
        dialog.SuggestionChanged -= ApplySuggestionSetting;
        suggestionSettings = SuggestionSettings.Load();
        UpdateSuggestionView(immediate: true);
    }

    private const double SidebarExpandedWidth = 258;
    private const double SidebarCollapsedWidth = 76;
    private bool sidebarCollapsed;
    private double newTaskHeight, accountHeight, settingsHeight;

    // A single reversible animation drives both layout and content, so the handle
    // and the rail stay together even if a second click interrupts the first.
    private static readonly DependencyProperty SidebarProgressProperty = DependencyProperty.Register(
        "SidebarProgress", typeof(double), typeof(MainWindow),
        new PropertyMetadata(1d, (owner, args) => ((MainWindow)owner).LayoutSidebar((double)args.NewValue)));

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        var from = (double)GetValue(SidebarProgressProperty);
        if (from == 1)
        {
            newTaskHeight = NewTaskButton.ActualHeight;
            accountHeight = Account.ActualHeight;
            settingsHeight = Settings.ActualHeight;
        }
        sidebarCollapsed = !sidebarCollapsed;
        var label = sidebarCollapsed ? "展开侧栏" : "收起侧栏";
        SidebarToggle.ToolTip = label;
        AutomationProperties.SetName(SidebarToggle, label);
        var target = sidebarCollapsed ? 0d : 1d;
        var slide = SystemParameters.ClientAreaAnimation ? Transition(from, target) : null;
        BeginAnimation(SidebarProgressProperty, slide);
        SetValue(SidebarProgressProperty, target);
    }

    private void LayoutSidebar(double progress)
    {
        RefreshReminder();
        double Lerp(double start, double end) => start + (end - start) * progress;
        SidebarColumn.Width = new GridLength(Lerp(SidebarCollapsedWidth, SidebarExpandedWidth));
        SidebarGlyphFlip.ScaleX = Lerp(-1, 1);
        var inset = Lerp(16, 20);
        HeaderStack.Margin = new Thickness(inset, 26, inset, 0);
        BrandRow.Margin = new Thickness(Lerp(3, 0), 0, 0, 0);
        SidebarFooter.Margin = new Thickness(inset, 20, inset, Lerp(16, 24));
        NewTaskButton.Margin = new Thickness(0, Lerp(18, 28), 0, Lerp(18, 10));
        SharingButton.Height = Lerp(44, 40);
        SharingButton.Margin = new Thickness(0, 0, 0, Lerp(18, 16));
        NewTaskButton.Height = Lerp(44, newTaskHeight);
        Account.Height = Lerp(44, accountHeight);
        Settings.Height = Lerp(44, settingsHeight);
        NewTaskButton.Padding = Settings.Padding = default;
        Account.Padding = new Thickness(Lerp(8, 10), 0, 0, 0);

        // Hide long labels before the column becomes narrow enough to wrap them.
        var detail = Math.Clamp((progress - 0.55) / 0.45, 0, 1);
        BrandDetails.Opacity = HistoryHeader.Opacity = HistoryArea.Opacity = ApiDetails.Opacity = AccountName.Opacity = detail;
        BrandDetails.Visibility = HistoryHeader.Visibility = HistoryArea.Visibility = ApiDetails.Visibility =
            AccountName.Visibility = detail > 0 ? Visibility.Visible : Visibility.Collapsed;
        var text = Math.Clamp((progress - 0.4) / 0.3, 0, 1);
        var icon = Math.Clamp((0.4 - progress) / 0.3, 0, 1);
        NewTaskText.Opacity = SettingsText.Opacity = text;
        NewTaskGlyph.Opacity = SettingsGlyph.Opacity = icon;
        NewTaskText.Visibility = SettingsText.Visibility = text > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewTaskGlyph.Visibility = SettingsGlyph.Visibility = icon > 0 ? Visibility.Visible : Visibility.Collapsed;
        StudyDetails.Visibility = NewTaskText.Visibility;
        SharingLabel.Visibility = NewTaskText.Visibility;
        SharingLabel.Opacity = text;
        StudyDetails.Opacity = text;
        StudyGlyph.Visibility = NewTaskGlyph.Visibility;
        StudyGlyph.Opacity = icon;
    }

    private static void SidebarButtonHover(object sender, MouseEventArgs e)
    {
        var button = (Button)sender;
        var offset = (TranslateTransform)button.RenderTransform;
        var animate = SystemParameters.ClientAreaAnimation;
        var y = animate && button.IsMouseOver ? -1.5 : 0;
        offset.BeginAnimation(TranslateTransform.YProperty, animate ? Transition(offset.Y, y) : null);
        offset.Y = y;
    }

    private void HistoryRowSelected(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation && sender is ListBoxItem row)
            row.BeginAnimation(OpacityProperty, Transition(0.55, 1));
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        var previous = Array.IndexOf(Options, mode);
        var index = Modes.Children.IndexOf((RadioButton)sender);
        mode = Options[index];
        if (previous != index)
        {
            if (!Conversational) ClearPendingAttachments();
            ClosePermissions();
            newChatAccess = CoachAccess.Ask;
            Workflow.Visibility = Visibility.Collapsed;
            ModelSelector.SetDelegation(Selected?.Mode == mode && Selected.AutoDelegate);
        }
        // Picking another mode starts a task of that mode: do not keep an entry of the old mode
        // selected (its result would otherwise stay on screen while the composer targets the new mode).
        if (previous != index && Selected is { } selected && Array.IndexOf(Options, selected.Mode) != index)
            History.SelectedItem = null;
        UpdateComposer();
        Render();
        RefreshInput();
        if (!IsLoaded || previous == index) return;

        var animate = SystemParameters.ClientAreaAnimation;
        PositionModeAccent(animate);
        modeTextOffset.BeginAnimation(TranslateTransform.XProperty,
            animate ? Transition(12 * Math.Sign(index - previous), 0) : null);
        var fade = animate ? Transition(0.25, 1) : null;
        Question.BeginAnimation(OpacityProperty, fade);
        Hint.BeginAnimation(OpacityProperty, fade);
    }

    private void ModesResized(object sender, SizeChangedEventArgs e) => PositionModeAccent(false);

    private void PositionModeAccent(bool animate)
    {
        if (Modes.Visibility != Visibility.Visible) return;
        var button = (RadioButton)Modes.Children[Array.IndexOf(Options, mode)];
        if (button.Visibility != Visibility.Visible) return;
        var center = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), Modes);
        var target = center.X - ModeAccent.Width / 2;
        // Start from the visible position even if the previous slide is still running.
        var from = AccentOffset.X;
        AccentOffset.X = target;
        AccentOffset.BeginAnimation(TranslateTransform.XProperty, animate ? Transition(from, target) : null);
    }

    private static DoubleAnimation Transition(double from, double to) =>
        new(from, to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    private void NewTask(object sender, RoutedEventArgs e)
    {
        ClosePermissions();
        newChatAccess = CoachAccess.Ask;
        ClearAllSuggestions();
        ShowTasks();
        History.SelectedItem = null;
        ModelSelector.SetDelegation(false);
        UpdateComposer();
        Render();
        ClearInput(sender, e);
    }
    private void ClearInput(object sender, RoutedEventArgs e)
    {
        ClearPendingAttachments();
        Prompt.Clear();
        Prompt.Focus();
    }
    private void UseExample(object sender, RoutedEventArgs e)
    {
        Prompt.Text = mode.Example;
        Prompt.Focus();
        Prompt.CaretIndex = Prompt.Text.Length;
    }
    private void UseChatExample(object sender, RoutedEventArgs e)
    {
        Prompt.Text = (string)((Button)sender).Content;
        Prompt.Focus();
        Prompt.CaretIndex = Prompt.Text.Length;
    }
    private void UseCoachExample(object sender, RoutedEventArgs e)
    {
        Prompt.Text = (string)((Button)sender).Tag;
        Prompt.Focus();
        Prompt.CaretIndex = Prompt.Text.Length;
    }

    private void StudyArchiveClick(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent) return;
        Sharing.Close();
        try
        {
            TaskArea.Visibility = Visibility.Collapsed;
            Study.Visibility = Visibility.Collapsed;
            Archive.Visibility = Visibility.Visible;
            Archive.SetReminder(reminders?.Enabled == true);
            Archive.Open(service, lifetime.Token);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开学习档案：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetReminders(bool enabled)
    {
        if (!ActiveStudent) return;
        var yesterday = DateOnly.FromDateTime(DateTime.Now).AddDays(-1);
        var updated = new StudyReminders(enabled, yesterday, yesterday);
        try
        {
            updated.Save(service.AccountRoot);
            reminders = updated;
            RefreshReminder();
        }
        catch (Exception)
        {
            Archive.SetReminder(reminders?.Enabled == true);
            MessageBox.Show(this, "无法保存学习提醒设置，请检查本机数据目录。");
        }
    }

    private void RefreshReminder()
    {
        var due = reminders?.Due(DateTime.Now) ?? default;
        var visible = ActiveStudent && due != default;
        StudyNotice.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var label = due.Weekly != default ? (due.Daily != default ? "本周周报 · 复习提醒" : "本周周报") : "复习提醒";
        StudyNotice.Content = sidebarCollapsed ? "通知" : label + "    ↗";
        StudyNotice.ToolTip = label;
    }

    private async void ReadReminder(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent || reminders is not { } state) return;
        var accountRoot = service.AccountRoot;
        var due = state.Due(DateTime.Now);
        if (due == default) return;
        StudyNotice.IsEnabled = false;
        try
        {
            var data = await service.StudyArchive(lifetime.Token);
            if (!ReferenceEquals(state, reminders) || !ActiveStudent || lifetime.IsCancellationRequested) return;
            bool weekly = due.Weekly != default;
            var title = weekly ? StudyReminders.Week(due.Weekly) + " 学习周报" : $"{due.Daily:MM/dd} 复习提醒";
            var body = weekly ? StudyReminders.Weekly(data, due.Weekly) : StudyReminders.Review(data, due.Daily);
            var action = StudyReviewDialog.Ask(this, title, "内容来自本机学习档案。点击「去讨论」仅填入问题，不会自动发送。",
                body, "去讨论", "标为已读");
            if (action == null || !ReferenceEquals(state, reminders) || !ActiveStudent) return;
            var updated = weekly ? state with { WeeklyRead = due.Weekly } : state with { DailyRead = due.Daily };
            updated.Save(accountRoot);
            reminders = updated;
            RefreshReminder();
            if (action.Value)
            {
                if (Prompt.Text.Length > 0 && MessageBox.Show(this, "替换当前未发送的输入内容吗？", "学习提醒",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                NewTask(sender, e);
                CoachMode.IsChecked = true;
                Prompt.Text = weekly ? $"【周复盘】请结合 {StudyReminders.Week(due.Weekly)} 的记录，和我讨论下周如何改进。"
                    : $"【主动回忆】请带我复习截至 {due.Daily:yyyy-MM-dd} 到期的错题，先不要给答案。";
                Prompt.Focus();
            }
        }
        catch (Exception)
        {
            if (!lifetime.IsCancellationRequested && ActiveStudent && ReferenceEquals(state, reminders))
                MessageBox.Show(this, "无法读取档案或更新已读状态，请检查本机服务与数据目录。");
        }
        finally { if (ActiveStudent && service.AccountRoot == accountRoot) StudyNotice.IsEnabled = true; }
    }

    private void OpenChatActions(object sender, RoutedEventArgs e)
    {
        RefreshAttachmentMenu();
        ChatActions.ContextMenu.PlacementTarget = ChatActions;
        ChatActions.ContextMenu.IsOpen = true;
    }

    private void ChatMenuOpened(object? sender, RoutedEventArgs e) => RefreshAttachmentMenu();

    private void RefreshAttachmentMenu()
    {
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        var room = pendingAttachments.Count < MaxAttachments && !uploadingAttachments;
        AttachImageItem.IsEnabled = availability.Images && room;
        AttachFileItem.IsEnabled = availability.Files && room;
        var full = $"每条消息最多添加 {MaxAttachments} 个附件。";
        AttachImageItem.ToolTip = !availability.Images ? availability.ImageReason : room ? null : full;
        AttachFileItem.ToolTip = !availability.Files ? availability.FileReason : room ? null : full;
        AttachNoticeItem.Header = availability.Notice;
        AttachNoticeItem.Visibility = availability.Notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(AttachNoticeItem, availability.Notice);
    }

    private void ShowAttachmentHint(string message)
    {
        if (message.Length > 0)
            MessageBox.Show(this, message, "多模态附件", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PickImagesClick(object sender, RoutedEventArgs e)
    {
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        if (!availability.Images) { ShowAttachmentHint(availability.ImageReason); return; }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片", Multiselect = true, Filter = "图片文件|*.png;*.jpg;*.jpeg;*.gif;*.webp"
        };
        if (dialog.ShowDialog(this) == true) AddPendingAttachments(dialog.FileNames, MultimodalKind.Image);
    }

    private void PickFilesClick(object sender, RoutedEventArgs e)
    {
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        if (!availability.Files) { ShowAttachmentHint(availability.FileReason); return; }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择文件", Multiselect = true,
            Filter = "支持的文件|*.pdf;*.doc;*.docx;*.ppt;*.pptx;*.xls;*.xlsx;*.txt;*.md;*.csv;*.json;*.epub|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) == true) AddPendingAttachments(dialog.FileNames, MultimodalKind.File);
    }

    private void AddPendingAttachments(IEnumerable<string> files, MultimodalKind kind)
    {
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        if (kind == MultimodalKind.Image && !availability.Images) { ShowAttachmentHint(availability.ImageReason); return; }
        if (kind == MultimodalKind.File && !availability.Files) { ShowAttachmentHint(availability.FileReason); return; }
        foreach (var file in files)
        {
            if (pendingAttachments.Count >= MaxAttachments)
            {
                MessageBox.Show(this, $"每条消息最多添加 {MaxAttachments} 个附件。", "多模态附件",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            }
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                if (info.Length > MaxAttachmentBytes)
                {
                    MessageBox.Show(this, $"「{info.Name}」超过 8 MB，无法添加。", "多模态附件",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    continue;
                }
                pendingAttachments.Add(new PendingAttachment(info.Name, kind, File.ReadAllBytes(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, $"无法读取「{Path.GetFileName(file)}」：{ex.Message}", "多模态附件",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        if (pendingAttachments.Count > 0 && pendingSend != null) CancelSend();
        RefreshAttachmentUI();
        RefreshInput();
        Prompt.Focus();
    }

    private void RemoveAttachmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PendingAttachment attachment } || !pendingAttachments.Remove(attachment)) return;
        DiscardRemoteAttachment(attachment);
        if (pendingSend != null) CancelSend();
        RefreshAttachmentUI();
        RefreshInput();
        Prompt.Focus();
    }

    private void RefreshAttachmentUI()
    {
        if (AttachmentBar != null)
            AttachmentBar.Visibility = pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DiscardRemoteAttachment(PendingAttachment attachment)
    {
        var id = attachment.RemoteId;
        attachment.RemoteId = null;
        if (id is not { Length: > 0 } || lifetime.IsCancellationRequested) return;
        _ = service.DiscardAttachment(id, lifetime.Token).ContinueWith(
            task => _ = task.Exception, TaskScheduler.Default);
    }

    private void ClearPendingAttachments()
    {
        if (pendingAttachments.Count == 0) return;
        foreach (var attachment in pendingAttachments.ToList()) DiscardRemoteAttachment(attachment);
        pendingAttachments.Clear();
        RefreshAttachmentUI();
    }

    private void PruneUnsupportedAttachments()
    {
        if (pendingAttachments.Count == 0) return;
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        var removed = false;
        foreach (var attachment in pendingAttachments.ToList())
        {
            if ((attachment.Kind == MultimodalKind.Image && !availability.Images) ||
                (attachment.Kind == MultimodalKind.File && !availability.Files))
            {
                pendingAttachments.Remove(attachment);
                DiscardRemoteAttachment(attachment);
                removed = true;
            }
        }
        if (removed) RefreshAttachmentUI();
    }

    private async Task<string[]?> UploadPendingAttachmentsAsync(CancellationToken ct)
    {
        if (pendingAttachments.Count == 0) return [];
        uploadingAttachments = true;
        RefreshInput();
        try
        {
            var gateway = Multimodal;
            foreach (var attachment in pendingAttachments.ToList())
            {
                if (attachment.RemoteId is { Length: > 0 }) continue;
                var info = await gateway.UploadAsync(service, attachment.Name, attachment.Data, attachment.Kind, ct);
                attachment.RemoteId = info.Id;
            }
            return pendingAttachments.Where(x => x.RemoteId is { Length: > 0 }).Select(x => x.RemoteId!).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return null;
            var message = ex is ServiceError ? ex.Message : "附件上传失败，请检查网络或本地服务后重试。";
            if (message.Contains("失效"))
                foreach (var attachment in pendingAttachments) attachment.RemoteId = null;
            ShowAttachmentHint(message);
            return null;
        }
        finally
        {
            uploadingAttachments = false;
            RefreshInput();
        }
    }

    private void PromptChanged(object sender, TextChangedEventArgs e) => RefreshInput();

    private void RefreshWorkflow()
    {
        bool available = WorkflowAvailable;
        var entry = available && Selected?.Owner == activeAccount && Selected?.Mode == mode ? Selected : null;
        bool executing = entry is { Active: true, Info.Steps.Length: > 0 };
        Workflow.ShowRun(entry?.LastWorkflow, executing);
        var running = executing ? entry!.Info.Steps!.Count(s => s.State == "running") : 0;
        ModelSelector.ShowDelegation(available, mode.Code == "lesson", executing, running, entry?.LastWorkflow != null);
    }

    private void UpdateComposer()
    {
        bool tutor = mode.Code == "tutor";
        bool coach = mode.Code == "coach";
        bool conversation = Conversational;
        bool signedIn = activeAccount != null;
        TaskQuestion.Visibility = ClearButton.Visibility = TaskEmptyIcon.Visibility =
            conversation ? Visibility.Collapsed : Visibility.Visible;
        ChatActions.Visibility = ChatWelcome.Visibility = ChatExamples.Visibility =
            conversation && signedIn ? Visibility.Visible : Visibility.Collapsed;
        ChatExamples.Visibility = tutor && signedIn ? Visibility.Visible : Visibility.Collapsed;
        CoachExamples.Visibility = coach && signedIn ? Visibility.Visible : Visibility.Collapsed;
        ChatWelcomeTitle.Visibility = coach ? Visibility.Collapsed : Visibility.Visible;
        CoachWelcomeTitle.Visibility = CoachWelcomeSub.Visibility = coach ? Visibility.Visible : Visibility.Collapsed;
        StudyArchiveButton.Visibility = coach && ActiveStudent ? Visibility.Visible : Visibility.Collapsed;
        ChatWelcomeTitle.Text = service.Offline ? "本地问答 · 仅本次离线会话" : "今天想讨论哪节课？";
        if (service.Offline)
        {
            ChatExamples.Visibility = CoachExamples.Visibility = Visibility.Collapsed;
            CoachWelcomeTitle.Visibility = CoachWelcomeSub.Visibility = Visibility.Collapsed;
            ChatWelcomeTitle.Visibility = Visibility.Visible;
        }
        Prompt.IsEnabled = signedIn;
        Question.Text = Following ? "你想继续追问什么？" : LessonDiscussion ? "想讨论哪节课？" : mode.Question;
        if (ActiveStudent && mode.Code == "review")
            Question.Text = "贴入原题和作答 · 每 5 次成绩自动调用 AI 评价";
        Hint.Text = coach
            ? (Following ? "继续追问…" : "直接提问、粘贴作答，或说说你的学习目标…")
            : LessonDiscussion ? (Following ? "继续讨论这节课…" : "输入年级、课题或想讨论的教学问题…")
            : tutor ? (Following ? "继续追问…" : "输入你的问题…") : "例如：" + mode.Example;
        Example.Visibility = Following || !signedIn ? Visibility.Collapsed : Visibility.Visible;
        if (service.Offline)
        {
            Example.Visibility = Visibility.Collapsed;
            Question.Text = Following ? "继续追问" : "本地问答";
            Hint.Text = "输入问题，内容仅在本机处理…";
        }
        Run.Style = (Style)FindResource(conversation ? "ChatSend" : "Primary");
        Run.Content = conversation ? (Following ? "发送追问" : "发送问题") : "提交任务   ↗";
        Run.ToolTip = conversation ? "发送 (Ctrl + Enter)" : null;
        Copy.Style = (Style)FindResource(conversation ? "ChatAction" : typeof(Button));
    }

    private void RefreshInput()
    {
        if (pendingSend != null && !MatchesSend(pendingSend))
        {
            pendingSend = null;
            RenderPermission();
        }
        UpdateSuggestionView(immediate: Prompt.Text.Length > 0);
        LengthLabel.Text = Conversational
            ? $"{Prompt.Text.Length} / 8000     Ctrl + Enter 发送"
            : $"{Prompt.Text.Length} / 8000        按下 Ctrl + Enter 进行提交";
        Run.IsEnabled = AccountCurrent && pendingSend == null && CanShow(mode) &&
            (service.Offline ? selectedModel?.Id == "local-gguf" : status?.Configured == true) && selectedModel != null &&
            !string.IsNullOrWhiteSpace(Prompt.Text) && Prompt.Text.Length <= 8000 && !FollowingActive &&
            !uploadingAttachments && Selected?.Info.Drafts is not { Length: > 0 };
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        // IME composition starts before any text reaches Prompt.Text; dismiss without consuming the key.
        if (e.Key == Key.ImeProcessed && CurrentSuggestionEntry() is not null)
        {
            DismissSuggestion();
            return;
        }
        // Only consume Tab while a suggestion is actually available; otherwise keep normal focus navigation.
        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && CurrentSuggestionEntry() is not null)
        {
            e.Handled = true;
            AcceptSuggestion();
            return;
        }
        if (e.Key == Key.Escape && CurrentSuggestionEntry() is not null)
        {
            e.Handled = true;
            DismissSuggestion();
            return;
        }
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (Run.IsEnabled) Submit(sender, e);
    }

    private void Submit(object sender, RoutedEventArgs e) => StartSubmission();

    private async void StartSubmission(SendRequest? consent = null)
    {
        if (!AccountCurrent || !Run.IsEnabled || selectedModel is not { } model) return;
        if (service.Offline ? model.Id != "local-gguf" : status?.Configured != true) return;
        if (Selected is { } current && !Owns(current)) return;
        if (Conversational && Selected is { IsConversation: true, Active: true }) return;
        var effort = selectedEffort;
        var promptText = Prompt.Text.Trim();
        var followUp = Conversational && Selected is { IsConversation: true, Active: false };
        if (entries.Count(x => x.Active && x.Owner == activeAccount) >= MaxActiveTasks) { MessageBox.Show(this, "队列已满，请稍后再提交。"); return; }

        ChatTurn[] history = followUp ? BuildHistory(Selected!) : [];
        bool workflow = WorkflowAvailable && ModelSelector.Delegating;
        bool coach = !service.Offline && mode.Code == "coach";
        if (coach)
        {
            if (!ActiveStudent) return;
            if (consent == null && !Access.HasFlag(CoachAccess.Send))
            {
                pendingSend = new(activeAccount, Selected, Prompt.Text, model, effort, workflow, history.Length);
                RefreshInput();
                RenderPermission();
                StudyDecline.Focus();
                return;
            }
            if (consent != null && !MatchesSend(consent)) return;
        }
        else if (consent != null) return;
        var ct = lifetime.Token;
        string[] attachmentIds;
        var attachmentSummary = "";
        if (pendingAttachments.Count > 0)
        {
            if (workflow)
            {
                MessageBox.Show(this, "使用附件时暂不支持子代理委派，请关闭子代理。", "多模态附件",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var uploaded = await UploadPendingAttachmentsAsync(ct);
            if (uploaded == null || ct.IsCancellationRequested || !AccountCurrent) return;
            if (selectedModel?.Id != model.Id || Prompt.Text.Trim() != promptText) return;
            attachmentIds = uploaded;
            attachmentSummary = string.Join("\n", pendingAttachments.Select(x => x.Summary));
        }
        else attachmentIds = [];
        Entry entry;
        if (followUp)
        {
            entry = Selected!;
        }
        else
        {
            entry = new Entry(mode, promptText, activeAccount) { Local = service.Offline, AutoDelegate = workflow, Access = Access };
            entries.Insert(0, entry);
            if (entries.Count(x => x.Owner == activeAccount) > MaxEntries)
                entries.Remove(entries.Last(x => x.Owner == activeAccount && !x.Active));
            History.SelectedItem = entry;
            History.ScrollIntoView(entry);
        }

        if (entry.IsConversation)
        {
            entry.AutoWriteThisTurn = coach && entry.Access.HasFlag(CoachAccess.Write);
            if (followUp) entry.BeginTurn();
            UpdateSuggestionView(animate: false, immediate: true);
            var userMessage = followUp || entry.Messages.Count == 0
                ? new ChatMessage("user", promptText, attachments: attachmentSummary)
                : entry.Messages[0];
            if (!entry.Messages.Contains(userMessage)) entry.Messages.Add(userMessage);
            var pending = new ChatMessage("assistant", "正在思考…", "pending");
            entry.Messages.Add(pending);
            entry.Pending = pending;
            entry.PendingUser = userMessage;
            Prompt.Clear();
            Prompt.Focus();
            Render();
            ScrollConversationToEnd();
        }

        try
        {
            var submitted = await service.Submit(entry.Mode.Code, promptText, model.Id, effort, ct, history, workflow, coach,
                attachmentIds);
            if (attachmentIds.Length > 0)
            {
                pendingAttachments.Clear();
                RefreshAttachmentUI();
            }
            if (!entry.Active) return;
            ApplyUpdate(entry, submitted);
            var failures = 0;
            while (entry.Active && !entry.Dropped && entry.Info.Id == submitted.Id)
            {
                // Poll frequently so local llama.cpp chunks and any backend-side
                // incremental updates appear as a live answer rather than a
                // single completed replacement.
                await Task.Delay(220, ct);
                if (!entry.Active || entry.Dropped || entry.Info.Id != submitted.Id) break;
                if (!Owns(entry)) continue;
                try
                {
                    var snapshot = await service.Poll(submitted.Id, ct);
                    if (!entry.Active || entry.Info.Id != submitted.Id) break;
                    if (!Owns(entry)) continue;
                    ApplyUpdate(entry, snapshot);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && entry.Active)
                {
                    if (entry.Info.Id != submitted.Id) break;
                    if (!Owns(entry)) continue;
                    if (++failures < 3) continue;
                    // Stop polling a job we can no longer observe; tell the backend to free its slot.
                    try { await service.Cancel(submitted.Id, ct); } catch { }
                    if (entry.Info.Id != submitted.Id) break;
                    ApplyUpdate(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法获取本地任务状态，请检查服务。"));
                    break;
                }
            }
            if (entry.Dropped && entry.Active && entry.Info.Id == submitted.Id && Owns(entry))
            {
                try { await service.Cancel(entry.Info.Id, ct); } catch { }
            }
        }
        catch (Exception ex)
        {
            if (ex is ServiceError error && error.Message.Contains("失效"))
                foreach (var attachment in pendingAttachments) attachment.RemoteId = null;
            RefreshInput();
            if (!ct.IsCancellationRequested && entry.Active)
                ApplyUpdate(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法提交任务，请检查本地服务。"));
        }
    }

    /// <summary>
    /// Applies a job snapshot to an entry. Tutor conversations finalize their pending bubble on a
    /// terminal state (answer, error or cancellation); one-shot tasks keep the old single result.
    /// </summary>
    private void ApplyUpdate(Entry entry, JobInfo info)
    {
        var wasActive = entry.Active;
        bool firstSnapshot = entry.Info.State == "sending";
        entry.Update(info);
        if (entry.Local && entry.Active && entry.Pending is { } local && info.Answer.Length > 0)
            local.Text = info.Answer;
        if (firstSnapshot && info.Steps is { Length: > 0 } && ReferenceEquals(Selected, entry))
            Workflow.Open();
        if (entry.Active && entry.Pending is { } waiting && info.Steps is { Length: > 0 } steps)
        {
            var running = steps.Where(s => s.State == "running").ToArray();
            var done = steps.Count(s => s.State == "completed");
            waiting.Text = running.Length switch
            {
                0 => "工作流排队中…",
                1 => $"正在进行：{running[0].Title}…",
                _ => $"{running.Length} 个子代理并行中 · 已完成 {done} / {steps.Length} 步"
            };
        }
        if (entry.Active && entry.Pending is { } streaming)
        {
            if (!string.IsNullOrEmpty(info.Answer))
                streaming.Text = info.Answer;
            if (!string.IsNullOrEmpty(info.Reasoning))
                streaming.Reasoning = info.Reasoning;
        }
        if (wasActive && ActiveStudent && Owns(entry) && entry.Mode.Code == "review" && entry.Info.State == "completed")
            Study.Refresh(reloadMemories: true);
        if (entry.Dropped) return;
        if (entry.Mode.Code == "quiz" && !entry.IsConversation) EnsureDelivery(entry);
        if (entry.IsConversation && entry.Pending is { } pending && !entry.Active)
        {
            var state = entry.Info.State;
            if (state == "completed")
            {
                pending.Text = entry.Info.Answer;
                pending.Reasoning = entry.Info.Reasoning ?? "";
                pending.MarkAnswered();
                pending.State = "normal";
            }
            else if (state == "cancelled")
            {
                pending.Text = "已取消生成。";
                pending.State = "error";
                if (entry.PendingUser is { } cancelledUser) cancelledUser.Failed = true;
            }
            else
            {
                pending.Text = entry.Info.Error.Length > 0 ? entry.Info.Error : "生成失败，请重试。";
                pending.State = "error";
                if (entry.PendingUser is { } failedUser) failedUser.Failed = true;
            }
            entry.Pending = null;
            entry.PendingUser = null;
            if (ReferenceEquals(Selected, entry))
            {
                if (AtConversationEnd) ScrollConversationToEnd();
                RefreshInput();
            }
        }
        // A late submit/cancel can finish an old conversation, but must never act on the new account.
        if (!Owns(entry)) return;
        // Single-task modes (lesson/quiz/review) get a standalone suggestion too; it only shows
        // once the composer is empty, so an in-progress draft is never overwritten.
        if (wasActive && entry.Info is { State: "completed" } completed)
            ApplyJobSuggestion(entry, completed);
        if (wasActive && entry.Info is { State: "completed", Drafts.Length: > 0 } && entry.AutoWriteThisTurn &&
            ActiveStudent && entry.Mode.Code == "coach")
            SaveDecision(entry, true, automatic: true);
        Render();
    }

    private void SelectJob(object sender, SelectionChangedEventArgs e)
    {
        ClosePermissions();
        newChatAccess = CoachAccess.Ask;
        CancelSend();
        ModelSelector.SetDelegation(Selected?.AutoDelegate == true);
        Workflow.Visibility = Visibility.Collapsed;
        if (Selected is { } item)
        {
            ShowTasks();
            EnsureDelivery(item);
            ((RadioButton)Modes.Children[Array.IndexOf(Options, item.Mode)]).IsChecked = true;
            if (item.LastWorkflow != null && WorkflowAvailable) Workflow.Open();
            // Single-task entries load their prompt for editing; a conversation's composer is
            // always a fresh follow-up, so clear any stale draft carried over from another entry.
            if (!item.IsConversation) Prompt.Text = item.Prompt;
            else if (Prompt.Text.Length > 0) Prompt.Clear();
        }
        if (Selected is { IsConversation: true })
            ScrollConversationToEnd();
        else
            Answer.ScrollToHome();
        UpdateComposer();
        Render();
        RefreshInput();
    }

    private void ScrollConversationToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ConversationScroll.UpdateLayout();
            ConversationScroll.ScrollToEnd();
        }), DispatcherPriority.Background);
    }

    private bool AtConversationEnd => ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset < 32;

    private void ConversationScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != ConversationScroll) return;
        JumpToLatest.Visibility = Following && !AtConversationEnd ? Visibility.Visible : Visibility.Collapsed;
    }

    private void JumpToLatestClick(object sender, RoutedEventArgs e) => ScrollConversationToEnd();

    private void Render()
    {
        var item = Selected;
        RenderPermission();
        UpdateSuggestionView();
        RefreshWorkflow();
        NoHistory.Visibility = History.HasItems ? Visibility.Collapsed : Visibility.Visible;
        var count = entries.Count(x => x.Active && x.Owner == activeAccount && CanShow(x.Mode));
        Counter.Text = count == 0 ? "" : $"{count} 个进行中";
        var conversation = item is { IsConversation: true };
        var tutorIdle = item == null && mode.Code == "tutor";
        var coachIdle = item == null && mode.Code == "coach";
        var conversationIdle = tutorIdle || coachIdle;
        ResultHeader.Visibility = conversationIdle ? Visibility.Collapsed : Visibility.Visible;
        ResultTitle.Text = conversation ? item!.Title : "生成结果";
        ResultStatus.Text = item?.Label ?? "";
        bool canStop = item?.Info.State is "queued" or "running";
        Stop.Visibility = !conversation && canStop ? Visibility.Visible : Visibility.Collapsed;
        ChatStop.Visibility = conversation && canStop ? Visibility.Visible : Visibility.Collapsed;
        Run.Visibility = conversation && canStop ? Visibility.Collapsed : Visibility.Visible;
        if (!conversation) JumpToLatest.Visibility = Visibility.Collapsed;
        Copy.Content = conversation ? "复制对话" : "复制结果";
        ConversationScroll.Visibility = conversation ? Visibility.Visible : Visibility.Collapsed;
        var source = conversation ? item!.Messages : null;
        if (!ReferenceEquals(ConversationList.ItemsSource, source)) ConversationList.ItemsSource = source;
        Answer.Visibility = conversation || conversationIdle ? Visibility.Collapsed : Visibility.Visible;
        // A conversation carries one thinking chain per bubble, so the shared panel stays empty.
        AnswerThinking.Text = conversation ? "" : item?.Info.Reasoning ?? "";
        if (conversation)
        {
            Copy.IsEnabled = item!.Messages.Any(x => x.Role == "assistant" && x.State == "normal" && x.Text.Length > 0);
            Empty.Visibility = Visibility.Collapsed;
            DeliveryPanel.Visibility = Visibility.Collapsed;
            AnswerLabel.Visibility = Visibility.Collapsed;
            return;
        }
        var isQuiz = item?.Mode.Code == "quiz";
        AnswerLabel.Visibility = isQuiz && item?.Info.State == "completed" && !string.IsNullOrEmpty(item.Info.Answer)
            ? Visibility.Visible
            : Visibility.Collapsed;
        var delivery = isQuiz ? item?.Delivery : null;
        var deliveryVisible = delivery != null && (delivery.Files.Count > 0 || !string.IsNullOrEmpty(delivery.Error));
        DeliveryPanel.Visibility = deliveryVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(DeliveryList.ItemsSource, delivery?.Files)) DeliveryList.ItemsSource = delivery?.Files;
        DeliveryError.Text = delivery?.Error ?? "";
        DeliveryError.Visibility = string.IsNullOrEmpty(delivery?.Error) ? Visibility.Collapsed : Visibility.Visible;
        DeliveryFolder.IsEnabled = delivery?.Folder is { Length: > 0 } folder && Directory.Exists(folder);
        Copy.IsEnabled = item?.Info.State == "completed";
        var isFailed = item?.Info.State == "failed";
        var text = item == null ? "" : isFailed ? item.Info.Error : item.Info.Answer;
        Answer.IsError = isFailed;
        Answer.PlainMode = isFailed;
        if (Answer.Text != text) Answer.Text = text;
        Empty.Visibility = text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = activeAccount == null
            ? "尚未登录，请点击左下角账户重新登录。"
            : item == null
                ? (coachIdle ? "可以直接提问，也可以从下面的示例开始"
                    : LessonDiscussion ? "聊聊教学目标、课堂活动，或学生可能遇到的难点"
                    : tutorIdle ? "直接提问，或从下面的例子开始" : "输入问题，或从示例开始")
                : item.Active ? $"{item.Label}，可以继续新建任务" : "已取消，可编辑后重新提交";
    }

    private async void StopJob(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Active: true } item || !Owns(item)) return;
        var id = item.Info.Id;
        try
        {
            var result = await service.Cancel(id, lifetime.Token);
            if (item.Info.Id == id) ApplyUpdate(item, result);
        }
        catch (Exception) { if (!lifetime.IsCancellationRequested && Owns(item)) MessageBox.Show(this, "未能确认取消，请重试。"); }
    }

    private void CopyAnswer(object sender, RoutedEventArgs e)
    {
        var text = Selected is { IsConversation: true } entry ? BuildTranscript(entry) : Answer.Text;
        CopyText(text);
    }

    private void CopyMessage(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatMessage { Role: "assistant", State: "normal" } message } &&
            Selected?.Messages.Contains(message) == true)
            CopyText(message.Text);
    }

    private void CopyText(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); ResultStatus.Text = "已复制"; }
        catch (COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    // =====================================================================
    // File delivery for quiz (练习生成): local Markdown / DOCX / PNG files.
    // =====================================================================

    private void EnsureDelivery(Entry entry)
    {
        if (!Owns(entry) || entry.Delivery != null || entry.IsConversation || entry.Mode.Code != "quiz" || entry.Dropped) return;
        if (entry.Info.State != "completed" || string.IsNullOrWhiteSpace(entry.Info.Answer)) return;
        try
        {
            entry.Delivery = DeliveryBuilder.Build(entry.Prompt, entry.Info.Answer, entry.Info.Id, service.AccountRoot);
        }
        catch (Exception ex)
        {
            entry.Delivery = new DeliveryPackage { Error = "文件交付生成失败：" + ex.Message };
        }
    }

    private void OpenDeliveryFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DeliveryFile file } || Selected?.Delivery?.Files.Contains(file) != true) return;
        try
        {
            if (file.InApp) new DocumentWindow(file.Path) { Owner = this }.ShowDialog();
            else DeliveryOpen.External(file.Path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDeliveryFolder(object sender, RoutedEventArgs e)
    {
        if (Selected?.Delivery?.Folder is not { Length: > 0 } folder) return;
        try { DeliveryOpen.Reveal(folder); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件夹：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // =====================================================================
    // Session management: right-click menu on history rows.
    // =====================================================================

    private Entry? menuEntry;

    private void HistoryItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: Entry entry }) menuEntry = entry;
    }

    private void HistoryContextOpening(object sender, ContextMenuEventArgs e)
    {
        // Show the menu only when the right-click actually lands on a history row; a right-click
        // on the empty list area must not act on whichever entry happens to be selected.
        var container = ItemsControl.ContainerFromElement(History, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is Entry entry)
        {
            menuEntry = entry;
            return;
        }
        if (e.CursorLeft < 0 && Selected is { } selected)
        {
            // Keyboard-invoked menu (Shift+F10 / Apps key) has no cursor position; target the selection.
            menuEntry = selected;
            return;
        }
        menuEntry = null;
        e.Handled = true;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private void MenuRename(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry || !Owns(entry)) return;
        menuEntry = null;
        var dialog = new RenameWindow(Shorten(entry.Title, 80)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        entry.Rename(dialog.NewTitle);
        Render();
    }

    private void MenuCopy(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry || !Owns(entry)) return;
        menuEntry = null;
        var text = entry.IsConversation ? BuildTranscript(entry) : BuildSingleTranscript(entry);
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); ResultStatus.Text = "已复制"; }
        catch (COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    private async void MenuDelete(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry || !Owns(entry)) return;
        menuEntry = null;
        var question = entry.Active
            ? $"「{Shorten(entry.Title, 24)}」仍在进行中，删除将取消它。\n\n确定删除吗？"
            : $"确定删除「{Shorten(entry.Title, 24)}」吗？";
        if (MessageBox.Show(this, question, "确认删除", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await DropEntryAsync(entry);
    }

    private async void MenuClearAll(object sender, RoutedEventArgs e)
    {
        menuEntry = null;
        var visible = History.Items.Cast<Entry>().Where(Owns).ToList();
        if (visible.Count == 0) return;
        var question = visible.Any(x => x.Active)
            ? "清空全部会话与任务记录？进行中的任务将被取消。"
            : "清空全部会话与任务记录？";
        if (MessageBox.Show(this, question, "确认清空", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var entry in visible)
        {
            if (!Owns(entry)) return;
            entry.Dropped = true;
            if (entry.Active && entry.Info.Id.Length > 0)
            {
                try { entry.Update(await service.Cancel(entry.Info.Id, lifetime.Token)); } catch { }
            }
            entries.Remove(entry);
        }
        if (!Owns(visible[0])) return;
        History.SelectedItem = null;
        UpdateComposer();
        Render();
    }

    private async Task DropEntryAsync(Entry entry)
    {
        if (!Owns(entry)) return;
        entry.Dropped = true;
        if (entry.Active && entry.Info.Id.Length > 0)
        {
            try { entry.Update(await service.Cancel(entry.Info.Id, lifetime.Token)); } catch { }
        }
        var index = History.Items.IndexOf(entry);
        entries.Remove(entry);
        if (index < 0 || !Owns(entry)) return;
        if (History.SelectedItem == null && History.HasItems)
            History.SelectedIndex = Math.Min(index, History.Items.Count - 1);
        UpdateComposer();
        Render();
    }

    // =====================================================================
    // Smart input suggestions (ghost text): per-conversation, memory only.
    // =====================================================================

    private Entry? CurrentSuggestionEntry()
    {
        if (!suggestionSettings.Enabled || lifetime.IsCancellationRequested) return null;
        if (!AccountCurrent || !TaskArea.IsVisible || !Prompt.IsEnabled) return null;
        if (Prompt.Text.Length > 0) return null;
        if (Selected is not { Dropped: false } entry ||
            entry.Mode != mode || entry.Owner != activeAccount) return null;
        if (entry.Active || entry.Pending != null || entry.Info.State != "completed") return null;
        if (entry.SuggestionClosed || entry.Suggestion is not { Length: > 0 }) return null;
        if (entry.SuggestionJobId is not { Length: > 0 } jobId || jobId != entry.Info.Id) return null;
        if (PermissionCard.IsVisible || PermissionMenu.IsVisible || pendingSend != null ||
            entry.DecidingDraft || entry.Info.Drafts is { Length: > 0 }) return null;
        return entry;
    }

    private void UpdateSuggestionView(bool animate = true, bool immediate = false)
    {
        if (CurrentSuggestionEntry()?.Suggestion is { Length: > 0 } text)
        {
            var display = SuggestionText.Fit(text);
            if (SuggestionLayer.Visibility != Visibility.Visible || suggestionHiding || displayedSuggestion != display)
            {
                suggestionAnimation++;
                suggestionHiding = false;
                displayedSuggestion = display;
                SuggestionGhostText.Text = display;
                AutomationProperties.SetName(SuggestionGhost, text);
                AutomationProperties.SetName(SuggestionKeycap, SuggestionText.KeycapLabel);
                SuggestionLayer.BeginAnimation(OpacityProperty, null);
                SuggestionLayer.Opacity = 1;
                SuggestionLayer.Visibility = Visibility.Visible;
                ApplySuggestionMetrics();
                if (animate && SystemParameters.ClientAreaAnimation)
                {
                    var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    };
                    SuggestionLayer.BeginAnimation(OpacityProperty, fade);
                    SuggestionLayer.Opacity = 1;
                }
            }
            UpdateHintVisibility();
            return;
        }
        HideSuggestionLayer(immediate || !animate);
    }

    private void HideSuggestionLayer(bool immediate)
    {
        if (SuggestionLayer.Visibility != Visibility.Visible)
        {
            suggestionHiding = false;
            displayedSuggestion = "";
            SuggestionLayer.Opacity = 0;
            UpdateHintVisibility();
            return;
        }
        if (suggestionHiding && !immediate) return;
        var version = ++suggestionAnimation;
        SuggestionLayer.BeginAnimation(OpacityProperty, null);
        if (immediate || !SystemParameters.ClientAreaAnimation)
        {
            suggestionHiding = false;
            SuggestionLayer.Opacity = 0;
            SuggestionLayer.Visibility = Visibility.Collapsed;
            displayedSuggestion = "";
            UpdateHintVisibility();
            return;
        }
        suggestionHiding = true;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            if (version != suggestionAnimation) return;
            suggestionHiding = false;
            SuggestionLayer.BeginAnimation(OpacityProperty, null);
            SuggestionLayer.Opacity = 0;
            if (SuggestionLayer.Visibility == Visibility.Visible && CurrentSuggestionEntry() is null)
            {
                SuggestionLayer.Visibility = Visibility.Collapsed;
                displayedSuggestion = "";
                UpdateHintVisibility();
            }
        };
        SuggestionLayer.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdateHintVisibility() =>
        Hint.Visibility = Prompt.Text.Length == 0 && SuggestionLayer.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

    private void ApplySuggestionMetrics()
    {
        var available = Prompt.ActualWidth - Prompt.Padding.Left - Prompt.Padding.Right;
        if (available <= 0) return;
        SuggestionKeycap.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var keycap = SuggestionKeycap.DesiredSize.Width + 12;
        SuggestionGhostText.MaxWidth = Math.Max(0, available - keycap);
    }

    private void AcceptSuggestion()
    {
        if (CurrentSuggestionEntry() is not { Suggestion: { Length: > 0 } text } entry) return;
        if (Prompt.Text.Length > 0) return; // Never overwrite input the user already typed.
        entry.AcceptSuggestion();
        Prompt.Text = text;
        Prompt.CaretIndex = Prompt.Text.Length;
        Prompt.Focus();
        UpdateSuggestionView(animate: false, immediate: true);
    }

    private void AcceptSuggestionClick(object sender, RoutedEventArgs e) => AcceptSuggestion();

    private void DismissSuggestion()
    {
        if (CurrentSuggestionEntry() is not { } entry) return;
        entry.DismissSuggestion();
        UpdateSuggestionView(animate: false, immediate: true);
    }

    private void SuggestionCompositionStarted(object sender, TextCompositionEventArgs e)
    {
        // IME composition begins before any text reaches Prompt.Text: hide at once and keep the
        // suggestion closed for this turn so composition preview is never covered.
        if (CurrentSuggestionEntry() is not { } entry) return;
        entry.DismissSuggestion();
        UpdateSuggestionView(animate: false, immediate: true);
    }

    private void ApplySuggestionSetting(bool enabled)
    {
        suggestionSettings = new SuggestionSettings(enabled);
        if (!enabled) ClearAllSuggestions();
        else UpdateSuggestionView(immediate: true);
    }

    private void ClearAllSuggestions()
    {
        foreach (var entry in entries) entry.ClearSuggestion();
        UpdateSuggestionView(animate: false, immediate: true);
    }

    private void ApplyJobSuggestion(Entry entry, JobInfo info)
    {
        // Both the entry's current job id and the completing snapshot id must agree, so a late
        // completion from an older turn can never attach its suggestion to a newer conversation.
        if (info.Id.Length == 0 || entry.Info.Id != info.Id) return;
        if (entry.SuggestionJobId == info.Id) return;
        if (info.State != "completed" || entry.Dropped) return;
        entry.SetSuggestion(SuggestionText.Normalize(info.Suggestion), info.Id);
    }

    // =====================================================================
    // Conversation helpers.
    // =====================================================================

    /// <summary>
    /// Completed turns of a tutor conversation, oldest first, trimmed to the backend budget:
    /// at most 24 messages, 8000 chars each and 20000 chars in total. Failed/cancelled questions,
    /// error bubbles and the in-flight pending bubble are never sent back as history.
    /// </summary>
    private static ChatTurn[] BuildHistory(Entry entry)
    {
        var picked = new List<ChatTurn>();
        var total = 0;
        for (int i = entry.Messages.Count - 1; i >= 0; i--)
        {
            var message = entry.Messages[i];
            if (message.State != "normal" || message.Failed || message.Text.Length == 0) continue;
            if (message.Role is not ("user" or "assistant")) continue;
            var text = message.Text;
            if (text.Length > MaxHistoryMessageChars)
            {
                var cut = MaxHistoryMessageChars - 6;
                if (char.IsHighSurrogate(text[cut - 1])) cut--; // never split a surrogate pair
                text = text[..cut] + "…（已截断）";
            }
            if (picked.Count >= MaxHistoryMessages || total + text.Length > MaxHistoryChars) break;
            picked.Add(new ChatTurn(message.Role, text));
            total += text.Length;
        }
        picked.Reverse();
        return picked.ToArray();
    }

    private static string BuildTranscript(Entry entry)
    {
        var builder = new StringBuilder();
        foreach (var message in entry.Messages)
        {
            if (message.State != "normal" || message.Failed || message.Text.Length == 0) continue;
            if (builder.Length > 0) builder.Append("\n\n");
            builder.Append(message.Role == "user" ? "你：" : "AI：").Append(message.Text);
            if (message.Attachments.Length > 0) builder.Append('\n').Append(message.Attachments);
        }
        return builder.ToString();
    }

    private static string BuildSingleTranscript(Entry entry)
    {
        var answer = entry.Info.State switch
        {
            "completed" => entry.Info.Answer,
            "failed" => entry.Info.Error,
            _ => ""
        };
        return answer.Length == 0 ? "" : $"问题：{entry.Prompt}\n\n回答：{answer}";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Sharing.Close();
        reminderTimer.Stop();
        offlineTimer.Stop();
        lifetime.Cancel();
        service.Dispose();
        lifetime.Dispose();
    }
}
