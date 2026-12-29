using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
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
    /// <summary>A role-specific action name. The route code is only what the legacy job endpoint needs.</summary>
    public string ActionCode(string? owner) => Code switch
    {
        "tutor" => "discussion",
        "lesson" => "design",
        "quiz" => owner == "teacher" ? "exercise" : "practice",
        "review" => owner == "teacher" ? "feedback" : "review",
        _ => "coach"
    };
    public string ActionLabel(string? owner) => Name;
}

internal sealed class ChatMessage(string role, string text, string state = "normal", string attachments = "") : INotifyPropertyChanged
{
    // Only bubbles created for the live turn float in; restored / revisited history is still.
    internal bool Fresh { get; set; }
    private string content = text;
    private string reasoning = "";
    private string status = state;
    private bool failed;
    private string quote = "";

    public string Role { get; } = role;
    /// <summary>Display-only summary of attachments sent with this user message (history stays text-only).</summary>
    public string Attachments { get; } = attachments;
    // Turn metadata lives on the messages, not on Entry: an Entry is the conversation identity;
    // each question/answer pair can use a different action without changing it.
    public string TurnId { get; internal set; } = Guid.NewGuid().ToString("N");
    public string ActionCode { get; init; } = "";
    public string ActionLabel { get; init; } = "";
    public string FollowMark { get; init; } = "";
    public string ReplyToTurnId { get; init; } = "";
    public string ReplyToActionLabel { get; init; } = "";
    public string SourcePrompt { get; init; } = "";
    public string JobId { get; set; } = "";
    public DeliveryPackage? Delivery { get; set; }
    public bool Exporting { get; set; }
    private SubagentCard? subagent;
    /// <summary>One-shot generator sub-agent routed by 备课讨论 (null for ordinary messages).</summary>
    public SubagentCard? Subagent
    {
        get => subagent;
        set
        {
            if (ReferenceEquals(subagent, value)) return;
            subagent = value;
            Changed(nameof(Subagent));
            Changed(nameof(HasSubagent));
        }
    }
    public bool HasSubagent => subagent != null;
    /// <summary>The exact selection attached to this question (kept separate from the prompt).</summary>
    public string Quote
    {
        get => quote;
        set { if (quote == value) return; quote = value; Changed(nameof(Quote)); Changed(nameof(HasQuote)); }
    }
    public bool HasQuote => Quote.Length > 0;
    /// <summary>Only AI answer bodies (never the user's bubble) can produce a quote selection.</summary>
    public bool CanSelectBody => Role != "user";
    public string Time { get; private set; } = DateTime.Now.ToString("HH:mm");
    public void MarkAnswered()
    {
        Time = DateTime.Now.ToString("HH:mm");
        Changed(nameof(Time));
    }
    internal void MarkSaved(string time)
    {
        if (string.IsNullOrWhiteSpace(time)) return;
        Time = time;
        Changed(nameof(Time));
    }
    public string Text { get => content; set { if (content == value) return; content = value; Changed(nameof(Text)); Changed(nameof(CanFollowUp)); } }
    /// <summary>The optional thinking chain that produced this answer; empty when none was returned.</summary>
    public string Reasoning { get => reasoning; set { if (reasoning == value) return; reasoning = value; Changed(nameof(Reasoning)); } }
    public string State { get => status; set { if (status == value) return; status = value; Changed(nameof(State)); Changed(nameof(CanFollowUp)); } }
    /// <summary>A question whose turn failed or was cancelled; excluded from later history.</summary>
    public bool Failed { get => failed; set { if (failed == value) return; failed = value; Changed(nameof(Failed)); Changed(nameof(CanFollowUp)); } }
    /// <summary>Only a completed, non-failed assistant result is a historical follow-up target.</summary>
    public bool CanFollowUp => Role == "assistant" && State == "normal" && !Failed && Text.Length > 0;
    private bool isTarget;
    public bool IsTarget
    {
        get => isTarget;
        internal set
        {
            if (isTarget == value) return;
            isTarget = value;
            Changed(nameof(IsTarget));
            Changed(nameof(FollowUpText));
            Changed(nameof(FollowUpAutomationName));
        }
    }
    public string FollowUpText => IsTarget ? "取消追问" : "追问此结果";
    public string FollowUpAutomationName => IsTarget ? "取消追问这条结果" : "针对这条结果追问";
    private bool located;
    /// <summary>Transient sidebar-location cue only; never persisted and never touches the conversation draft.</summary>
    public bool IsLocated
    {
        get => located;
        internal set { if (located == value) return; located = value; Changed(nameof(IsLocated)); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}

internal sealed class Entry(Mode mode, string prompt, string? owner, string? actionCode = null, string? actionLabel = null) : INotifyPropertyChanged
{
    public bool Local { get; init; }
    public string? Owner { get; } = owner;
    private JobInfo info = new("", "sending", "", "");
    private string? customTitle;

    /// <summary>The action that opened this conversation. Never use it for a later turn's submit mode.</summary>
    public Mode Mode { get; } = mode;
    /// <summary>Stable local conversation identity; B may map it to a Studio session id later.</summary>
    public string ConversationId { get; } = Guid.NewGuid().ToString("N");
    public string ActionCode { get; } = actionCode ?? mode.ActionCode(owner);
    public string ActionLabel { get; } = actionLabel ?? mode.ActionLabel(owner);
    public bool IsConversation => true;
    public string Prompt { get; } = prompt;
    public ObservableCollection<ChatMessage> Messages { get; } = [];
    private JobUsage completedUsage = new();
    public JobUsage Usage => JobUsage.Sum(completedUsage, info.Usage);
    public int Rounds => IsConversation
        ? Messages.Count(message => message.Role == "user")
        : info.Id.Length > 0 || Active ? 1 : 0;
    public ChatMessage? Pending { get; set; }
    public ChatMessage? PendingUser { get; set; }
    public bool Dropped { get; set; }
    /// <summary>Local files produced for a completed quiz job ("text + file delivery").</summary>
    public DeliveryPackage? Delivery { get; set; }
    public bool Exporting { get; set; }
    public string Title => !string.IsNullOrWhiteSpace(customTitle) ? customTitle! : Prompt.ReplaceLineEndings(" ");
    public string Caption { get; internal set; } = $"{actionLabel ?? mode.ActionLabel(owner)} · {DateTime.Now:HH:mm}";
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
    // Final sidebar metadata is only a display copy of the encrypted Studio session summary.
    // Nothing is inferred or saved here; edits go through StudioApi.PatchSessionAsync.
    private string sidebarSubject = "";
    private string sidebarStage = "";
    private string sidebarTopic = "";
    private bool sidebarExpanded;
    public string SubjectTag => Owner is "student" or "teacher"
        ? (sidebarSubject.Length > 0 ? sidebarSubject : Owner == "teacher" ? "未分类" : "综合") : "";
    public Visibility SubjectTagVisibility => SubjectTag.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string SidebarTitle => Title;
    public string SidebarSubject => sidebarSubject;
    public string SidebarStage => sidebarStage;
    public string SidebarTopic => sidebarTopic;
    public string SidebarMetaLine => Owner == "teacher" && sidebarSubject.Length + sidebarStage.Length + sidebarTopic.Length > 0
  ? $"{(sidebarSubject.Length > 0 ? sidebarSubject : "未分类")} · {(sidebarStage.Length > 0 ? sidebarStage : "未设置")} · {(sidebarTopic.Length > 0 ? sidebarTopic : "未命名课题")}"
  : Caption;
  public string SidebarTitleHint => Owner == "student"
  ? $"主学科：{SubjectTag}\n知识点：{(sidebarTopic.Length > 0 ? sidebarTopic : "未分类")}\n原问题：{Prompt}"
  : $"学科：{(sidebarSubject.Length > 0 ? sidebarSubject : "未分类")}\n年级：{(sidebarStage.Length > 0 ? sidebarStage : "未设置")}\n课题：{(sidebarTopic.Length > 0 ? sidebarTopic : "未命名课题")}\n标题：{Title}";
    public string SidebarSubjectHint => Owner == "student" ? $"主学科：{SubjectTag}（自动首次识别，可手动修改）" : $"学科：{SidebarMetaLine}";
    public bool SidebarExpanded => sidebarExpanded;
    public Visibility SidebarDetailsVisibility => sidebarExpanded ? Visibility.Visible : Visibility.Collapsed;
    public string ExpandLabel => sidebarExpanded ? "收起" : "明细";
    public string ExpandHint => sidebarExpanded ? "收起动作明细（不切换会话）" : "展开动作明细（不切换会话）";
    public ObservableCollection<ChatMessage> ActionRows { get; } = [];
    public Visibility NoActionsVisibility => ActionRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    internal void SetSidebarMeta(string? subject, string? stage, string? topic)
    {
        sidebarSubject = (subject ?? "").Trim();
        sidebarStage = Owner == "teacher" ? (stage ?? "").Trim() : "";
        sidebarTopic = (topic ?? "").Trim();
        foreach (var name in new[] { nameof(SubjectTag), nameof(SubjectTagVisibility), nameof(SidebarTitle),
                     nameof(SidebarMetaLine), nameof(SidebarTitleHint), nameof(SidebarSubjectHint) })
            PropertyChanged?.Invoke(this, new(name));
    }
    internal void RefreshSidebarActions()
    {
        ActionRows.Clear();
        foreach (var message in Messages.Where(m => m.Role == "assistant" && m.CanFollowUp))
            ActionRows.Add(message);
        PropertyChanged?.Invoke(this, new(nameof(NoActionsVisibility)));
    }
    internal void ToggleSidebarExpanded()
    {
        sidebarExpanded = !sidebarExpanded;
        RefreshSidebarActions();
        foreach (var name in new[] { nameof(SidebarExpanded), nameof(SidebarDetailsVisibility), nameof(ExpandLabel), nameof(ExpandHint) })
            PropertyChanged?.Invoke(this, new(name));
    }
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
        if (info.Usage is { } usage) completedUsage = JobUsage.Sum(completedUsage, usage);
        DraftDeferred = DraftError = false;
        DraftResult = null;
        ClearSuggestion();
        info = new("", "sending", "", "");
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    internal void RestoreInfo(string jobId, string state, string answer, string? suggestionText)
    {
        LastWorkflow = null;
        info = new(jobId, state, answer, "", Suggestion: suggestionText);
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    public void Rename(string title)
    {
        customTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        PropertyChanged?.Invoke(this, new(nameof(Title)));
        PropertyChanged?.Invoke(this, new(nameof(SidebarTitle)));
        PropertyChanged?.Invoke(this, new(nameof(SidebarTitleHint)));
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
    // The active conversation is independent from whether a sidebar filter currently shows its row.
    // History.SelectedItem stays the visible highlight; filtering must never drop ownership/drafts.
    private Entry? taskSidebarSelectedEntry;
    private bool clearingHistory;
    /// <summary>Optional UI test seam for clear-all decisions; production leaves this null.</summary>
    internal static Func<Window, string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>? ClearAllPromptOverride;

    private MessageBoxResult ShowClearAllPrompt(string text, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
        ClearAllPromptOverride?.Invoke(this, text, caption, buttons, image) ??
        MessageBox.Show(this, text, caption, buttons, image);
    private Entry? Selected => taskSidebarSelectedEntry is { Dropped: false } entry &&
        entry.Owner == activeAccount && entries.Contains(entry) ? entry : null;
    private StudyReminders? reminders;
    private bool reminderNoticeShown;
    private Window? reminderNotice;
    private readonly DispatcherTimer reminderTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer offlineTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer usageHideTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private bool usagePinned;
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
    private readonly HashSet<PendingAttachment> freshAttachments = [];
    private int attachmentFlipVersion;
    private readonly SolidColorBrush composerBorderBrush = new(Color.FromRgb(0xDC, 0xE5, 0xE6));
    private readonly ComposerFrameMotion composerFrame;
    private readonly ChatActionHandoff chatAction;
    private readonly HashSet<StackPanel> waitingAnimations = [];
    // The welcome illustration drifts a couple of DIPs and returns to rest, never touching layout.
    internal const double WelcomeBookFloatAmplitude = 2.5;
    internal const int WelcomeBookFloatHalfMs = 2800;
    // A slow 2.5 DIP bob over 2.8 s stays fluid at 20 fps and does not pin the compositor at 60.
    private const int WelcomeBookFloatFps = 20;
    private bool welcomeBookFloating;
    private int scrollRequest;
    private bool followConversation = true;
    /// <summary>Offline sessions use the reserved local-model gateway; online uses API-reported capabilities.</summary>
    private IMultimodalGateway Multimodal => service.Offline ? offlineMultimodal : onlineMultimodal;

    private bool LessonDiscussion => teacher && mode.Code == "tutor";
    /// <summary>All five actions use the same conversation timeline and composer.</summary>
    private bool Conversational => Options.Contains(mode);
    private bool WorkflowAvailable => !service.Offline && AccountCurrent && CanShow(mode) &&
        mode.Code is "tutor" or "coach" or "lesson";
    /// <summary>True when the composer is asking a follow-up inside the selected conversation.</summary>
    private bool Following => Selected is { IsConversation: true };
    private bool FollowingActive => Selected is { IsConversation: true, Active: true };
    private bool chatKeepCurrentActionOnSelect;
    // Selecting a history row only mirrors that turn's action on the mode radio. It must not be
    // treated as the user clicking 练习生成 / 作业点评 (which would open the workbench page and
    // hide the very conversation the reader asked to reopen).
    private bool syncingHistoryAction;

    internal MainWindow(Backend service, Status status)
    {
        this.service = service;
        this.status = status;
        InitializeComponent();
        InitPomodoro();
        InitBackgroundTasks();
        _ = DeliveryBuilder.WarmUpAsync();
        Answer.Progressive = true;
        Answer.RememberRecent = true;
        AttachmentList.ItemsSource = pendingAttachments;
        WelcomeBook.Loaded += (_, _) => SyncWelcomeBookFloat();
        WelcomeBook.IsVisibleChanged += (_, _) => SyncWelcomeBookFloat();
        composerFrame = new ComposerFrameMotion(ComposerFrameLayer, ComposerFrame, Composer);
        chatAction = new ChatActionHandoff(Run, ChatStop, SendStopSlot);
        ComposerFrame.BorderBrush = composerBorderBrush;
        AnimateComposerBorder(false, animate: false);
        Composer.IsKeyboardFocusWithinChanged += (_, e) => AnimateComposerBorder((bool)e.NewValue);
        Motion.AnimationSettingChanged += OnMotionSettingChanged;
        Activated += (_, _) => RefreshWaitingAnimations();
        Deactivated += (_, _) => RefreshWaitingAnimations();
        StateChanged += (_, _) => { RefreshWaitingAnimations(); SyncWelcomeBookFloat(); };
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
        usageHideTimer.Tick += (_, _) => HideUsagePopupIfIdle();
        Deactivated += (_, _) => CloseUsagePopup();
        PreviewMouseDown += WindowPreviewMouseDown;
        InitModeDropdown();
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
        // Keep the docked drawer and the workspace inset in sync when the window is resized.
        SizeChanged += (_, _) =>
        {
            var drawerProgress = (double)GetValue(DrawerProgressProperty);
            if (drawerProgress > 0) LayoutFileDrawer(drawerProgress);
        };
        History.ItemsSource = taskSidebarVisibleEntries;
        TaskSidebarInit();
        Study.PreviewChanged += text => StudyPreview.Text = text;
        // 今日学习 is the online student's home page; every "back to home" control returns there.
        // 学习教练 is a regular chat mode (entered from 今日学习), not the home page.
        Study.Back += ReturnHome;
        Archive.Back += ReturnHome;
        CoachHome.Back += ShowTasks;
        CoachHome.AskRequested += OpenCoachFromToday;
        CoachHome.OpenConversationRequested += OpenCoachConversation;
        Archive.MapRequested += OpenPersonalGrowthMap;
        Sharing.Back += ReturnHome;
        Textbook.Back += ShowTasks;
        TeachingDesk.Back += ShowTasks;
        TeachingDesk.StageSelected += TeachingStageSelected;
        TeachingDesk.PreviewSelectionChanged += OnTeachingPreviewSelectionChanged;
        TeachingDesk.DeliveryReady += pkg => { if (TeachingDesk.IsVisible) OpenDeliveryPreview(pkg); };
        ExerciseGenerator.ConfigureStandalone("exercise");
        ReviewGenerator.ConfigureStandalone("review");
        ExerciseGenerator.Back += ShowTasks;
        ReviewGenerator.Back += ReturnHome;
        ExerciseGenerator.PreviewSelectionChanged += OnTeachingPreviewSelectionChanged;
        ReviewGenerator.PreviewSelectionChanged += OnTeachingPreviewSelectionChanged;
        ExerciseGenerator.DeliveryReady += pkg => { if (ExerciseGenerator.IsVisible) OpenDeliveryPreview(pkg); };
        ReviewGenerator.DeliveryReady += pkg => { if (ReviewGenerator.IsVisible) OpenDeliveryPreview(pkg); };
        TeachingDesk.RecordProgress += (stage, id, status, pkg) => OnSubagentProgress(stage, id, status, pkg);
        ExerciseGenerator.RecordProgress += (stage, id, status, pkg) => OnSubagentProgress(stage, id, status, pkg);
        ReviewGenerator.RecordProgress += (stage, id, status, pkg) => OnSubagentProgress(stage, id, status, pkg);
        PracticeLoop.Back += ReturnHome;
        Trash.BackRequested += ShowTasks;
        Trash.SessionRestored += OnTrashSessionRestored;
        PracticeLoop.CoachRequested += OpenCoachFromPractice;
        PracticeLoop.ReferenceRequested += OnPracticeReferenceRequested;
        InitializeOutcomeReferences();
        PracticeLoop.ArchiveRequested += OpenStudyArchive;
        PracticeLoop.BookmarksChanged += Round2HomeInvalidate;
        Archive.ReminderChanged += SetReminders;
        reminderTimer.Tick += (_, _) => RefreshReminder();
        reminderTimer.Start();
        offlineTimer.Tick += CheckOfflineLease;
        ModelSelector.DelegationChanged += enabled =>
        {
            CancelSend();
            if (WorkflowAvailable && Selected is { } entry && entry.Owner == activeAccount)
                entry.AutoDelegate = enabled;
            if (!enabled) Workflow.Visibility = Visibility.Collapsed;
            RefreshWorkflow();
        };
        ModelSelector.WorkflowRequested += () => Workflow.Visibility = Visibility.Visible;
        Workflow.StopRequested += StopJob;
        // Workspace/archive/sharing pages use EnterPage's shared 240 ms page rhythm instead.
        Motion.OnShow(Workflow, DeliveryPanel, PermissionCard, PermissionMenu, JumpToLatest, StudyNotice);
        Run.IsEnabledChanged += (_, e) => { if ((bool)e.NewValue) Motion.Enter(Run, 0, Motion.Feedback); };
        History.PreviewMouseLeftButtonDown += (_, _) => ShowTasks();
        AccountMenu.SettingsRequested += () => _ = OpenSettingsAsync();
        AccountMenu.LogoutRequested += () => _ = LogoutAsync();
        foreach (var button in new[] { NewTaskButton, SharingButton, Account })
        {
            button.RenderTransform = new TranslateTransform();
            button.MouseEnter += SidebarButtonHover;
            button.MouseLeave += SidebarButtonHover;
        }
        foreach (var element in new FrameworkElement[] { BrandDetails, HistoryHeader, ApiDetails, AccountName })
            element.RenderTransform = sidebarDetailOffset;
        foreach (var element in new FrameworkElement[] { NewTaskText, SharingLabel, StudyDetails })
            element.RenderTransform = sidebarTextOffset;
        foreach (var element in new FrameworkElement[] { NewTaskGlyph, StudyGlyph })
            element.RenderTransform = sidebarIconOffset;
        TaskSidebarTools.RenderTransform = sidebarToolsOffset;
        LayoutSidebar(1);
        History.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(HistoryScrolled));
        HistoryArea.SizeChanged += (_, _) => QueueHistoryGlow(false);
        service.Exited += OnBackendExited;
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
        Question.RenderTransform = Hint.RenderTransform = modeTextOffset;
        TutorMode.IsChecked = true;
        ApplyAccountModes();
        UpdateComposer();
        AnimateComposerBorder(Composer.IsKeyboardFocusWithin, IsLoaded && Motion.Enabled);
        Render();
        RenderModelMenu();
        RefreshInput();
        InitializeQuoteWorkflow();
        InitializeExcerptEditor();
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
        Account.IsEnabled = false;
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
            EmptyText.Text = "本地服务不可用，点击左下角账户菜单中的「设置」重试";
            return false;
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { return false; }
        finally
        {
            Account.IsEnabled = true;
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
            KeyState.Text = "本地服务已断开，点击左下角账户菜单中的「设置」重试或重启应用。";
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
        QueueHistoryGlow(false);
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

    private void ShowTrash(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent) return;
        if (Trash.IsVisible) { ShowTasks(); return; }
        ClosePermissions();
        CloseUsagePopup();
        DismissSelection();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        Study.Connect(null, lifetime.Token);
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        Trash.Open(service, lifetime.Token, service.AccountRoot);
        EnterPage(Trash);
    }

    private void ShowSharing(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent) return;
        if (Sharing.IsVisible) { ShowTasks(); return; }
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        Sharing.Open(service, lifetime.Token);
        EnterPage(Sharing);
    }

    private void ShowTextbook(object sender, RoutedEventArgs e)
    {
        if (!AccountCurrent || !teacher || service.Offline) return;
        if (Textbook.IsVisible) { ShowTasks(); return; }
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        Study.Connect(null, lifetime.Token);
        Textbook.Open(service, lifetime.Token, selectedModel?.Id, selectedEffort);
        EnterPage(Textbook);
    }

    private void ShowStudy(object sender, RoutedEventArgs e)
    {
        if (!ActiveStudent) return;
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        Study.Refresh(reloadMemories: true);
        Study.SetBackLabel(ActiveStudent && !service.Offline ? "返回今日学习" : "返回对话");
        EnterPage(Study);
    }

    private void ShowTasks()
    {
        // Capture the practice snapshot before the practice page is closed and its records cleared.
        CapturePracticeReferenceCandidates();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        // Teacher's chat timeline is dedicated to open lesson discussion; the three production
        // stages live on their own workbench pages.
        if (teacher && mode.Code is "lesson" or "quiz" or "review")
        {
            mode = Options[0];
            syncingTeachingStage = true;
            try { TutorMode.IsChecked = true; }
            finally { syncingTeachingStage = false; }
            UpdateComposer();
            RefreshInput();
        }
        else if (ActiveStudent && !service.Offline && mode.Code is "quiz" or "review")
        {
            // Student's 练习生成 / 作业点评 live on their own workbench pages, never in the composer.
            mode = Options.First(o => o.Code == "coach");
            syncingTeachingStage = true;
            try { CoachMode.IsChecked = true; }
            finally { syncingTeachingStage = false; }
            UpdateComposer();
            RefreshInput();
        }
        EnterPage(TaskArea);
        if (teacher && Modes.Visibility == Visibility.Visible)
            Dispatcher.BeginInvoke(new Action(() => PositionModeAccent(false)), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Back to the student's home page: 今日学习 for online students, the conversation workspace
    /// for teachers and offline sessions (今日学习 needs the local /coach/* endpoints).
    /// </summary>
    private void ReturnHome()
    {
        if (ActiveStudent && !service.Offline) OpenCoachHome();
        else ShowTasks();
    }

    // ---------------------------------------------------------------- teacher stage workbench

    private bool syncingTeachingStage;

    private void OpenTeachingStage(string stageKey, string? projectId = null, bool autoRun = false)
    {
        if (!AccountCurrent || !teacher || service.Offline) return;
        ClosePermissions();
        CloseUsagePopup();
        DismissSelection();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        Study.Connect(null, lifetime.Token);
        var stage = TeachingDeskView.NormalizeStage(stageKey);
        var target = stage == "exercise" ? ExerciseGenerator : stage == "review" ? ReviewGenerator : TeachingDesk;
        target.Open(service, lifetime.Token, stage, selectedModel?.Id, selectedEffort, projectId, autoRun);
        EnterPage(target);
    }

    /// <summary>
    /// Student's workbench pages: 练习生成 opens the practice loop (生成 → 提交 → 诊断 → 教练记忆分析)
    /// and 作业点评 opens the student review generator. Neither one uses the chat composer.
    /// </summary>
    private void OpenStudentStage(string stageKey)
    {
        if (!ActiveStudent || service.Offline) return;
        ClosePermissions();
        CloseUsagePopup();
        DismissSelection();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        if (stageKey == "quiz")
        {
            ReviewGenerator.Close();
            PracticeLoop.Open(service, lifetime.Token, selectedModel?.Id, selectedEffort);
            EnterPage(PracticeLoop);
            return;
        }
        PracticeLoop.Close();
        ReviewGenerator.Open(service, lifetime.Token, "review", selectedModel?.Id, selectedEffort,
            null, false, student: true);
        EnterPage(ReviewGenerator);
    }

    /// <summary>Back from the practice loop to the 学习教练 conversation.</summary>
    private void OpenCoachFromPractice()
    {
        // Refresh local candidates before ShowTasks closes the practice page and clears its records.
        RefreshPracticeReferenceCandidates();
        ShowTasks();
        var coach = Options.First(o => o.Code == "coach");
        if (mode == coach) return;
        mode = coach;
        syncingTeachingStage = true;
        try { CoachMode.IsChecked = true; }
        finally { syncingTeachingStage = false; }
        UpdateComposer();
        RefreshInput();
    }

    private void TeachingStageSelected(string stageKey)
    {
        var index = TeachingDeskView.NormalizeStage(stageKey) switch
        {
            "exercise" => Array.IndexOf(Options, Options.First(o => o.Code == "quiz")),
            "review" => Array.IndexOf(Options, Options.First(o => o.Code == "review")),
            _ => Array.IndexOf(Options, Options.First(o => o.Code == "lesson")),
        };
        mode = Options[index];
        syncingTeachingStage = true;
        try
        {
            var radio = (RadioButton)Modes.Children[index];
            if (radio.IsChecked != true) radio.IsChecked = true;
        }
        finally { syncingTeachingStage = false; }
        PositionModeAccent(false);
    }

    /// <summary>
    /// Switches between the workspace, study room, archive and sharing pages on the shared
    /// 240 ms page rhythm. The outgoing page is removed from layout immediately, so the
    /// incoming page only tweens opacity and a small translate; nothing is measured per frame.
    /// </summary>
    private void EnterPage(FrameworkElement page)
    {
        // Clicking an already active page (e.g. ShowTasks on every history selection) must not
        // replay its entrance or restart a reveal that is still in flight.
        var wasVisible = page.Visibility == Visibility.Visible;
        foreach (var candidate in new FrameworkElement[] { TaskArea, Study, Archive, CoachHome, Sharing, Textbook, TeachingDesk, ExerciseGenerator, ReviewGenerator, PracticeLoop, NotebookHost, Trash })
        {
            if (ReferenceEquals(candidate, page) || candidate.Visibility != Visibility.Visible) continue;
            candidate.BeginAnimation(UIElement.OpacityProperty, null);
            if (candidate.RenderTransform is TranslateTransform { IsFrozen: false } offset)
            {
                offset.BeginAnimation(TranslateTransform.YProperty, null);
                offset.Y = 0;
            }
            candidate.Visibility = Visibility.Collapsed;
        }
        if (!ReferenceEquals(page, TaskArea)) CloseHomePopups();
        if (!ReferenceEquals(page, NotebookHost)) NotebookLeave();
        if (!ReferenceEquals(page, TaskArea)) ConversationExportClose();
        if (wasVisible) return;
        page.Visibility = Visibility.Visible;
        if (!IsLoaded || !Motion.Enabled) return;
        Motion.Enter(page, 10, Motion.Page);
    }

    private void ResetAccountView()
    {
        // 旧账户的在途变式任务/结果/轻提示绝不能带入新账户；强制收尾（不是导航停靠）。
        CoachHome.ForceClose();
        ResetBackgroundNotices();
        Answer.ClearRecent();
        ClearAllSuggestions();
        ResetPermissions();
        DismissSelection();
        ClearPendingQuote();
        ResetChatReferences();
        ClearChatFollowTarget(cancelPending: true);
        History.SelectedItem = null;
        ResetChatHistoryView();
        NotebookReset();
        Round2HomeInvalidate();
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
        // Offline sessions keep the student conversation mode but present it as basic Q&A.
        // The read-only study archive is local, so it stays available while offline.
        CoachMode.Content = service.Offline ? "本地问答" : "学习教练";
        TutorMode.Content = service.Offline ? "本地问答" : "备课讨论";
        var switched = activeAccount != service.Username;
        if (switched)
        {
            activeAccount = service.Username;
            ResetAccountView();
        }
        OnExcerptAccountModesChanged();
        // 今日学习 is the online student's home page: right after sign-in or an account switch,
        // land on the daily plan instead of the chat workspace. Teachers, offline sessions and
        // signed-out shells keep the conversation workspace.
        var landOnToday = switched && ActiveStudent && !service.Offline;
        if (!landOnToday) ShowTasks();
        History.Items.Filter = item => item is Entry row && Owns(row) && CanShow(row.Mode);
        StudyButton.Visibility = ActiveStudent ? Visibility.Visible : Visibility.Collapsed;
        TextbookButton.Visibility = AccountCurrent && teacher && !service.Offline ? Visibility.Visible : Visibility.Collapsed;
        TutorMode.ToolTip = teacher ? "开放式备课讨论（多轮对话打磨想法；结论可在备课设计中一键导入）" : null;
        LessonMode.ToolTip = teacher && !service.Offline ? "打开备课设计工作台：教案参数、草稿确认与 Word 导出" : null;
        QuizMode.ToolTip = teacher && !service.Offline ? "打开独立的练习生成器：按命题参数直接生成练习卷并交付 Word / Markdown / 试卷图片"
            : ActiveStudent && !service.Offline ? "打开练习闭环工作台：生成练习 → 提交作答 → 诊断 → 交给教练记忆分析" : null;
        ReviewMode.ToolTip = teacher && !service.Offline ? "打开独立的作业点评生成器：原题对照、作答图片上传与评分错因报告"
            : ActiveStudent && !service.Offline ? "打开作业点评工作台：题目对照、作答照片上传与得分错因报告" : null;
        Study.Connect(ActiveStudent ? service : null, lifetime.Token);
        StudyNotice.IsEnabled = true;
        reminders = null;
        if (ActiveStudent)
        {
            try { reminders = StudyReminders.Load(DateTime.Now, service.AccountRoot); }
            catch (Exception ex)
            {
                // A data directory that cannot be read or written must not block the session:
                // reminders stay off for this run and the real reason is reported once.
                var today = DateOnly.FromDateTime(DateTime.Now);
                reminders = new StudyReminders(false, today, today);
                if (!reminderNoticeShown)
                {
                    reminderNoticeShown = true;
                    ShowReminderNotice(ReminderFailureText(ex) + "\n\n本次运行暂不提醒。");
                }
            }
        }
        RefreshReminder();
        var signedIn = activeAccount != null;
        var revealModes = signedIn && Modes.Visibility != Visibility.Visible;
        if (signedIn)
        {
            Modes.Visibility = Visibility.Visible;
            ModeSelectorButton.Visibility = Visibility.Visible;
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
            ModeSelectorButton.Visibility = Visibility.Collapsed;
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
        SyncFileDrawer();
        if (AccountCurrent) _ = ChatEnsureHistoryLoadedAsync();
        if (landOnToday && AccountCurrent && ActiveStudent && !service.Offline)
            OpenCoachHome();
    }

    // ---------------------------------------------------------------- right-side file drawer

    private string drawerAccount = "";
    private bool drawerOpen;
    private const double DrawerMaxWidth = 470;
    // The workspace never gets narrower than this while the drawer is open; the drawer
    // shrinks below its preferred width instead of covering the chat.
    private const double WorkspaceMinWidth = 360;
    private double workspaceLeftInset = SidebarExpandedWidth;
    private double workspaceRightInset;

    private void UpdateWorkspaceMargins()
    {
        var target = new Thickness(workspaceLeftInset, 0, workspaceRightInset, 0);
        if (WorkspaceHost.Margin != target) WorkspaceHost.Margin = target;
    }

    // Mirror of the left sidebar rail: a single reversible progress value drives both the drawer
    // slide and the handle position/arrow, so a second click mid-slide reverses smoothly.
    private static readonly DependencyProperty DrawerProgressProperty = DependencyProperty.Register(
        "DrawerProgress", typeof(double), typeof(MainWindow),
        new PropertyMetadata(0d, (owner, args) => ((MainWindow)owner).LayoutFileDrawer((double)args.NewValue)));

    private void SyncFileDrawer()
    {
        if (!AccountCurrent)
        {
            drawerAccount = "";
            drawerOpen = false;
            FileDrawer.Disconnect();
            SnapFileDrawerClosed();
            DrawerToggle.Visibility = Visibility.Collapsed;
            return;
        }
        var root = service.AccountRoot;
        if (drawerAccount != activeAccount || !FileDrawer.IsConnected ||
            !string.Equals(FileDrawer.AccountRoot, root, StringComparison.OrdinalIgnoreCase))
        {
            drawerAccount = activeAccount ?? "";
            drawerOpen = false;
            FileDrawer.Disconnect();
            FileDrawer.Connect(root);
            SnapFileDrawerClosed();
        }
        DrawerToggle.Visibility = Visibility.Visible;
    }

    private void ToggleFileDrawer(object sender, RoutedEventArgs e)
    {
        if (drawerOpen) CloseFileDrawer();
        else OpenFileDrawer();
    }

    internal void OpenFileDrawer()
    {
        if (!AccountCurrent) return;
        SyncFileDrawer();
        if (!FileDrawer.IsConnected) FileDrawer.Connect(service.AccountRoot);
        if (drawerOpen && FileDrawer.IsVisible)
        {
            FileDrawer.RefreshView();
            return;
        }
        FileDrawer.RefreshView();
        ShowFileDrawer();
    }

    /// <summary>Opens the drawer and shows <paramref name="path"/> in the inline preview (delivery hand-off).</summary>
    internal bool OpenFileDrawerPreview(string path, string? title = null)
    {
        if (!AccountCurrent) return false;
        SyncFileDrawer();
        if (!FileDrawer.IsConnected) FileDrawer.Connect(service.AccountRoot);
        if (!FileDrawer.PreviewFile(path, title, dedicatedTab: true)) return false;
        if (!drawerOpen || !FileDrawer.IsVisible) ShowFileDrawer();
        return true;
    }

    private void ShowFileDrawer()
    {
        drawerOpen = true;
        if (TopBarFileDrawerMenuItem != null) TopBarFileDrawerMenuItem.Header = "收起文件栏";
        DrawerToggle.ToolTip = "收起文件与产物";
        AutomationProperties.SetName(DrawerToggle, "收起文件与产物");
        AnimateDrawerTo(1d);
    }

    internal void CloseFileDrawer()
    {
        drawerOpen = false;
        if (TopBarFileDrawerMenuItem != null) TopBarFileDrawerMenuItem.Header = "打开文件栏";
        DrawerToggle.ToolTip = "展开文件与产物";
        AutomationProperties.SetName(DrawerToggle, "展开文件与产物");
        AnimateDrawerTo(0d);
    }

    private void SnapFileDrawerClosed()
    {
        if (TopBarFileDrawerMenuItem != null) TopBarFileDrawerMenuItem.Header = "打开文件栏";
        BeginAnimation(DrawerProgressProperty, null);
        SetValue(DrawerProgressProperty, 0d);
        LayoutFileDrawer(0d);
    }

    private void AnimateDrawerTo(double target)
    {
        var from = (double)GetValue(DrawerProgressProperty);
        BeginAnimation(DrawerProgressProperty, null);
        if (Motion.Enabled && Math.Abs(from - target) > 0.0001)
        {
            // Set the base value after BeginAnimation so the animation starts from the current
            // on-screen position and reverts cleanly to the target when it finishes.
            var slide = Motion.Tween(from, target, Motion.Sidebar);
            BeginAnimation(DrawerProgressProperty, slide);
            SetValue(DrawerProgressProperty, target);
        }
        else
        {
            SetValue(DrawerProgressProperty, target);
            LayoutFileDrawer(target);
        }
    }

    private void LayoutFileDrawer(double progress)
    {
        progress = Motion.Clamp01(progress);
        var windowWidth = ActualWidth > 0 ? ActualWidth : Width;
        // Reserve at least WorkspaceMinWidth for the workspace; the drawer narrows instead of covering it.
        var available = Math.Max(0, windowWidth - workspaceLeftInset - WorkspaceMinWidth);
        var width = Math.Min(DrawerMaxWidth, available);
        if (width > 0 && Math.Abs(FileDrawer.Width - width) > 0.5) FileDrawer.Width = width;
        if (width <= 0) width = FileDrawer.Width > 0 ? FileDrawer.Width : DrawerMaxWidth;
        var visibleWidth = progress * width;
        if (progress > 0)
        {
            if (FileDrawer.Visibility != Visibility.Visible) FileDrawer.Visibility = Visibility.Visible;
            FileDrawer.BeginAnimation(OpacityProperty, null);
            FileDrawer.Opacity = 1;
        }
        else if (FileDrawer.Visibility != Visibility.Collapsed)
        {
            FileDrawer.Visibility = Visibility.Collapsed;
        }
        FileDrawer.DrawerOffset.X = width - visibleWidth;
        // The workspace yields the drawer's visible width so the drawer docks beside it, never over it.
        workspaceRightInset = visibleWidth;
        UpdateWorkspaceMargins();
        // Caption buttons (3 x 46 DIP) stay at the window edge with a 10 DIP gap. A closed drawer
        // leaves that 148 DIP reserve in TopBar; an open drawer covers it, so release it in step
        // with the same animated visible width instead of squeezing the mode selector at 950 x 660.
        var captionReserve = Math.Max(0d, 148d - visibleWidth);
        var topBarMargin = TopBar.Margin;
        if (Math.Abs(topBarMargin.Right - captionReserve) > 0.01)
            TopBar.Margin = new Thickness(topBarMargin.Left, topBarMargin.Top, captionReserve, topBarMargin.Bottom);
        // Handle sits on the drawer's inner (left) edge and travels with it, mirroring how
        // SidebarToggle stays flush with the moving right edge of SidebarColumn.
        DrawerToggle.Margin = new Thickness(0, 0, visibleWidth, 0);
        DrawerGlyphFlip.ScaleX = Motion.Lerp(1, -1, progress);
    }

    private Task ShowStatusAsync()
    {
        if (status == null) return Task.CompletedTask;
        Account.IsEnabled = true;
        if (service.Username is { } name) SetAccountState(name, $"已登录：{name}");
        else SetAccountState("未登录");
        if (service.Offline)
        {
            CheckOfflineLease(null, EventArgs.Empty);
            return RefreshModelsAsync();
        }
        if (service.GrantedUntil is { } until)
            ApiTitle.Text = $"已授权离线至 {until.LocalDateTime:MM-dd HH:mm}";
        if (service.GrantedUntil is null)
            ApiTitle.Text = status.Provider == "custom" ? $"自定义 · {status.Custom?.Name ?? "提供商"}" : "DeepSeek API";
        KeyState.Text = status.Provider == "custom"
            ? (status.Usable ? $"自定义提供商 · {status.Custom?.Name ?? "已配置"}"
                            : "自定义提供商未配置 · 前往「设置 → 密钥设置」配置")
            : status.LoadError ? "密钥无法解密，请前往「设置 → 密钥设置」重新保存。" :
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
        Account.IsEnabled = true;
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
            SetModelState("本地服务已断开，点击左下角账户菜单中的「设置」重试或重启应用。", false, false, false);
            return;
        }
        if (!service.Offline && !status.Usable)
        {
            SetModelState("配置提供商后加载模型（设置 → 密钥设置）", false, false, false);
            return;
        }
        SetModelState(service.Offline ? "正在检查本地模型…"
            : status.Provider == "custom" ? "正在读取自定义提供商模型…" : "正在读取 DeepSeek 模型列表…",
            false, true, false);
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
                service.Offline || status?.Usable == true);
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

    private void RenderModelMenu()
    {
        ModelSelector.SetState(models, selectedModel, selectedEffort, modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
        // 今日学习 may open before the model list finishes loading (student home landing);
        // keep its AI model choice in step with the selector.
        CoachHome.UpdateModel(selectedModel?.Id, selectedEffort);
    }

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

    private async void ToggleAccountMenu(object sender, RoutedEventArgs e)
    {
        CancelSend();
        // Signed out, auth lost or backend down: the account button reconnects / reopens login directly.
        if (status == null || service.AuthLost)
        {
            if (Sharing.IsVisible) ShowTasks();
            if (!await ReconnectAsync() || status == null) return;
            await ShowStatusAsync();
            return;
        }
        AccountMenu.Toggle(Account);
    }

    private void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.OemComma || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (Account.IsEnabled) _ = OpenSettingsAsync();
    }

    private async Task LogoutAsync()
    {
        AccountMenu.Close(animate: false);
        if (TeachingDesk.HasUnsavedOutcomeDraft)
        {
            var leave = MessageBox.Show(this,
                "「成果与版本」还有尚未保存成功的修改。退出账号会放弃这份未保存草稿；已保存的成果版本不受影响。\n\n仍要退出登录吗？",
                "成果草稿尚未保存", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (leave != MessageBoxResult.Yes) return;
            TeachingDesk.ForceClose();
        }
        Account.IsEnabled = false;
        CancelSend();
        if (NotebookHasUnsavedEdit && !await TryPrepareNotebookLeaveAsync())
        {
            Account.IsEnabled = true;
            return;
        }
        if (CoachHome.IsGenerating) await CoachHome.CancelBackground();
        else CoachHome.ForceClose();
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

    private async Task OpenSettingsAsync()
    {
        AccountMenu.Close(animate: false);
        if (status == null || service.AuthLost)
        {
            if (Sharing.IsVisible) ShowTasks();
            if (!await ReconnectAsync() || status == null) return;
            await ShowStatusAsync();
            return;
        }
        var dialog = new SettingsWindow(service, status, lifetime.Token) { Owner = this };
        dialog.SuggestionChanged += ApplySuggestionSetting;
        dialog.PomodoroChanged += ApplyPomodoroSetting;
        try
        {
            dialog.ShowDialog();
            if (dialog.Changed) { status = dialog.Current; await ShowStatusAsync(); }
        }
        finally
        {
            dialog.SuggestionChanged -= ApplySuggestionSetting;
            dialog.PomodoroChanged -= ApplyPomodoroSetting;
            ApplyPomodoroEnabled(PomodoroSettings.Load().Enabled);
        }
        suggestionSettings = SuggestionSettings.Load();
        UpdateSuggestionView(immediate: true);
    }

    private const double SidebarExpandedWidth = 258;
    private const double SidebarCollapsedWidth = 76;
    private bool sidebarCollapsed;
    private readonly TranslateTransform sidebarDetailOffset = new();
    private readonly TranslateTransform sidebarTextOffset = new();
    private readonly TranslateTransform sidebarIconOffset = new();
    private readonly TranslateTransform sidebarToolsOffset = new();

    // A single reversible animation drives both layout and content, so the handle
    // and the rail stay together even if a second click interrupts the first.
    private static readonly DependencyProperty SidebarProgressProperty = DependencyProperty.Register(
        "SidebarProgress", typeof(double), typeof(MainWindow),
        new PropertyMetadata(1d, (owner, args) => ((MainWindow)owner).LayoutSidebar((double)args.NewValue)));

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        var from = (double)GetValue(SidebarProgressProperty);
        sidebarCollapsed = !sidebarCollapsed;
        AccountMenu.Close(animate: false);
        RefreshReminder();
        var label = sidebarCollapsed ? "展开侧栏" : "收起侧栏";
        SidebarToggle.ToolTip = label;
        AutomationProperties.SetName(SidebarToggle, label);
        var target = sidebarCollapsed ? 0d : 1d;
        var slide = Motion.Enabled ? Motion.Tween(from, target, Motion.Sidebar) : null;
        BeginAnimation(SidebarProgressProperty, slide);
        SetValue(SidebarProgressProperty, target);
    }

    private void LayoutSidebar(double progress)
    {
        progress = Motion.Clamp01(progress);
        // Keep the wider reading surface throughout the transition. Moving its visual
        // avoids reformatting every paragraph, table and formula on every frame.
        var rail = Motion.Lerp(SidebarCollapsedWidth, SidebarExpandedWidth, progress);
        var insetLeft = progress >= 1 ? SidebarExpandedWidth : SidebarCollapsedWidth;
        if (workspaceLeftInset != insetLeft)
        {
            workspaceLeftInset = insetLeft;
            UpdateWorkspaceMargins();
            // A narrower sidebar frees room for the drawer, so re-measure it if it is showing.
            var drawerProgress = (double)GetValue(DrawerProgressProperty);
            if (drawerProgress > 0) LayoutFileDrawer(drawerProgress);
        }
        WorkspaceOffset.X = rail - insetLeft;
        SidebarColumn.Width = new GridLength(rail);
        SidebarGlyphFlip.ScaleX = Motion.Lerp(-1, 1, progress);
        var inset = Motion.Lerp(16, 20, progress);
        SidebarFooter.Margin = new Thickness(inset, 20, inset, 24);

        // Expand: icons leave, then labels and details arrive. Collapse: labels leave first and
        // icons return last. The reverse simply walks the same progress backwards.
        var detail = Motion.Stagger(progress, .44, .34);
        var text = Motion.Stagger(progress, .48, .30);
        var icon = 1 - Motion.Stagger(progress, .12, .30);
        var open = progress > .42;
        var visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BrandDetails.Visibility = HistoryHeader.Visibility = HistoryArea.Visibility =
            ApiDetails.Visibility = AccountName.Visibility = visibility;
        NewTaskText.Visibility = SharingLabel.Visibility = StudyDetails.Visibility = visibility;
        NewTaskGlyph.Visibility = StudyGlyph.Visibility =
            progress < .43 ? Visibility.Visible : Visibility.Collapsed;

        BrandDetails.Opacity = HistoryHeader.Opacity = HistoryArea.Opacity =
            ApiDetails.Opacity = AccountName.Opacity = detail;
        NewTaskText.Opacity = SharingLabel.Opacity = StudyDetails.Opacity = text;
        NewTaskGlyph.Opacity = StudyGlyph.Opacity = icon;
        // An invisible history must not keep keyboard or mouse focus while the rail is folded.
        HistoryArea.IsHitTestVisible = detail > .85;
        // Filter/edit tools row: longer fade + slight slide, and both buttons are disabled as it
        // leaves so a collapsing rail can never be pressed while it folds away.
        var tools = Motion.Stagger(progress, .32, .50);
        TaskSidebarTools.Visibility = progress > .32 ? Visibility.Visible : Visibility.Collapsed;
        TaskSidebarTools.Opacity = tools;
        TaskSidebarTools.IsHitTestVisible = tools > .85;
        TaskSidebarTools.IsEnabled = tools > .85;
        sidebarDetailOffset.X = Motion.Lerp(-5, 0, detail);
        sidebarTextOffset.X = Motion.Lerp(-7, 0, text);
        sidebarIconOffset.X = Motion.Lerp(-6, 0, icon);
        sidebarToolsOffset.X = Motion.Lerp(-8, 0, tools);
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

    // ---- History highlight: one persistent pill slides between rows. -----------------------
    // The rows themselves stay transparent, so there is no per-row selection visual to fade in
    // or out; only this Border moves, and it always starts from its current on-screen geometry.
    private bool historyGlowVisible, historyGlowQueued, historyGlowAnimatePending;
    private int historyMotionVersion;

    // ---- History rows: FLIP backfill for insert/delete/evict, soft reveal for new/renamed. ----
    // Rows are measured only at the moment the collection changes; per-frame work is a single
    // translate tween on the few realized containers, never a layout pass.

    private Dictionary<Entry, double> CaptureHistoryRows()
    {
        var positions = new Dictionary<Entry, double>();
        if (!History.IsVisible || History.ActualHeight < 1) return positions;
        foreach (var entry in entries)
        {
            if (History.ItemContainerGenerator.ContainerFromItem(entry) is not ListBoxItem item ||
                !item.IsVisible || item.ActualHeight < 1) continue;
            positions[entry] = item.TranslatePoint(new Point(0, 0), History).Y;
        }
        return positions;
    }

    private void QueueHistoryMotion(Dictionary<Entry, double>? before = null, Entry? added = null, Entry? renamed = null)
    {
        if (before is not { Count: > 0 } && added == null && renamed == null) return;
        var animate = Motion.Enabled;
        var version = ++historyMotionVersion;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (version != historyMotionVersion) return;
            if (!animate || !Motion.Enabled) return;
            if (before != null)
            {
                foreach (var pair in before)
                {
                    if (!entries.Contains(pair.Key)) continue;
                    if (History.ItemContainerGenerator.ContainerFromItem(pair.Key) is not ListBoxItem item ||
                        !item.IsVisible || item.ActualHeight < 1) continue;
                    if (item.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
                    {
                        offset = new TranslateTransform();
                        item.RenderTransform = offset;
                    }
                    var y = item.TranslatePoint(new Point(0, 0), History).Y;
                    var current = offset.Y;
                    // Start from the row's on-screen position, not its old layout slot, so an
                    // in-flight shift reverses cleanly when entries change twice quickly.
                    var from = pair.Value + current - y;
                    offset.Y = 0;
                    offset.BeginAnimation(TranslateTransform.YProperty,
                        Math.Abs(from) is > .5 and <= 160 ? Motion.Tween(from, 0, Motion.HistorySlide) : null);
                }
            }
            if (added != null && entries.Contains(added) &&
                History.ItemContainerGenerator.ContainerFromItem(added) is ListBoxItem addedItem &&
                addedItem.IsVisible)
            {
                if (addedItem.RenderTransform is not TranslateTransform { IsFrozen: false })
                    addedItem.RenderTransform = new TranslateTransform();
                Motion.Enter(addedItem, 7, Motion.Reveal);
            }
            if (renamed != null && entries.Contains(renamed) &&
                History.ItemContainerGenerator.ContainerFromItem(renamed) is ListBoxItem renamedItem &&
                renamedItem.IsVisible)
            {
                if (renamedItem.RenderTransform is not TranslateTransform { IsFrozen: false })
                    renamedItem.RenderTransform = new TranslateTransform();
                Motion.Enter(renamedItem, 3, Motion.Reveal);
            }
        }), DispatcherPriority.Loaded);
    }

    private void QueueHistoryGlow(bool animate)
    {
        if (animate) historyGlowAnimatePending = true;
        if (historyGlowQueued) return;
        historyGlowQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            historyGlowQueued = false;
            var animateNow = historyGlowAnimatePending;
            historyGlowAnimatePending = false;
            SyncHistoryGlow(animateNow);
        }), DispatcherPriority.Loaded);
    }

    private void SyncHistoryGlow(bool animate)
    {
        if (Selected is not { } entry ||
            History.ItemContainerGenerator.ContainerFromItem(entry) is not ListBoxItem container ||
            container.Template?.FindName("Row", container) is not FrameworkElement row ||
            !row.IsVisible || row.ActualHeight < 1 || row.ActualWidth < 1 ||
            HistoryOverlay.ActualHeight < 1)
        {
            HideHistoryGlow();
            return;
        }
        var origin = row.TranslatePoint(new Point(0, 0), HistoryOverlay);
        var top = Math.Max(0, origin.Y);
        var bottom = Math.Min(HistoryOverlay.ActualHeight, origin.Y + row.ActualHeight);
        if (bottom - top < 1) { HideHistoryGlow(); return; }
        var bounds = new Rect(origin.X, top, row.ActualWidth, bottom - top);
        if (!animate || !Motion.Enabled)
        {
            HistoryGlow.BeginAnimation(FrameworkElement.WidthProperty, null);
            HistoryGlow.BeginAnimation(FrameworkElement.HeightProperty, null);
            HistoryGlowOffset.BeginAnimation(TranslateTransform.XProperty, null);
            HistoryGlowOffset.BeginAnimation(TranslateTransform.YProperty, null);
            HistoryGlow.Width = bounds.Width;
            HistoryGlow.Height = bounds.Height;
            HistoryGlowOffset.X = bounds.X;
            HistoryGlowOffset.Y = bounds.Y;
            if (!historyGlowVisible)
            {
                historyGlowVisible = true;
                HistoryGlow.Visibility = Visibility.Visible;
            }
            return;
        }
        if (!historyGlowVisible)
        {
            historyGlowVisible = true;
            HistoryGlow.Width = bounds.Width;
            HistoryGlow.Height = bounds.Height;
            HistoryGlowOffset.X = bounds.X;
            HistoryGlowOffset.Y = bounds.Y;
            HistoryGlow.Visibility = Visibility.Visible;
            HistoryGlow.Opacity = 1;
            Motion.Enter(HistoryGlow, 0, Motion.HistorySlide);
            return;
        }
        Motion.Move(HistoryGlow, FrameworkElement.WidthProperty, bounds.Width, Motion.HistorySlide);
        Motion.Move(HistoryGlow, FrameworkElement.HeightProperty, bounds.Height, Motion.HistorySlide);
        Motion.Move(HistoryGlowOffset, TranslateTransform.XProperty, bounds.X, Motion.HistorySlide);
        Motion.Move(HistoryGlowOffset, TranslateTransform.YProperty, bounds.Y, Motion.HistorySlide);
    }

    private void HideHistoryGlow()
    {
        if (!historyGlowVisible && HistoryGlow.Visibility != Visibility.Visible) return;
        historyGlowVisible = false;
        HistoryGlow.BeginAnimation(UIElement.OpacityProperty, null);
        HistoryGlow.BeginAnimation(FrameworkElement.WidthProperty, null);
        HistoryGlow.BeginAnimation(FrameworkElement.HeightProperty, null);
        HistoryGlowOffset.BeginAnimation(TranslateTransform.XProperty, null);
        HistoryGlowOffset.BeginAnimation(TranslateTransform.YProperty, null);
        HistoryGlow.Visibility = Visibility.Collapsed;
        HistoryGlow.Opacity = 1;
    }

    private void HistoryScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 && e.HorizontalChange == 0 && e.ViewportHeightChange == 0 &&
            e.ViewportWidthChange == 0 && e.ExtentHeightChange == 0) return;
        QueueHistoryGlow(false);
    }

    private void ModeItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton item) return;
        CloseModeDropdown();
        // ModeChanged handles newly checked radios; clicking the already-selected radio must
        // still close the dropdown and bring the user to that mode's page from another view.
        if (item.IsChecked != true || syncingTeachingStage) return;
        var index = Modes.Children.IndexOf(item);
        if (index < 0 || index >= Options.Length) return;
        var code = Options[index].Code;
        if (code != mode.Code) return;
        if (!service.Offline && teacher && code is "lesson" or "quiz" or "review")
            OpenTeachingStage(code);
        else if (!service.Offline && ActiveStudent && code is "quiz" or "review")
            OpenStudentStage(code);
        else if (!TaskArea.IsVisible)
            ShowTasks();
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        var previous = Array.IndexOf(Options, mode);
        var index = Modes.Children.IndexOf((RadioButton)sender);
        if (index < 0 || index >= Options.Length) return;
        mode = Options[index];
        CloseModeDropdown();
        SyncModeSelectorLabel();
        if (syncingTeachingStage || syncingHistoryAction)
        {
            PositionModeAccent(IsLoaded, Motion.Page);
            return;
        }
        CloseUsagePopup();
        // Teacher's 备课设计 / 练习生成 / 作业点评 open dedicated workbench pages (like 教材工作台)
        // instead of sharing the open chat composer. Student modes keep the original chat timeline.
        if (!service.Offline && teacher && mode.Code is "lesson" or "quiz" or "review")
        {
            OpenTeachingStage(mode.Code);
            return;
        }
        // Student's 练习生成 / 作业点评 open the same kind of workbench pages (练习闭环 / 作业点评).
        if (!service.Offline && ActiveStudent && mode.Code is "quiz" or "review")
        {
            OpenStudentStage(mode.Code);
            return;
        }
        if (!TaskArea.IsVisible && (mode.Code is "coach" or "tutor"))
        {
            // The top bar mode selector is shared by every page; picking a chat mode from
            // 今日学习 / 共享平台 / 学习档案 etc. navigates back to its conversation view.
            ShowTasks();
            SyncModeSelectorLabel();
        }
        else if ((TeachingDesk.IsVisible || ExerciseGenerator.IsVisible || ReviewGenerator.IsVisible || PracticeLoop.IsVisible) &&
            mode.Code == (teacher ? "tutor" : "coach"))
        {
            ShowTasks();
        }
        if (previous != index)
        {
            // Changing the action only changes the highlight and the mode of the next send.
            // Keep the selected entry, messages, prompt, attachments and scroll position.
            CancelSend();
            ClosePermissions();
            // Changing the next action keeps a pending quote, but the old text selection belongs
            // to the previous toolbar context and collapses with its transient menu.
            DismissSelection();
            newChatAccess = CoachAccess.Ask;
            ModelSelector.SetDelegation(Selected?.AutoDelegate == true);
            EnsureChatTargetBelongsTo(Selected);
        }
        UpdateComposer();
        RefreshWorkflow();
        RefreshInput();
        if (!IsLoaded || previous == index) return;

        Motion.Enter(ResultArea, 9, Motion.Page);
        var animate = Motion.Enabled;
        PositionModeAccent(animate, Motion.Page);
        modeTextOffset.BeginAnimation(TranslateTransform.XProperty,
            animate ? Transition(12 * Math.Sign(index - previous), 0, Motion.Page) : null);
        var fade = animate ? Transition(0.2, 1, Motion.Page) : null;
        Question.BeginAnimation(OpacityProperty, fade);
        Hint.BeginAnimation(OpacityProperty, fade);
    }

    private void ModesResized(object sender, SizeChangedEventArgs e) => PositionModeAccent(false);

    private Color ComposerBaseColor => Conversational
        ? Color.FromRgb(0xC8, 0xDB, 0xD9)
        : Color.FromRgb(0xDC, 0xE5, 0xE6);

    private void AnimateComposerBorder(bool focused, bool animate = true)
    {
        var to = focused ? Color.FromRgb(0x55, 0xA9, 0x9D) : ComposerBaseColor;
        var from = composerBorderBrush.Color;
        composerBorderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        composerBorderBrush.Color = to;
        if (!animate || !Motion.Enabled || from == to) return;
        var fade = new ColorAnimation(from, to, TimeSpan.FromMilliseconds(Motion.Feedback))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        composerBorderBrush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
    }

    private void PositionModeAccent(bool animate, int ms = Motion.Reveal)
    {
        if (ModeAccent.Visibility != Visibility.Visible || !ModeAccent.IsVisible) return;
        var reference = (UIElement)(ModeAccent.Parent ?? ModeBar);
        double centerX;
        if (ModeSelectorButton.IsVisible)
        {
            centerX = ModeSelectorButton.TranslatePoint(new Point(ModeSelectorButton.ActualWidth / 2, 0), reference).X;
        }
        else
        {
            if (Modes.Visibility != Visibility.Visible) return;
            var button = (RadioButton)Modes.Children[Array.IndexOf(Options, mode)];
            if (button.Visibility != Visibility.Visible) return;
            centerX = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), reference).X;
        }
        var target = centerX - ModeAccent.Width / 2;
        // Start from the visible position even if the previous slide is still running.
        var from = AccentOffset.X;
        AccentOffset.X = target;
        AccentOffset.BeginAnimation(TranslateTransform.XProperty, animate ? Transition(from, target, ms) : null);
    }

    private static DoubleAnimation Transition(double from, double to, int ms = Motion.Reveal) =>
        Motion.Tween(from, to, ms);

    private void NewTask(object sender, RoutedEventArgs e)
    {
        ClosePermissions();
        DismissSelection();
        ClearPendingQuote();
        ClearReferenceSelection(clearPrefill: true);
        CloseUsagePopup();
        newChatAccess = CoachAccess.Ask;
        ClearAllSuggestions();
        ClearChatFollowTarget(cancelPending: true);
        ShowTasks();
        taskSidebarSelectedEntry = null;
        History.SelectedItem = null;
        ModelSelector.SetDelegation(false);
        UpdateComposer();
        Render();
        ClearInput(sender, e);
    }
    private void ClearInput(object sender, RoutedEventArgs e)
    {
        DismissSelection();
        ClearPendingAttachments();
        ClearPendingQuote();
        ClearReferenceSelection(clearPrefill: true);
        Prompt.Clear();
        Prompt.Focus();
        RefreshInput();
    }
    private void UseExample(object sender, RoutedEventArgs e)
    {
        // 3A: explicit example buttons fill an empty composer, but never wipe an unsent draft.
        OfferPrefill(mode.Example);
        RefreshInput();
        Prompt.Focus();
    }
    private void UseChatExample(object sender, RoutedEventArgs e)
    {
        OfferPrefill((string)((Button)sender).Content);
        RefreshInput();
        Prompt.Focus();
    }
    private void UseCoachExample(object sender, RoutedEventArgs e)
    {
        OfferPrefill((string)((Button)sender).Tag);
        RefreshInput();
        Prompt.Focus();
    }

    // 浮层各自在独立的弹层树里，所以任何到达窗口的点击都在它外面。
    private void WindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The context ring toggles itself, so only clicks elsewhere dismiss a pinned readout.
        if (UsagePopup.IsOpen && !IsInsidePopup(e.OriginalSource, UsagePopup) &&
            !IsInsideElement(e.OriginalSource, UsageTrigger)) CloseUsagePopup();
    }

    private static bool IsInsidePopup(object? source, System.Windows.Controls.Primitives.Popup popup) =>
        IsInsideElement(source, popup.Child);

    private static bool IsInsideElement(object? source, DependencyObject? target)
    {
        if (target == null) return false;
        var node = source as DependencyObject;
        while (node != null)
        {
            if (ReferenceEquals(node, target)) return true;
            DependencyObject? parent = null;
            if (node is Visual) parent = VisualTreeHelper.GetParent(node);
            parent ??= LogicalTreeHelper.GetParent(node);
            node = parent;
        }
        return false;
    }

    // 上下文窗口与缓存命中率放在模型选择旁：悬停圆环即见两行数值，点击可固定。
    private void UsageTriggerEnter(object sender, MouseEventArgs e)
    {
        usageHideTimer.Stop();
        UsagePopup.IsOpen = true;
    }

    private void UsageTriggerLeave(object sender, MouseEventArgs e) => usageHideTimer.Start();

    private void UsageSurfaceEnter(object sender, MouseEventArgs e) => usageHideTimer.Stop();

    private void UsageSurfaceLeave(object sender, MouseEventArgs e) => usageHideTimer.Start();

    private void UsageTriggerClick(object sender, RoutedEventArgs e)
    {
        usagePinned = !usagePinned;
        usageHideTimer.Stop();
        UsagePopup.IsOpen = usagePinned;
    }

    private void HideUsagePopupIfIdle()
    {
        usageHideTimer.Stop();
        if (usagePinned || UsageTrigger.IsMouseOver || UsageSurface.IsMouseOver) return;
        UsagePopup.IsOpen = false;
    }

    private void CloseUsagePopup()
    {
        usageHideTimer.Stop();
        usagePinned = false;
        UsagePopup.IsOpen = false;
    }

    private void StudyArchiveClick(object sender, RoutedEventArgs e) => OpenStudyArchive();

    private void CoachHomeClick(object sender, RoutedEventArgs e) => OpenCoachHome();

    /// <summary>
    /// Student's 今日学习 page: today's plan, review queue, variants, knowledge graph,
    /// mastery history, forgetting risk and periodic retest. Online students only —
    /// /coach/* is intentionally excluded from the offline read allow-list.
    /// </summary>
    private void OpenCoachHome() => OpenCoachHomeTab("today");

    private void OpenCoachHomeTab(string tab)
    {
        if (!ActiveStudent || service.Offline) return;
        ClosePermissions();
        CloseUsagePopup();
        DismissSelection();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        PracticeLoop.Close();
        Study.Connect(null, lifetime.Token);
        CoachHome.Open(service, lifetime.Token, tab, modelId: selectedModel?.Id, effort: selectedEffort);
        EnterPage(CoachHome);
    }

    /// <summary>第二轮第 9 阶段：学习档案的快捷入口直达今日学习的同一张个人成长地图。</summary>
    private void OpenPersonalGrowthMap() => OpenCoachHomeTab("graph");

    /// <summary>
    /// 从个人成长地图的“回到原对话”回到原来的 studio 会话与轮次；只定位已有记录，
    /// 不会新建对话、不会重发提问，也不会把已撤下来源的同名对话当替代。
    /// </summary>
    private async void OpenCoachConversation(string sessionId, string turnId)
    {
        if (!ActiveStudent || service.Offline || sessionId.Length == 0) return;
        var jump = await ResolveConversationJumpAsync(sessionId, turnId);
        if (jump.Entry is not { } entry)
        {
            CoachHome.ShowGrowthNotice(jump.Error);
            return;
        }
        if (!TaskSidebarSelectEntry(entry, clearFiltersIfHidden: true))
        {
            CoachHome.ShowGrowthNotice("无法在侧栏中打开原会话，未跳转到其他回答；请稍后重试。");
            return;
        }
        if (jump.Answer is not { } message) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(Selected, entry) && entry.Messages.Contains(message))
                TaskSidebarRevealMessage(entry, message);
        }), DispatcherPriority.Loaded);
    }

    /// <summary>From 今日学习 back into the 学习教练 conversation, optionally pre-filling a question.</summary>
    private void OpenCoachFromToday(string prompt)
    {
        ShowTasks();
        var coach = Options.First(o => o.Code == "coach");
        if (mode != coach)
        {
            mode = coach;
            syncingTeachingStage = true;
            try { CoachMode.IsChecked = true; }
            finally { syncingTeachingStage = false; }
            UpdateComposer();
        }
        // 3A: an unsent draft is never overwritten; the suggestion becomes an optional prefill.
        OfferPrefill(prompt ?? "");
        RefreshInput();
        Prompt.Focus();
    }

    /// <summary>Also reachable from the practice loop's 教练记忆分析 stage.</summary>
    private void OpenStudyArchive()
    {
        if (!ActiveStudent) return;
        Sharing.Close();
        Trash.Close();
        CoachHome.Close();
        Textbook.Close();
        PracticeLoop.Close();
        ReviewGenerator.Close();
        try
        {
            Archive.SetReminder(reminders?.Enabled == true);
            Archive.SetBackLabel(service.Offline ? "返回对话" : "返回今日学习");
            Archive.Open(service, lifetime.Token);
            EnterPage(Archive);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开学习档案：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Report a reminder failure without blocking: a modal box freezes the session (and any automation
    /// driving it) until someone answers, while reminders are already off for this run.
    /// </summary>
    private void ShowReminderNotice(string text)
    {
        try
        {
            // One window at a time: repeated failures update the open notice instead of stacking.
            if (reminderNotice is { IsLoaded: true } open)
            {
                if (open.Content is TextBlock shown) shown.Text = text;
                return;
            }
            var notice = new Window
            {
                Title = "学习提醒",
                Width = 560,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(18, 14, 18, 16),
                    FontSize = 13,
                    MaxWidth = 520,
                },
            };
            if (IsLoaded) notice.Owner = this;
            notice.Closed += (_, _) => { if (ReferenceEquals(reminderNotice, notice)) reminderNotice = null; };
            reminderNotice = notice;
            notice.Show();
        }
        catch (Exception)
        {
            // A notice must never take the session down.
        }
    }

    private string ReminderFailureText(Exception ex) =>
        $"无法读取或保存学习提醒设置。\n\n文件：{StudyReminders.SettingsPath(service.AccountRoot)}\n原因：{ex.GetType().Name}：{ex.Message}";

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
        catch (Exception ex)
        {
            // The user just asked for this change, so the reason is always worth showing.
            Archive.SetReminder(reminders?.Enabled == true);
            ShowReminderNotice(ReminderFailureText(ex));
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
            var tag = weekly
                ? data.Reports.Any(r => r.Week == StudyReminders.Week(due.Weekly)) ? "已归档周报" : "本机统计摘要"
                : "错题复习";
            var action = StudyReviewDialog.Ask(this, title, "内容来自本机学习档案。点击「去讨论」仅填入问题，不会自动发送。",
                body, "去讨论", "标为已读", tag, weekly ? "\uE8A5" : "\uE7C3");
            if (action == null || !ReferenceEquals(state, reminders) || !ActiveStudent) return;
            var updated = weekly ? state with { WeeklyRead = due.Weekly } : state with { DailyRead = due.Daily };
            updated.Save(accountRoot);
            reminders = updated;
            RefreshReminder();
            if (action.Value)
            {
                var prompt = weekly ? $"【周复盘】请结合 {StudyReminders.Week(due.Weekly)} 的记录，和我讨论下周如何改进。"
                    : $"【主动回忆】请带我复习截至 {due.Daily:yyyy-MM-dd} 到期的错题，先不要给答案。";
                if (string.IsNullOrWhiteSpace(Prompt.Text))
                {
                    NewTask(sender, e);
                    CoachMode.IsChecked = true;
                    OfferPrefill(prompt);
                }
                else
                {
                    // 3A: keep the unsent draft untouched. The reminder text is only offered as an
                    // explicit prefill choice; it is never forced over what the learner already wrote.
                    if (CoachMode.IsChecked != true) CoachMode.IsChecked = true;
                    ShowTasks();
                    OfferPrefill(prompt);
                    RefreshInput();
                }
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
        var before = CaptureAttachmentLayout();
        var added = false;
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
                var attachment = new PendingAttachment(info.Name, kind, File.ReadAllBytes(file));
                freshAttachments.Add(attachment);
                pendingAttachments.Add(attachment);
                added = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, $"无法读取「{Path.GetFileName(file)}」：{ex.Message}", "多模态附件",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        if (added && pendingSend != null) CancelSend();
        RefreshAttachmentUI(added ? before : null);
        RefreshInput();
        Prompt.Focus();
    }

    private void RemoveAttachmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PendingAttachment attachment }) return;
        var before = CaptureAttachmentLayout();
        if (!pendingAttachments.Remove(attachment)) return;
        freshAttachments.Remove(attachment);
        DiscardRemoteAttachment(attachment);
        if (pendingSend != null) CancelSend();
        RefreshAttachmentUI(before);
        RefreshInput();
        Prompt.Focus();
    }

    private Dictionary<PendingAttachment, Rect> CaptureAttachmentLayout()
    {
        var positions = new Dictionary<PendingAttachment, Rect>();
        if (AttachmentBar is not { IsVisible: true }) return positions;
        foreach (var item in pendingAttachments)
        {
            if (AttachmentList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container) continue;
            if (container.ActualWidth <= 0 || !container.IsVisible) continue;
            var origin = container.TranslatePoint(new Point(0, 0), AttachmentList);
            positions[item] = new Rect(origin.X, origin.Y, container.ActualWidth, container.ActualHeight);
        }
        return positions;
    }

    private void RefreshAttachmentUI(Dictionary<PendingAttachment, Rect>? before = null)
    {
        if (AttachmentBar == null) return;
        var total = pendingAttachments.Count;
        var uploaded = pendingAttachments.Count(x => x.RemoteId is { Length: > 0 });
        AttachmentBar.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (total == 0)
        {
            freshAttachments.Clear();
            attachmentFlipVersion++;
            AttachmentLabel.Text = "";
            AttachmentLabel.Visibility = Visibility.Collapsed;
            return;
        }
        AttachmentLabel.Text = uploadingAttachments
            ? (uploaded > 0 ? $"正在上传附件 {uploaded}/{total}" : $"正在上传 {total} 个附件")
            : uploaded > 0 && uploaded < total ? $"附件 {total} 个 · 已上传 {uploaded} 个" : $"附件 {total} 个";
        AttachmentLabel.Visibility = Visibility.Visible;
        if (before is { Count: > 0 }) QueueAttachmentFlip(before);
    }

    private void QueueAttachmentFlip(Dictionary<PendingAttachment, Rect> before)
    {
        var version = ++attachmentFlipVersion;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (version != attachmentFlipVersion) return;
            var after = CaptureAttachmentLayout();
            var animate = Motion.Enabled && IsLoaded && IsVisible && WindowState != WindowState.Minimized;
            foreach (var (item, old) in before)
            {
                if (!after.TryGetValue(item, out var now) || !pendingAttachments.Contains(item)) continue;
                var dx = old.X - now.X;
                var dy = old.Y - now.Y;
                if (Math.Abs(dx) < .5 && Math.Abs(dy) < .5) continue;
                if (!animate) continue;
                if (AttachmentList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container) continue;
                var slide = new TranslateTransform(dx, dy);
                container.RenderTransform = slide;
                slide.BeginAnimation(TranslateTransform.XProperty, Motion.Tween(dx, 0, Motion.Reveal));
                slide.BeginAnimation(TranslateTransform.YProperty, Motion.Tween(dy, 0, Motion.Reveal));
            }
        }), DispatcherPriority.Loaded);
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
        freshAttachments.Clear();
        RefreshAttachmentUI();
    }

    private void PruneUnsupportedAttachments()
    {
        if (pendingAttachments.Count == 0) return;
        var availability = Multimodal.Availability(selectedModel, AccountCurrent);
        var removed = false;
        var before = CaptureAttachmentLayout();
        foreach (var attachment in pendingAttachments.ToList())
        {
            if ((attachment.Kind == MultimodalKind.Image && !availability.Images) ||
                (attachment.Kind == MultimodalKind.File && !availability.Files))
            {
                pendingAttachments.Remove(attachment);
                freshAttachments.Remove(attachment);
                DiscardRemoteAttachment(attachment);
                removed = true;
            }
        }
        if (removed) RefreshAttachmentUI(before);
    }

    private async Task<string[]?> UploadPendingAttachmentsAsync(CancellationToken ct)
    {
        if (pendingAttachments.Count == 0) return [];
        uploadingAttachments = true;
        RefreshAttachmentUI();
        RefreshInput();
        try
        {
            var gateway = Multimodal;
            foreach (var attachment in pendingAttachments.ToList())
            {
                if (attachment.RemoteId is { Length: > 0 }) continue;
                var info = await gateway.UploadAsync(service, attachment.Name, attachment.Data, attachment.Kind, ct);
                attachment.RemoteId = info.Id;
                RefreshAttachmentUI();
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
            RefreshAttachmentUI();
            RefreshInput();
        }
    }

    private void PromptChanged(object sender, TextChangedEventArgs e) => RefreshInput();

    private void RefreshWorkflow()
    {
        bool available = WorkflowAvailable;
        var entry = available && Selected is { } candidate && Owns(candidate) ? candidate : null;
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
        bool welcome = conversation && signedIn && !Following;
        var copy = ActionCopy();
        // Offline Q&A reuses CoachMode but keeps its external usage row.
        bool insideCoach = coach && !service.Offline;
        var usageHost = insideCoach ? ComposerContent : TaskArea;
        if (UsageBar.Parent != usageHost)
        {
            ((Grid)UsageBar.Parent).Children.Remove(UsageBar);
            usageHost.Children.Add(UsageBar);
        }
        Grid.SetRow(UsageBar, insideCoach ? 4 : conversation ? 7 : 3);
        UsageBar.Margin = new Thickness(0, 7, 0, conversation ? 0 : 9);
        TaskQuestion.Visibility = ClearButton.Visibility = TaskEmptyIcon.Visibility =
            conversation ? Visibility.Collapsed : Visibility.Visible;
        // The composer "+" (upload image/file, examples, clear, new chat) stays reachable in every
        // signed-in conversation, not only on the empty welcome screen.
        ChatActions.Visibility = conversation && signedIn ? Visibility.Visible : Visibility.Collapsed;
        ChatWelcome.Visibility = ChatExamples.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
        ChatExamples.Visibility = welcome && tutor ? Visibility.Visible : Visibility.Collapsed;
        CoachExamples.Visibility = welcome && coach ? Visibility.Visible : Visibility.Collapsed;
        ChatWelcomeTitle.Visibility = !coach || service.Offline ? Visibility.Visible : Visibility.Collapsed;
        CoachWelcomeTitle.Visibility = CoachWelcomeSub.Visibility =
            coach && !service.Offline ? Visibility.Visible : Visibility.Collapsed;
        ActionWelcomeSub.Visibility = !coach && !service.Offline && copy.Caption.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ActionWelcomeSub.Text = copy.Caption;
        // The archive lives in the local account directory: an offline student can still read it.
        StudyArchiveButton.Visibility = ActiveStudent && (coach || service.Offline) ? Visibility.Visible : Visibility.Collapsed;
        // 今日学习 needs the local coach endpoints, which offline sessions cannot call.
        CoachHomeButton.Visibility = ActiveStudent && coach && !service.Offline ? Visibility.Visible : Visibility.Collapsed;
        NotebookButton.Visibility = ActiveStudent && !service.Offline ? Visibility.Visible : Visibility.Collapsed;
        SyncModeSelectorLabel();
        if (!ActiveStudent && NotebookHost.Visibility == Visibility.Visible)
        {
            NotebookLeave();
            EnterPage(TaskArea);
        }
        ConversationExportRefresh();
        ChatWelcomeTitle.Text = service.Offline ? "本地问答 · 仅本次离线会话" : mode.ActionCode(activeAccount) switch
        {
            "design" => "今天想设计哪节课？",
            "exercise" => "想生成哪类练习？",
            "practice" => "今天想练什么？",
            "feedback" => "想点评哪份作业？",
            "review" => "哪道题想再弄懂？",
            _ => "今天想讨论哪节课？"
        };
        if (service.Offline)
        {
            ChatExamples.Visibility = CoachExamples.Visibility = Visibility.Collapsed;
            CoachWelcomeTitle.Visibility = CoachWelcomeSub.Visibility = Visibility.Collapsed;
            ActionWelcomeSub.Visibility = Visibility.Collapsed;
            ChatWelcomeTitle.Visibility = Visibility.Visible;
        }
        Prompt.IsEnabled = signedIn;
        Question.Text = Following ? "你想继续追问什么？" : LessonDiscussion ? "想讨论哪节课？" : mode.Question;
        if (ActiveStudent && mode.Code == "review")
            Question.Text = "贴入原题和作答 · 每 5 次成绩自动调用 AI 评价";
        Hint.Text = copy.Hint;
        Example.Visibility = Following || !signedIn ? Visibility.Collapsed : Visibility.Visible;
        if (service.Offline)
        {
            Example.Visibility = Visibility.Collapsed;
            Question.Text = Following ? "继续追问" : "本地问答";
            Hint.Text = "输入问题，内容仅在本机处理…";
        }
        Run.Style = (Style)FindResource(conversation ? "ChatSend" : "Primary");
        var target = SelectedFollowTarget;
        Run.Content = conversation ? (Following ? target != null ? "发送追问" : "发送消息" : "发送") : "提交任务   ↗";
        Run.ToolTip = conversation
            ? target != null ? $"以「{CurrentActionLabel}」发送定向追问 (Ctrl + Enter)" : $"以「{CurrentActionLabel}」发送 (Ctrl + Enter)"
            : null;
        AutomationProperties.SetName(Run, conversation
            ? target != null ? $"以{CurrentActionLabel}发送定向追问" : $"以{CurrentActionLabel}发送消息"
            : "提交任务");
        Copy.Style = (Style)FindResource(conversation ? "ChatAction" : typeof(Button));
        ApplyHomeChrome(welcome, tutor, coach, conversation, signedIn);
    }

    private void RefreshInput()
    {
        if (pendingSend != null && !MatchesSend(pendingSend))
        {
            pendingSend = null;
            RenderPermission();
        }
        UpdateSuggestionView(immediate: Prompt.Text.Length > 0);
        UpdateReferenceUi();
        UpdatePrefillUi();
        LengthLabel.Text = Conversational
            ? $"{Prompt.Text.Length} / 8000     Ctrl + Enter 发送"
            : $"{Prompt.Text.Length} / 8000        按下 Ctrl + Enter 进行提交";
        Run.IsEnabled = AccountCurrent && pendingSend == null && CanShow(mode) &&
            (service.Offline ? selectedModel?.Id == "local-gguf" : status?.Usable == true) && selectedModel != null &&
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

    private void Submit(object sender, RoutedEventArgs e)
    {
        // During the send→stop handoff the arrow is fading out and must not start a second task;
        // the shared gate keeps Ctrl+Enter on the existing Run.IsEnabled path.
        if (!chatAction.SendActive) return;
        StartSubmission();
    }

    private async void StartSubmission(SendRequest? consent = null)
    {
        if (!AccountCurrent || !Run.IsEnabled || selectedModel is not { } model) return;
        if (service.Offline ? model.Id != "local-gguf" : status?.Usable != true) return;
        var current = Selected;
        if (current is { } open && !Owns(open)) return;
        if (Selected is { IsConversation: true, Active: true }) return;
        // Freeze this click's action and reply target. The Entry is only the conversation
        // identity; switching the action later must never rewrite what this turn sends.
        var turnMode = mode;
        var turnActionCode = CurrentActionCode;
        var turnActionLabel = CurrentActionLabel;
        var effort = selectedEffort;
        var promptText = Prompt.Text.Trim();
        var followUp = Selected is { IsConversation: true, Active: false };
        var target = followUp ? SelectedFollowTarget : null;
        var replyToTurnId = target?.TurnId ?? "";
        var replyToActionLabel = target?.ActionLabel ?? "";
        var followMark = target == null ? "" : "定向追问";
        if (entries.Count(x => x.Active && x.Owner == activeAccount) >= MaxActiveTasks) { MessageBox.Show(this, "队列已满，请稍后再提交。"); return; }

        var quoteSnapshot = pendingQuote;
        var quoteText = quoteSnapshot?.Text ?? "";
        if (quoteText.Length > 0 &&
            (current is not { IsConversation: true } || quoteSnapshot!.Snapshot.SourceConversationId != current.ConversationId))
        {
            ClearPendingQuote();
            quoteSnapshot = null;
            quoteText = "";
            RefreshInput();
        }
        if (quoteText.Length > QuoteMaxLength)
        {
            ShowQuoteNotice($"引用文本 {quoteText.Length} 字，超过单条引用上限 {QuoteMaxLength} 字，未发送。请缩短选区后重试。");
            return;
        }
        // 3A/3B: a manual selection always wins; otherwise the single resolved source reference is
        // frozen into this turn's quote channel at send time, so later edits never change the request.
        if (quoteText.Length == 0)
        {
            var sentReference = ResolveReferenceForSend(promptText);
            if (sentReference != null)
            {
                if (sentReference.Text.Length > QuoteMaxLength)
                {
                    ShowQuoteNotice($"引用内容 {sentReference.Text.Length} 字，超过单条引用上限 {QuoteMaxLength} 字，未发送。请移除或切换引用后重试。");
                    return;
                }
                quoteText = sentReference.Text;
                quoteSnapshot = null;
            }
        }

        bool workflow = WorkflowAvailable && ModelSelector.Delegating;
        var routeStudio = !service.Offline && !workflow;
        // Studio enforces its own server-side context policy. Only the original non-Studio API
        // keeps its legacy history window; the client never bypasses either API's limits.
        ChatTurn[] history = followUp && !routeStudio ? BuildHistory(Selected!) : [];
        bool coach = !service.Offline && turnMode.Code == "coach";
        if (coach)
        {
            if (!ActiveStudent) return;
            if (consent == null && !Access.HasFlag(CoachAccess.Send))
            {
            pendingSend = new(activeAccount, Selected, Prompt.Text, model, effort, workflow, history.Length, EffectiveQuoteText);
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
        var sentAttachments = new List<StudioAttachmentRef>();
        if (pendingAttachments.Count > 0)
        {
            if (workflow)
            {
                MessageBox.Show(this, "使用附件时暂不支持子代理委派，请关闭子代理。", "多模态附件",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            sentAttachments = pendingAttachments.Select(x => new StudioAttachmentRef
            {
                Name = x.Name, Kind = x.Kind == MultimodalKind.Image ? "image" : "file", Size = x.Size
            }).ToList();
            var uploaded = await UploadPendingAttachmentsAsync(ct);
            if (uploaded == null || ct.IsCancellationRequested || !AccountCurrent) return;
            if (selectedModel?.Id != model.Id || Prompt.Text.Trim() != promptText) return;
            if (mode != turnMode || SelectedFollowTarget != target || Selected != (followUp ? current : null)) return;
            if (CurrentQuoteText != quoteText) return;
            attachmentIds = uploaded;
            var sent = pendingAttachments.Where(x => x.RemoteId is { Length: > 0 }).ToList();
            attachmentSummary = sent.Count == 0 ? "" : $"已上传 {sent.Count} 个附件\n" + string.Join("\n", sent.Select(x => x.Summary));
        }
        else attachmentIds = [];
        Entry entry;
        ChatMessage? turnUser = null;
        ChatMessage? turnAnswer = null;
        ChatTurnRoute? turnRoute = null;
        var accepted = false;
        if (followUp)
        {
            entry = Selected!;
            entry.AutoDelegate = workflow;
        }
        else
        {
            var access = Access;
            entry = new Entry(ConversationAnchor(activeAccount), promptText, activeAccount, turnActionCode, turnActionLabel)
            {
                Local = service.Offline, AutoDelegate = workflow, Access = access
            };
            var historyBefore = CaptureHistoryRows();
            entries.Insert(0, entry);
            if (entries.Count(x => x.Owner == activeAccount) > MaxEntries)
                TaskSidebarMoveOverflowToPending(entry);
            // The new entry already carries this turn's actual action; don't replay a mode
            // selection as if the user clicked another action while submitting.
            chatKeepCurrentActionOnSelect = true;
            try { TaskSidebarSelectEntry(entry, clearFiltersIfHidden: true); }
            finally { chatKeepCurrentActionOnSelect = false; }
            History.ScrollIntoView(entry);
            QueueHistoryMotion(historyBefore, added: entry);
        }

        if (entry.IsConversation)
        {
            entry.AutoWriteThisTurn = coach && entry.Access.HasFlag(CoachAccess.Write);
            if (followUp) entry.BeginTurn();
            UpdateSuggestionView(animate: false, immediate: true);
            var freshUser = followUp || entry.Messages.Count == 0;
            var turnId = Guid.NewGuid().ToString("N");
            var userMessage = freshUser
                ? new ChatMessage("user", promptText, attachments: attachmentSummary)
                {
                    Fresh = true, TurnId = turnId, ActionCode = turnActionCode, ActionLabel = turnActionLabel,
                    FollowMark = followMark, ReplyToTurnId = replyToTurnId, ReplyToActionLabel = replyToActionLabel,
                    SourcePrompt = promptText, Quote = quoteText
                }
                : entry.Messages[0];
            if (!entry.Messages.Contains(userMessage)) entry.Messages.Add(userMessage);
            var pending = new ChatMessage("assistant", "正在思考…", "pending")
            {
                Fresh = true, TurnId = turnId, ActionCode = turnActionCode, ActionLabel = turnActionLabel,
                FollowMark = followMark, ReplyToTurnId = replyToTurnId, ReplyToActionLabel = replyToActionLabel,
                SourcePrompt = promptText
            };
            entry.Messages.Add(pending);
            entry.Pending = pending;
            entry.PendingUser = userMessage;
            turnUser = userMessage;
            turnAnswer = pending;
            turnRoute = ChatTurnStarted(entry, userMessage, pending, target, sentAttachments, attachmentIds,
                model.Id, effort);
            // The target belongs to this turn now; clear only the composer selection.
            if (target != null) ClearChatFollowTarget(cancelPending: false);
            ClearPendingQuote();
            ClearReferenceSelection(clearPrefill: true);
            DismissSelection();
            Prompt.Clear();
            Prompt.Focus();
            RefreshInput();
            followConversation = true;
            Render();
            ScrollConversationToEnd();
        }

        try
        {
            JobInfo submitted;
            if (turnRoute is { UsesStudioJob: true })
            {
                var studioTurn = await ChatBeginStudioTurnAsync(turnRoute, ct);
                submitted = await ChatSubmitStudioJobAsync(turnRoute, studioTurn, ct);
            }
            else
            {
                // Offline and delegated turns deliberately keep the original local/sub-agent path.
                // 6B: the same frozen source reference goes into the model request on this path too;
                // the user's visible bubble keeps only the question.
                var modelPrompt = quoteText.Length > 0 ? quoteText + "\n\n" + promptText : promptText;
                submitted = await service.Submit(turnMode.Code, modelPrompt, model.Id, effort, ct, history, workflow,
                    coach, attachmentIds);
            }
            if (attachmentIds.Length > 0)
            {
                pendingAttachments.Clear();
                RefreshAttachmentUI();
            }
            if (!entry.Active) return;
            if (turnRoute is { UsesStudioJob: true } && ChatJobTerminal(submitted.State))
                submitted = await ChatReconcileStudioTerminalAsync(turnRoute, submitted, ct);
            if (!entry.Active) return;
            if (turnUser != null) turnUser.JobId = submitted.Id;
            if (turnAnswer != null) turnAnswer.JobId = submitted.Id;
            if (turnAnswer != null) ChatTurnAccepted(entry, turnAnswer, submitted);
            ApplyUpdate(entry, submitted);
            accepted = true;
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
                    JobInfo snapshot = turnRoute is { UsesStudioJob: true }
                        ? await ChatPollStudioJobAsync(turnRoute, submitted.Id, ct)
                        : await service.Poll(submitted.Id, ct);
                    if (!entry.Active || entry.Dropped || entry.Info.Id != submitted.Id) break;
                    if (!Owns(entry)) continue;
                    if (turnRoute is { UsesStudioJob: true } && ChatJobTerminal(snapshot.State))
                        snapshot = await ChatReconcileStudioTerminalAsync(turnRoute, snapshot, ct);
                    if (!entry.Active || entry.Dropped || entry.Info.Id != submitted.Id) break;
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
                    JobInfo? cancelled = null;
                    try { cancelled = await ChatCancelJobAsync(entry, submitted.Id, ct); } catch { }
                    if (entry.Info.Id != submitted.Id) break;
                    var failure = ex is ServiceError ? ex.Message : "无法获取本地任务状态，请检查服务。";
                    if (turnRoute is { UsesStudioJob: true } && cancelled is { } ended && ChatJobTerminal(ended.State))
                    {
                        if (!entry.Dropped && Owns(entry)) ApplyUpdate(entry, ended);
                    }
                    else
                    {
                        await ChatAbortStudioTurnAsync(turnRoute, "failed", failure);
                        if (!ct.IsCancellationRequested && entry.Active && Owns(entry))
                            ApplyUpdate(entry, new("", "failed", "", failure));
                    }
                    break;
                }
            }
            var alreadyDeleted = turnRoute is { UsesStudioJob: true } &&
                chatEntryLinks.TryGetValue(entry, out var deletedLink) && deletedLink.Deleted;
            if (entry.Dropped && entry.Active && entry.Info.Id == submitted.Id && Owns(entry) && !alreadyDeleted)
            {
                try { await ChatCancelJobAsync(entry, entry.Info.Id, ct); } catch { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ChatAbortStudioTurnAsync(turnRoute, "cancelled", "");
        }
        catch (Exception ex)
        {
            if (ex is ServiceError error && error.Message.Contains("失效"))
                foreach (var attachment in pendingAttachments) attachment.RemoteId = null;
            if (!accepted) RestorePendingQuoteAfterFailure(quoteSnapshot, entry);
            RefreshInput();
            var failure = ex is ServiceError ? ex.Message : "无法提交任务，请检查本地服务。";
            if (!ct.IsCancellationRequested)
                await ChatAbortStudioTurnAsync(turnRoute, "failed", failure);
            if (!ct.IsCancellationRequested && entry.Active)
                ApplyUpdate(entry, new("", "failed", "", failure));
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
        // A poll may return exactly the same text. Follow actual size changes in
        // ConversationScrolled instead of submitting another end-scroll on every poll.
        entry.Update(info);
        var pendingAction = entry.Pending?.ActionCode ?? "";
        if (entry.Pending is { } trackingPending && trackingPending.JobId.Length == 0 && entry.Info.Id.Length > 0)
            trackingPending.JobId = entry.Info.Id;
        if (entry.PendingUser is { } trackingUser && trackingUser.JobId.Length == 0 && entry.Info.Id.Length > 0)
            trackingUser.JobId = entry.Info.Id;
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
        if (wasActive && ActiveStudent && Owns(entry) && pendingAction == "review" && entry.Info.State == "completed")
            Study.Refresh(reloadMemories: true);
        if (entry.Dropped) return;
        var finishedUser = entry.PendingUser;
        if (entry.IsConversation && entry.Pending is { } pending && !entry.Active)
        {
            // Final markdown and the action row may change the height after Active clears.
            if (ReferenceEquals(Selected, entry) && followConversation) ScrollConversationToEnd();
            var state = entry.Info.State;
            if (state == "completed")
            {
                pending.Text = entry.Info.Answer;
                pending.Reasoning = entry.Info.Reasoning ?? "";
                pending.MarkAnswered();
                pending.State = "normal";
                if (entry.Owner == "teacher" && pendingAction == "discussion" &&
                    entry.Info.Subagent is { } routedSubagent && !string.IsNullOrWhiteSpace(routedSubagent.Kind))
                    AttachSubagentRoute(entry, pending, routedSubagent, entry.Info.Studio?.SessionId ?? "");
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
            if (state == "completed") EnsureChatDelivery(entry, pending);
            ChatTurnFinished(entry, finishedUser ?? pending, pending);
            entry.RefreshSidebarActions();
            if (ReferenceEquals(Selected, entry))
            {
                RefreshInput();
            }
        }
        // A late submit/cancel can finish an old conversation, but must never act on the new account.
        if (!Owns(entry)) return;
        // Single-task modes (lesson/quiz/review) get a standalone suggestion too; it only shows
        // once the composer is empty, so an in-progress draft is never overwritten.
        if (wasActive && entry.Info is { State: "completed" } completed)
        {
            ApplyJobSuggestion(entry, completed);
            MaybeSaveHomeWorkspaceResult(entry, completed.Answer);
        }
        if (wasActive && entry.Info is { State: "completed", Drafts.Length: > 0 } && entry.AutoWriteThisTurn &&
            ActiveStudent && pendingAction == "coach")
            SaveDecision(entry, true, automatic: true);
        Render();
    }

    private void SelectJob(object sender, SelectionChangedEventArgs e)
    {
        if (taskSidebarRebindingHistory) return;
        taskSidebarSelectedEntry = History.SelectedItem as Entry;
        TaskSidebarClearLocated();
        ClosePermissions();
        DismissSelection();
        ClearPendingQuote();
        ClearReferenceSelection(clearPrefill: true);
        newChatAccess = CoachAccess.Ask;
        CancelSend();
        ModelSelector.SetDelegation(Selected?.AutoDelegate == true);
        Workflow.Visibility = Visibility.Collapsed;
        var item = Selected;
        if (item is { } selectedEntry)
        {
            ShowTasks();
            if (!chatKeepCurrentActionOnSelect)
            {
                var selectedMode = teacher ? ConversationAnchor(selectedEntry.Owner) : ChatActionFor(selectedEntry);
                var radio = (RadioButton)Modes.Children[Array.IndexOf(Options, selectedMode)];
                if (radio.IsChecked != true)
                {
                    syncingHistoryAction = true;
                    try { radio.IsChecked = true; }
                    finally { syncingHistoryAction = false; }
                }
            }
            if (selectedEntry.LastWorkflow != null && WorkflowAvailable) Workflow.Open();
            // The composer in a conversation is always a fresh turn; clear any stale draft
            // carried over when switching to a different entry (new entries clear after capture).
            if (Prompt.Text.Length > 0) Prompt.Clear();
        }
        EnsureChatTargetBelongsTo(item);
        if (item is not null)
            ScrollConversationToEnd();
        else
            Answer.ScrollToHome();
        UpdateComposer();
        Render();
        RefreshInput();
        QueueHistoryGlow(Selected != null);
    }

    private void ScrollConversationToEnd()
    {
        followConversation = true;
        JumpToLatest.Visibility = Visibility.Collapsed;
        var request = ++scrollRequest;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (request == scrollRequest && ConversationScroll.IsVisible) ConversationScroll.ScrollToEnd();
        }), DispatcherPriority.Loaded);
    }

    private bool AtConversationEnd => ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset < 32;

    // Flow: only the reader scrolling away from the tail (with follow cancelled) should surface the
    // jump pill. While a queued tail scroll is still pending, followConversation stays true and the
    // pill must not flash; reaching the end or jumping back hides it.
    private static bool ShouldOfferJumpToLatest(bool following, bool followConversation, bool atConversationEnd) =>
        following && !followConversation && !atConversationEnd;

    // Used by Render as well: switching conversations pins follow=true and must hide an old pill
    // synchronously, without waiting for a ScrollChanged that may never come on a short transcript.
    internal static Visibility JumpPillVisibility(bool conversation, bool following, bool followConversation, bool atConversationEnd) =>
        conversation && ShouldOfferJumpToLatest(following, followConversation, atConversationEnd)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void ConversationScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != ConversationScroll) return;
        if (IsSelectionToolbarVisible && Environment.TickCount64 >= quoteIgnoreScrollUntil &&
            (Math.Abs(e.VerticalChange) > 0.01 || Math.Abs(e.HorizontalChange) > 0.01))
            DismissSelection();
        if (e.VerticalChange < -0.5 && e.ExtentHeightChange >= -0.01)
        {
            // The reader moved up on their own: cancel a queued tail scroll and stop chasing the stream.
            followConversation = false;
            scrollRequest++;
        }
        else if (e.VerticalChange > 0 && AtConversationEnd)
        {
            followConversation = true;
        }
        if (Following && followConversation && e.ExtentHeightChange > 0 &&
            ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset > 0.5)
            ScrollConversationToEnd();
        // Extent growth fires ScrollChanged before the queued tail scroll runs; only offer the
        // jump pill once the reader has actually left the tail and follow was cancelled.
        JumpToLatest.Visibility = JumpPillVisibility(Following, Following, followConversation, AtConversationEnd);
    }

    private void ConversationWheel(object? sender, EventArgs e)
    {
        followConversation = false;
        scrollRequest++;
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
        var conversationIdle = item == null;
        ResultHeader.Visibility = conversationIdle ? Visibility.Collapsed : Visibility.Visible;
        ResultTitle.Text = conversation ? item!.Title : "生成结果";
        ResultStatus.Text = item?.Label ?? "";
        RenderUsage(item);
        bool canStop = item?.Info.State is "queued" or "running";
        Stop.Visibility = !conversation && canStop ? Visibility.Visible : Visibility.Collapsed;
        chatAction.Sync(conversation, canStop);
        JumpToLatest.Visibility = JumpPillVisibility(conversation, Following, followConversation, AtConversationEnd);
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
            AnswerLabel.Visibility = Visibility.Collapsed;
            // A quiz answer owns its own delivery. Later turns in another action do not hide it.
            var chatDeliveryMessage = ChatDeliveryMessage(item);
            var chatDelivery = chatDeliveryMessage?.Delivery;
            var chatExporting = chatDeliveryMessage?.Exporting == true;
            DeliveryHint.Text = chatExporting
                ? "正在后台生成文档和图片…"
                : "Markdown 自动在右侧预览打开 · Word / 图片用系统默认程序打开";
            var chatDeliveryVisible = chatExporting ||
                (chatDelivery != null && (chatDelivery.Files.Count > 0 || !string.IsNullOrEmpty(chatDelivery.Error)));
            DeliveryPanel.Visibility = chatDeliveryVisible ? Visibility.Visible : Visibility.Collapsed;
            if (!ReferenceEquals(DeliveryList.ItemsSource, chatDelivery?.Files)) DeliveryList.ItemsSource = chatDelivery?.Files;
            DeliveryError.Text = chatDelivery?.Error ?? "";
            DeliveryError.Visibility = string.IsNullOrEmpty(chatDelivery?.Error) ? Visibility.Collapsed : Visibility.Visible;
            DeliveryFolder.IsEnabled = chatDelivery?.Folder is { Length: > 0 } chatFolder && Directory.Exists(chatFolder);
            return;
        }
        var isQuiz = item?.Mode.Code == "quiz";
        AnswerLabel.Visibility = isQuiz && item?.Info.State == "completed" && !string.IsNullOrEmpty(item.Info.Answer)
            ? Visibility.Visible
            : Visibility.Collapsed;
        var delivery = isQuiz ? item?.Delivery : null;
        var exporting = isQuiz && item?.Exporting == true;
        DeliveryHint.Text = exporting ? "正在后台生成文档和图片…" : "Markdown 自动在右侧预览打开 · Word / 图片用系统默认程序打开";
        var deliveryVisible = exporting || (delivery != null && (delivery.Files.Count > 0 || !string.IsNullOrEmpty(delivery.Error)));
        DeliveryPanel.Visibility = deliveryVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(DeliveryList.ItemsSource, delivery?.Files)) DeliveryList.ItemsSource = delivery?.Files;
        DeliveryError.Text = delivery?.Error ?? "";
        DeliveryError.Visibility = string.IsNullOrEmpty(delivery?.Error) ? Visibility.Collapsed : Visibility.Visible;
        DeliveryFolder.IsEnabled = delivery?.Folder is { Length: > 0 } folder && Directory.Exists(folder);
        Copy.IsEnabled = item?.Info.State == "completed";
        var isFailed = item?.Info.State == "failed";
        var text = item == null ? "" : isFailed ? item.Info.Error : item.Info.Answer;
        Answer.IsError = isFailed;
        // Streaming task snapshots are incomplete Markdown; format only the final answer.
        Answer.PlainMode = isFailed || item is { Active: true };
        if (Answer.Text != text) Answer.Text = text;
        Empty.Visibility = text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = activeAccount == null
            ? "尚未登录，请点击左下角账户重新登录。"
            : item == null
                ? (mode.Code == "coach" ? "可以直接提问，也可以从下面的示例开始"
                    : mode.Code == "tutor" ? LessonDiscussion ? "聊聊教学目标、课堂活动，或学生可能遇到的难点"
                        : "直接提问，或从下面的例子开始"
                    : ActionCopy().Welcome)
                : item.Active ? $"{item.Label}，可以继续新建任务" : "已取消，可编辑后重新提交";
    }

    private static string FormatTokens(long value) => value switch
    {
        < 1_000 => value.ToString("N0", CultureInfo.InvariantCulture),
        < 1_000_000 => (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K",
        _ => (value / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M"
    };
    private static string FormatPercent(double ratio) =>
        (ratio * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private void RenderUsage(Entry? item)
    {
        // The row always stays visible so the AI notice keeps its place at the right of the status;
        // only the metrics and the context ring beside the model pill need an entry.
        UsageActivityPanel.Visibility = UsageVolumePanel.Visibility =
            UsageSlot.Visibility = item != null ? Visibility.Visible : Visibility.Collapsed;
        if (item == null)
        {
            CloseUsagePopup();
            return;
        }

        var usage = item.Usage;
        var total = usage.TotalTokens;
        var rate = usage.CacheHitRate;
        var context = usage.LastPromptTokens;
        var window = usage.ContextWindow is > 0 ? usage.ContextWindow : null;
        double? occupancy = context > 0 && window is { } limit ? (double)context / limit : null;

        UsageActivity.Text = $"{item.Rounds} 轮 · {usage.Steps} 步";
        UsageActivity.ToolTip = item.IsConversation
            ? "当前会话的对话轮次和模型调用次数（包含子代理及汇总调用）"
            : "本次任务的轮次和模型调用次数（包含子代理及汇总调用）";

        var tokens = total > 0 ? $"{FormatTokens(total)} tok" : "Token —";
        var cache = rate is { } hit ? FormatPercent(hit) : "—";
        UsageVolume.Text = $"{tokens} · 缓存命中 {cache}";
        var tokenDetail = total > 0
            ? $"输入 {FormatTokens(usage.PromptTokens)} · 输出 {FormatTokens(usage.CompletionTokens)}"
            : item.Local ? "本地推理未提供 Token 用量" : "模型未提供 Token 用量";
        if (usage.ReasoningTokens > 0) tokenDetail += $" · 推理 {FormatTokens(usage.ReasoningTokens)}";
        var cacheDetail = rate != null
            ? $"缓存命中 {FormatTokens(usage.CacheHitTokens)} / {FormatTokens(usage.CacheInputTokens)}（按已报告的缓存输入计算）"
            : "未提供缓存数据";
        UsageVolume.ToolTip = $"{tokenDetail}\n{cacheDetail}";

        var contextText = occupancy is { } ratio ? FormatPercent(ratio)
            : context > 0 ? $"{FormatTokens(context)} tok" : "—";
        var contextDetail = window is { } known
            ? context > 0 ? $"最近一次输入 {FormatTokens(context)} / 窗口 {FormatTokens(known)} tok"
                : $"上下文窗口 {FormatTokens(known)} tok，当前占用未知"
            : context > 0 ? "仅显示最近一次输入，模型未提供上下文窗口"
            : "未提供上下文用量";
        UsageContextArc.Data = ContextRing(occupancy);
        UsageContextValue.Text = contextText;
        UsageCacheValue.Text = cache;
        // The popup keeps two rows only, so the breakdown stays with assistive tech instead of a tooltip.
        UsageTrigger.SetValue(AutomationProperties.NameProperty, $"上下文窗口 {contextText}，缓存命中率 {cache}（{contextDetail}）");
    }

    private static Geometry? ContextRing(double? occupancy)
    {
        if (occupancy is not > 0) return null;
        const double center = 6.5, radius = 4.8;
        if (occupancy >= 1) return new EllipseGeometry(new Point(center, center), radius, radius);
        var sweep = occupancy.Value * 2 * Math.PI;
        var end = new Point(center + radius * Math.Sin(sweep), center - radius * Math.Cos(sweep));
        var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
        figure.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, occupancy > .5,
            SweepDirection.Clockwise, true));
        return new PathGeometry([figure]);
    }

    private async void StopJob(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Active: true } item || !Owns(item) || !chatAction.TryBeginStop(item)) return;
        var id = item.Info.Id;
        try
        {
            var result = await ChatCancelJobAsync(item, id, lifetime.Token);
            if (item.Info.Id == id) ApplyUpdate(item, result);
        }
        catch (Exception) { if (!lifetime.IsCancellationRequested && Owns(item)) MessageBox.Show(this, "未能确认取消，请重试。"); }
        finally { chatAction.EndStop(item); }
    }

    private void AnimateWaiting(StackPanel panel)
    {
        // Dots breathe only while this bubble is really waiting and the window can be seen.
        var active = panel.IsVisible && panel.IsLoaded && Motion.Enabled && IsActive &&
                     WindowState != WindowState.Minimized;
        for (int i = 1; i < panel.Children.Count; i++)
        {
            var dot = panel.Children[i];
            if (!active)
            {
                dot.BeginAnimation(OpacityProperty, null);
                continue;
            }
            var pulse = Motion.Tween(.3, 1, 450, (i - 1) * 130);
            pulse.AutoReverse = true;
            pulse.RepeatBehavior = RepeatBehavior.Forever;
            dot.BeginAnimation(OpacityProperty, pulse);
        }
    }

    /// <summary>
    /// Gently bob the welcome book only while it is on screen and Windows animations are on.
    /// It is decoration, so hiding the empty state or turning motion off settles it at rest.
    /// </summary>
    private void SyncWelcomeBookFloat()
    {
        if (WelcomeBook.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
        var running = Motion.Enabled && WelcomeBook.IsLoaded && WelcomeBook.IsVisible &&
            Window.GetWindow(this) is not { WindowState: WindowState.Minimized };
        if (running == welcomeBookFloating) return;
        welcomeBookFloating = running;
        if (!running)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
            return;
        }
        var floatAnimation = new DoubleAnimation
        {
            From = 0,
            To = -WelcomeBookFloatAmplitude,
            Duration = TimeSpan.FromMilliseconds(WelcomeBookFloatHalfMs),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(floatAnimation, WelcomeBookFloatFps);
        offset.BeginAnimation(TranslateTransform.YProperty, floatAnimation);
    }

    private void RefreshWaitingAnimations()
    {
        foreach (var panel in waitingAnimations.ToList())
        {
            if (!panel.IsLoaded)
            {
                waitingAnimations.Remove(panel);
                continue;
            }
            AnimateWaiting(panel);
        }
    }

    private void OnMotionSettingChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        SyncWelcomeBookFloat();
        RefreshWaitingAnimations();
        composerFrame.Snap();
        chatAction.Settle();
        AnimateComposerBorder(Composer.IsKeyboardFocusWithin, animate: false);
    }

    private void WaitingLoaded(object sender, RoutedEventArgs e)
    {
        var panel = (StackPanel)sender;
        waitingAnimations.Add(panel);
        panel.IsVisibleChanged -= WaitingVisibilityChanged;
        panel.IsVisibleChanged += WaitingVisibilityChanged;
        panel.Unloaded -= WaitingUnloaded;
        panel.Unloaded += WaitingUnloaded;
        AnimateWaiting(panel);
    }

    private void WaitingUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel panel) return;
        waitingAnimations.Remove(panel);
        panel.IsVisibleChanged -= WaitingVisibilityChanged;
        panel.Unloaded -= WaitingUnloaded;
        for (int i = 1; i < panel.Children.Count; i++) panel.Children[i].BeginAnimation(OpacityProperty, null);
    }

    private void WaitingVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        AnimateWaiting((StackPanel)sender);

    private void BubbleLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border { DataContext: ChatMessage { Fresh: true } message } bubble) return;
        message.Fresh = false;
        Motion.Enter(bubble, message.Role == "user" ? 9 : 4);
    }

    private void ActionsLoaded(object sender, RoutedEventArgs e)
    {
        var actions = (StackPanel)sender;
        actions.IsVisibleChanged -= ActionsVisible;
        if (!actions.IsVisible) actions.IsVisibleChanged += ActionsVisible;
    }

    private static void ActionsVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue) return;
        var actions = (StackPanel)sender;
        actions.IsVisibleChanged -= ActionsVisible;
        Motion.Enter(actions, 4);
    }

    private void AttachmentLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border { DataContext: PendingAttachment attachment } border && freshAttachments.Remove(attachment))
            Motion.Enter(border, 5);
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
        try { Clipboard.SetText(text); ResultStatus.Text = "✓ 已复制"; Motion.Enter(ResultStatus, 3); }
        catch (COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    // =====================================================================
    // File delivery for quiz (练习生成): local Markdown / DOCX / PNG files.
    // =====================================================================

    /// <summary>After a delivery package is written, show its primary document in the right drawer preview.</summary>
    private void OpenDeliveryPreview(DeliveryPackage? delivery)
    {
        if (delivery == null || delivery.Files.Count == 0) return;
        var file = delivery.Files.FirstOrDefault(f => f.InApp && File.Exists(f.Path)) ??
                   delivery.Files.FirstOrDefault(f => File.Exists(f.Path));
        if (file == null) return;
        OpenFileDrawerPreview(file.Path, "交付预览");
    }

    private void OpenDeliveryFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DeliveryFile file } ||
            ChatDeliveryMessage(Selected)?.Delivery?.Files.Contains(file) != true) return;
        try
        {
            if (file.InApp && OpenFileDrawerPreview(file.Path, "交付预览")) return;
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
        if (ChatDeliveryMessage(Selected)?.Delivery?.Folder is not { Length: > 0 } folder) return;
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

    private async void MenuRename(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry || !Owns(entry)) return;
        menuEntry = null;
        var dialog = new RenameWindow(Shorten(entry.Title, 80)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (!await ChatRenameRemoteAsync(entry, dialog.NewTitle) || !Owns(entry)) return;
        entry.Rename(dialog.NewTitle);
        Render();
        QueueHistoryMotion(renamed: entry);
    }

    private void MenuCopy(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry || !Owns(entry)) return;
        menuEntry = null;
        var text = entry.IsConversation ? BuildTranscript(entry) : BuildSingleTranscript(entry);
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); ResultStatus.Text = "✓ 已复制"; Motion.Enter(ResultStatus, 3); }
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
        if (clearingHistory || !AccountCurrent || activeAccount is not ("student" or "teacher")) return;
        var key = activeAccount;
        var epoch = chatHistoryEpoch;
        var ct = lifetime.Token;
        var server = new List<StudioSessionSummary>();
        if (!service.Offline)
        {
            try
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 1; page <= ChatMaxPages; page++)
                {
                    var result = await ChatStudio.ListSessionsAsync(page, 50, null, ct);
                    if (!AccountCurrent || key != activeAccount || epoch != chatHistoryEpoch) return;
                    if (result?.Items is { Count: > 0 })
                        foreach (var session in result.Items)
                            if (session != null && !string.IsNullOrWhiteSpace(session.Id) && session.TurnCount > 0 && seen.Add(session.Id))
                                server.Add(session);
                    if (result == null || !result.HasMore) break;
                }
            }
            catch (Exception ex) when (ex is ServiceError or AuthRequired or System.Net.Http.HttpRequestException or TaskCanceledException)
            {
                if (AccountCurrent && key == activeAccount)
                    ShowClearAllPrompt("无法读取当前账号的完整历史，未删除任何内容：" + UiFailureText(ex) + "\n请稍后重试。", "清空全部历史", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        var loaded = entries.Where(x => x.Owner == key && !x.Dropped).ToList();
        // Only server-confirmed, already-persisted sessions are in scope. Unsaved/local-only rows,
        // offline views and a conversation whose first turn is still being saved stay untouched.
        var protectedIds = new HashSet<string>(StringComparer.Ordinal);
        var skippedCount = 0;
        var confirmedLoaded = new List<Entry>();
        foreach (var entry in loaded)
        {
            ChatEntryLink? link = null;
            if (chatEntryLinks.TryGetValue(entry, out var foundLink)) link = foundLink;
            if (service.Offline || link == null || !link.StudioBacked ||
                string.IsNullOrWhiteSpace(link.SessionId) || TaskSidebarFirstSaveInFlight(entry))
            {
                skippedCount++;
                if (link != null && !string.IsNullOrWhiteSpace(link.SessionId)) protectedIds.Add(link.SessionId);
            }
            else confirmedLoaded.Add(entry);
        }
        var targetIds = server.Select(x => x.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id) && !protectedIds.Contains(id))
            .Distinct(StringComparer.Ordinal).ToList();
        var targetSet = new HashSet<string>(targetIds, StringComparer.Ordinal);
        // A bound row absent from the confirmed server snapshot (for example a pending first
        // save) is preserved and reported as skipped, never deleted based on a mutable local link.
        foreach (var entry in confirmedLoaded.ToList())
        {
            if (chatEntryLinks.TryGetValue(entry, out var confirmed) && targetSet.Contains(confirmed.SessionId)) continue;
            confirmedLoaded.Remove(entry);
            skippedCount++;
            if (confirmed != null && !string.IsNullOrWhiteSpace(confirmed.SessionId)) targetSet.Remove(confirmed.SessionId);
        }
        // targetSet is authoritative after the snapshot-vs-loaded reconciliation above.
        targetIds = targetIds.Where(targetSet.Contains).ToList();
        var totalTargets = targetSet.Count;
        if (totalTargets == 0)
        {
            ShowClearAllPrompt(skippedCount > 0
                ? $"当前没有可移入回收站的已入库会话。另有 {skippedCount} 条尚未入库、离线或正在首次保存的会话已原样保留，不会删除。"
                : "当前账号没有可清空的会话。", "清空全部历史", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var visibleTargets = confirmedLoaded.Where(History.Items.Contains).Count();
        var hiddenCount = Math.Max(0, totalTargets - visibleTargets);
        var activeCount = confirmedLoaded.Count(x => x.Active);
        var question = $"将把当前账号已确认入库的 {totalTargets} 条会话移入回收站（可在回收站恢复，不会删除回收站、整理本或其他账号内容）。\n";
        if (hiddenCount > 0) question += $"其中 {hiddenCount} 条在当前筛选之外或尚未加载，也属于本次清空范围。\n";
        if (activeCount > 0) question += $"其中 {activeCount} 条任务正在进行，将先取消。\n";
        if (skippedCount > 0) question += $"另有 {skippedCount} 条尚未入库、离线或正在首次保存的会话已跳过并原样保留，不会删除或计入回收站。\n";
        question += "\n确定继续吗？";
        if (ShowClearAllPrompt(question, "确认清空全部历史", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        clearingHistory = true;
        var processed = 0;
        var failedMessage = "";
        try
        {
            foreach (var id in targetIds)
            {
                if (!AccountCurrent || key != activeAccount) { failedMessage = "账号已变化，已中止，未处理新账号的数据。"; break; }
                if (epoch != chatHistoryEpoch) { failedMessage = "会话视图已重置，已中止，请重新确认剩余历史。"; break; }
                // Snapshot mapping: never pick up a local row that finished its first save after confirmation.
                var loadedMatches = confirmedLoaded.Where(x => !x.Dropped &&
                    chatEntryLinks.TryGetValue(x, out var link) && link.SessionId == id).ToList();
                try
                {
                    if (loadedMatches.Count == 0)
                    {
                        await ChatStudio.DeleteSessionAsync(id, ct);
                    }
                    else
                    {
                        foreach (var entry in loadedMatches)
                        {
                            if (!await ChatDeleteRemoteAsync(entry, quiet: true)) { failedMessage = "未能移入回收站：" + Shorten(entry.Title, 24); break; }
                            if (!AccountCurrent || key != activeAccount) { failedMessage = "账号已变化，已中止。"; break; }
                            entry.Dropped = true;
                            if (entry.Active && entry.Info.Id.Length > 0 && !ChatDeleteAlreadyCancelledStudio(entry))
                            {
                                try { entry.Update(await ChatCancelJobAsync(entry, entry.Info.Id, lifetime.Token)); } catch { }
                            }
                            entries.Remove(entry);
                        }
                        if (failedMessage.Length > 0) break;
                    }
                    taskSidebarPendingSessions.RemoveAll(x => x.Id == id);
                    taskSidebarFailedSessions.Remove(id);
                    processed++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { failedMessage = "操作已取消。"; break; }
                catch (Exception ex) when (ex is ServiceError or AuthRequired or System.Net.Http.HttpRequestException or TaskCanceledException)
                {
                    failedMessage = UiFailureText(ex);
                    break;
                }
            }
        }
        finally
        {
            clearingHistory = false;
            var remaining = Math.Max(0, totalTargets - processed);
            if (AccountCurrent && key == activeAccount && epoch == chatHistoryEpoch)
            {
                TaskSidebarPopulateFilters();
                TaskSidebarUpdateLoadMoreUi();
                UpdateComposer();
                Render();
                NotifySessionCatalogChanged();
            }
            if (failedMessage.Length > 0)
                ShowClearAllPrompt($"已移入回收站 {processed} 条；失败或剩余 {remaining} 条尚未处理。" +
                    (skippedCount > 0 ? $"另有 {skippedCount} 条未入库、离线或正在首次保存的会话已原样保留。" : "") +
                    $"\n{failedMessage}\n\n已移入回收站的会话可在回收站恢复；可稍后重试未处理部分。",
                    "清空全部历史未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            else if (totalTargets > 0 && AccountCurrent && key == activeAccount)
                ShowClearAllPrompt($"已将当前账号已入库的 {processed} 条会话移入回收站，可在回收站恢复。" +
                    (skippedCount > 0 ? $"另有 {skippedCount} 条未入库、离线或正在首次保存的会话已原样保留。" : ""),
                    "清空全部历史", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private bool TaskSidebarFirstSaveInFlight(Entry entry)
    {
        if (!entry.Active) return false;
        if (ChatActiveRoute(entry) is { PendingTurnId.Length: 0 }) return true;
        return chatEntryLinks.TryGetValue(entry, out var link) && link.Summary is { TurnCount: 0 };
    }

    private async Task DropEntryAsync(Entry entry)
    {
        if (!Owns(entry)) return;
        if (!await ChatDeleteRemoteAsync(entry) || !Owns(entry)) return;
        entry.Dropped = true;
        if (entry.Active && entry.Info.Id.Length > 0 && !ChatDeleteAlreadyCancelledStudio(entry))
        {
            try { entry.Update(await ChatCancelJobAsync(entry, entry.Info.Id, lifetime.Token)); } catch { }
        }
        var index = History.Items.IndexOf(entry);
        var historyBefore = CaptureHistoryRows();
        entries.Remove(entry);
        QueueHistoryMotion(historyBefore);
        if (index < 0 || !Owns(entry)) return;
        if (History.SelectedItem == null && History.HasItems)
            History.SelectedIndex = Math.Min(index, History.Items.Count - 1);
        UpdateComposer();
        Render();
        NotifySessionCatalogChanged();
    }

    // =====================================================================
    // Smart input suggestions (ghost text): per-conversation, memory only.
    // =====================================================================

    private Entry? CurrentSuggestionEntry()
    {
        if (!suggestionSettings.Enabled || lifetime.IsCancellationRequested) return null;
        if (!AccountCurrent || !TaskArea.IsVisible || !Prompt.IsEnabled) return null;
        if (Prompt.Text.Length > 0) return null;
        // A pending quote is already the beginning of the follow-up, so do not draw ghost text
        // (or the empty-input hint) after the inline quote chip.
        if (pendingQuote != null) return null;
        if (Selected is not { Dropped: false } entry || entry.Owner != activeAccount) return null;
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
        Hint.Visibility = Prompt.Text.Length == 0 && pendingQuote == null && SuggestionLayer.Visibility != Visibility.Visible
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
    /// Completed turns of a conversation (all five actions), oldest first, trimmed to the backend budget:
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
            if (message.FollowMark.Length > 0)
            {
                builder.Append(message.FollowMark);
                if (message.ReplyToActionLabel.Length > 0) builder.Append("（针对「").Append(message.ReplyToActionLabel).Append("」结果）");
                builder.Append(" · ");
            }
            builder.Append(message.Role == "user" ? "你：" : "AI：");
            if (message.ActionLabel.Length > 0) builder.Append("【").Append(message.ActionLabel).Append("】");
            builder.Append(message.Text);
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
        Motion.AnimationSettingChanged -= OnMotionSettingChanged;
        foreach (var panel in waitingAnimations.ToList())
            for (int i = 1; i < panel.Children.Count; i++) panel.Children[i].BeginAnimation(OpacityProperty, null);
        waitingAnimations.Clear();
        if (WelcomeBook.RenderTransform is TranslateTransform welcomeOffset)
        {
            welcomeOffset.BeginAnimation(TranslateTransform.YProperty, null);
            welcomeOffset.Y = 0;
        }
        Sharing.Close();
        Trash.Close();
        Textbook.Close();
        // A real exit (prompted "停止任务并退出" or no task running) must not leave background
        // polling alive; ForceClose cancels and releases every workbench view immediately.
        TeachingDesk.ForceClose();
        ExerciseGenerator.ForceClose();
        ReviewGenerator.ForceClose();
        PracticeLoop.ForceClose();
        CoachHome.ForceClose();
        noticeTimer?.Stop();
        trayIcon?.Dispose();
        Pomodoro.Shutdown();
        reminderTimer.Stop();
        offlineTimer.Stop();
        lifetime.Cancel();
        service.Dispose();
        lifetime.Dispose();
    }
}
