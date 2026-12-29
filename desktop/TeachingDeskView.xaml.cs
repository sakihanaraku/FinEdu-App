using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace FinEduApp;

internal sealed class TeachingStageItem
{
    public string Key { get; init; } = "";
    public string Number { get; init; } = "";
    public string Title { get; init; } = "";
    public string StateText { get; init; } = "";
    public string Hint { get; init; } = "";
    public bool Selected { get; init; }
    public bool Busy { get; init; }
}

internal sealed record ReviewFileChip(string Name, byte[] Data)
{
    public string ShortName => Name.Length <= 14 ? Name : Name[..11] + "…" + Name[(Name.LastIndexOf('.') + 1)..];
}

/// <summary>
/// Teacher-only three-stage workbench modeled on TextbookView. Replaces the teacher's
/// 备课设计 / 练习生成 / 作业点评 chat-composer tabs with three distinct pages linked by
/// explicit stage confirmation and upstream content handoff.
/// </summary>
public partial class TeachingDeskView : UserControl
{
    private static readonly Brush Ink = Freeze(23, 47, 57);
    private static readonly Brush Muted = Freeze(91, 114, 123);
    private static readonly Brush Teal = Freeze(0, 108, 99);
    private static readonly Brush Line = Freeze(220, 229, 230);
    private static readonly Brush PaleTeal = Freeze(231, 245, 241);
    private static readonly Brush Mist = Freeze(244, 248, 248);
    private static readonly Brush Danger = Freeze(168, 71, 37);
    private static readonly Brush PaleDanger = Freeze(253, 235, 228);
    private static readonly Brush Amber = Freeze(150, 92, 16);
    private static readonly Brush PaleAmber = Freeze(255, 243, 220);

    private Backend? backend;
    private CancellationTokenSource? linked;
    private CancellationToken token;
    private TeachingStore? store;
    private List<TeachingProject> projects = [];
    private TeachingProject? current;
    private string selectedStage = "design";
    /// <summary>Non-empty when this instance is a standalone generator ("exercise" or "review").</summary>
    private string standaloneStage = "";
    /// <summary>True when this instance is the student's own 作业点评 workbench (student account).</summary>
    private bool studentMode;
    private bool bindingProjects;
    private bool editingMeta;
    private bool opened;
    private bool projectDeletePending;
    // True after navigation hid this page while a job is still generating in the background.
    private bool detached;
    // Narrow-window layout (list stacked above the work pane, wrapping rows, vertical forms).
    private bool compactLayout;

    private ModelInfo[] models = [];
    private ModelInfo? selectedModel;
    private string selectedEffort = "none";
    private string modelNotice = "";
    private bool modelNoticeIsError;
    private bool modelBusy;
    private bool modelCanRefresh;
    private int modelLoad;
    private string preferredModelId = "";
    private string preferredEffort = "none";

    // One model generation at a time on this page; jobCts stops polling without closing the page.
    private CancellationTokenSource? jobCts;
    private string? runningJobId;
    private string? runningStage;
    private string liveText = "";
    private long lastPreviewTick;
    private MarkdownView? livePreview;

    private readonly List<ReviewFileChip> reviewFiles = [];
    private DeliveryPackage? exerciseDelivery;
    private string exerciseDeliveryProjectId = "";
    private bool exerciseDeliveryBusy;

    public event Action? Back;
    public event Action<string>? StageSelected;
    /// <summary>Raised when a delivery package (试卷 Word / Markdown / 图片) has been written to disk.</summary>
    internal event Action<DeliveryPackage>? DeliveryReady;
    /// <summary>(stage, recordId, status running|completed|failed|cancelled|delivered, delivery) — drives sub-agent cards in chat.</summary>
    internal event Action<string, string, string, DeliveryPackage?>? RecordProgress;
    /// <summary>Raised when text is selected inside a draft Markdown preview (snapshot null on clear/unload).</summary>
    internal event Action<MarkdownView, string, TextSelectionSnapshot?>? PreviewSelectionChanged;
    /// <summary>Raised when a running background job starts, finishes or resumes (tray tooltip + close prompt).</summary>
    internal event Action? BackgroundChanged;
    /// <summary>Raised once per terminal background outcome: (source, title, isError, recordId, stageKey).</summary>
    internal event Action<string, string, bool, string, string>? TaskCompleted;

    internal void ShowStatus(string text, bool isError = false) => SetStatus(text, isError);

    public string SelectedStage => selectedStage;

    /// <summary>True while this page still has a generation job in flight, visible or in the background.</summary>
    internal bool IsGenerating => runningStage != null;
    private string BackgroundSource => IsStandalone ? (studentMode ? "student-review" : standaloneStage) : "teaching";
    internal string GeneratingLabel
    {
        get
        {
            var p = current;
            if (runningStage == null) return IsStandalone ? StageTitle(standaloneStage) : "教师工作台";
            var stage = StageTitle(runningStage);
            return IsStandalone
                ? $"{stage} · {p?.DisplayTitle ?? "教学任务"}"
                : $"教学 · {p?.DisplayTitle ?? "教学项目"}（{stage}）";
        }
    }

    internal bool IsStandalone => standaloneStage.Length > 0;
    internal string StandaloneStage => standaloneStage;

    /// <summary>
    /// Turns this instance into a standalone generator for 练习生成 or 作业点评: its own store file,
    /// no stage strip and no cross-links into the 备课设计 project flow.
    /// </summary>
    internal void ConfigureStandalone(string stageKey, bool student = false)
    {
        standaloneStage = NormalizeStage(stageKey) == "exercise" ? "exercise" : "review";
        studentMode = student && standaloneStage == "review";
        selectedStage = standaloneStage;
        ApplyStandaloneChrome();
    }

    /// <summary>The student's own 作业点评 workbench: same page, own store file and own wording.</summary>
    private bool StudentReview => IsStandalone && studentMode;
    private string CurrentDesktopProjectFile => standaloneStage switch
    {
        "exercise" => "exercise-generators.json",
        "review" => studentMode ? "student-review-generators.json" : "review-generators.json",
        _ => "teaching-projects.json",
    };

    private void ApplyStandaloneChrome()
    {
        if (!IsStandalone) return;
        UpdateTeacherEntryVisibility();
        StageStrip.Visibility = Visibility.Collapsed;
        WelcomeSteps.Visibility = Visibility.Collapsed;
        CloseButton.Content = studentMode ? "返回今日学习" : "返回备课讨论";
        AutomationProperties.SetName(CloseButton, (string)CloseButton.Content);
        if (studentMode)
        {
            WelcomeTitle.Text = "上传作业，得到属于你的点评报告";
            WelcomeDesc.Text = "粘贴题目与你的作答（或上传作业照片），生成逐题得分、错因分析与订正建议；成绩与薄弱点会记入你的学习记录，供学习教练后续跟进。";
            WelcomeNewButton.Content = "＋  新建点评";
            WelcomeFootnote.Text = "独立点评：内容只保存在你的本机账户目录；确认后可导出 Word 或复制全文。";
            CreateTitle.Text = "新建点评任务";
            CreateHint.Text = "填写本次作业的名称、学科与学段；创建后粘贴题目与你的作答，或上传作业照片。";
            NewTopicLabel.Text = "作业名称 / 课题 *";
            CreateConfirmButton.Content = "创建并进入作业点评";
            ListTitle.Text = "点评记录";
            NewProjectButton.Content = "＋ 新建点评";
            ListEmpty.Text = "还没有点评记录";
            return;
        }
        ListTitle.Text = standaloneStage == "exercise" ? "练习记录" : "批改记录";
        NewProjectButton.Content = standaloneStage == "exercise" ? "＋ 新建练习" : "＋ 新建批改";
        ListEmpty.Text = standaloneStage == "exercise" ? "还没有练习记录" : "还没有批改记录";
        if (standaloneStage == "exercise")
        {
            WelcomeTitle.Text = "直接命制一套可打印的练习卷";
            WelcomeDesc.Text = "填写学科、课题与命题要求，一键生成完整练习卷（含参考答案与解析），并自动交付 Word、Markdown 与试卷图片。练习生成独立于备课设计，不依赖任何教案项目。";
            WelcomeNewButton.Content = "＋  新建练习";
            WelcomeFootnote.Text = "独立生成：不会读取或改动「备课设计」项目；如需参考某份教案，可在命题参数的「参考材料」中粘贴。";
            CreateTitle.Text = "新建练习任务";
            CreateHint.Text = "填写练习对应的名称、学科与学段；创建后填写命题参数并点击「生成练习卷」。";
            NewTopicLabel.Text = "课题 / 练习名称 *";
            CreateConfirmButton.Content = "创建并进入练习生成";
        }
        else
        {
            WelcomeTitle.Text = "上传作业，直接得到批改点评报告";
            WelcomeDesc.Text = "粘贴原题与学生作答（或上传作业照片/文件），生成逐题评分建议、错因归因、订正建议与教学回补建议。作业点评独立于备课设计，不依赖任何教案或练习卷。";
            WelcomeNewButton.Content = "＋  新建批改";
            WelcomeFootnote.Text = "独立批改：不会读取或改动「备课设计」项目；可随时导出点评 Word 或复制全文。";
            CreateTitle.Text = "新建批改任务";
            CreateHint.Text = "填写本次批改的名称、学科与学段；创建后粘贴原题与学生作答，或上传作业照片。";
            NewTopicLabel.Text = "批改名称 / 课题 *";
            CreateConfirmButton.Content = "创建并进入作业点评";
        }
    }

    private string RecordNoun => !IsStandalone ? "教学项目"
        : studentMode ? "点评记录" : standaloneStage == "exercise" ? "练习记录" : "批改记录";

    private string StandaloneNewTitle => StudentReview ? "新建点评任务" : standaloneStage == "exercise" ? "新建练习任务" : "新建批改任务";
    private string StandaloneEditTitle => StudentReview ? "编辑点评信息" : standaloneStage == "exercise" ? "编辑练习信息" : "编辑批改信息";
    private string StandaloneTopicLabel => StudentReview ? "作业名称 / 课题 *" : standaloneStage == "exercise" ? "课题 / 练习名称 *" : "批改名称 / 课题 *";
    private string StandaloneCreateLabel => StudentReview ? "创建并进入作业点评" : standaloneStage == "exercise" ? "创建并进入练习生成" : "创建并进入作业点评";
    private string ReviewStartLabel => StudentReview ? "开始作业点评" : "开始批改点评";

    /// <summary>Default 点评要求 written into a new student review record.</summary>
    private const string StudentReviewNotes = "逐步检查我的作答，指出做对的地方和第一个出错步骤，给出得分、错因分析与订正建议。";

    public TeachingDeskView()
    {
        InitializeComponent();
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
        InitializeContextUi();
        InitializeOutcomeUi();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        Loaded += (_, _) => ApplyResponsiveLayout();
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal static string NormalizeStage(string? key) => key switch
    {
        "lesson" or "design" => "design",
        "quiz" or "exercise" => "exercise",
        "review" or "feedback" => "review",
        _ => "design",
    };

    internal static string ModeCodeForStage(string stageKey) => NormalizeStage(stageKey) switch
    {
        "exercise" => "quiz",
        "review" => "review",
        _ => "lesson",
    };

    private static string StageTitle(string key) => NormalizeStage(key) switch
    {
        "exercise" => "练习生成",
        "review" => "作业点评",
        _ => "备课设计",
    };

    private static string StageHeaderSub(string key) => NormalizeStage(key) switch
    {
        "exercise" => "配套命题 · 试卷 Word / Markdown / 图片交付",
        "review" => "原题对照 · 作答图片识别 · 错因归因与巩固练习",
        _ => "教案定稿 · 目标 / 流程 / 评价 · 可导出 Word",
    };

    private bool HasModel => selectedModel != null;
    private string ModelId => selectedModel?.Id ?? "";
    private string Effort => selectedModel?.ResolveEffort(selectedEffort) ?? "none";
    private bool IsBusy => runningStage != null;

    internal void Open(Backend service, CancellationToken lifetimeToken, string stageKey = "design",
        string? modelId = null, string? effort = null, string? projectId = null, bool autoRun = false,
        bool student = false)
    {
        // The same instance serves the teacher's generator and the student's 作业点评 page;
        // re-apply the chrome whenever the account side changes.
        if (IsStandalone && student != studentMode) ConfigureStandalone(standaloneStage, student);
        // Coming back to a page whose previous job is still running resumes it in place instead of
        // discarding the in-flight generation. Results stay in `current` and are saved when they land.
        if (detached && ReferenceEquals(backend, service) && IsBusy && !token.IsCancellationRequested)
        {
            detached = false;
            opened = true;
            BackgroundChanged?.Invoke();
            return;
        }
        // Re-entering while already bound (e.g. clicking another stage radio in the top bar)
        // switches stage without wiping unsaved inputs or restarting model loading.
        if (opened && ReferenceEquals(backend, service) && store != null && !token.IsCancellationRequested)
        {
            if (projectId is { Length: > 0 })
            {
                // A 备课讨论-routed record may have been written to disk after this page opened:
                // reload the store and focus that record (optionally starting its generation).
                SaveStore(quiet: true);
                projects = store.Load();
                var routed = projects.FirstOrDefault(p => p.Id == projectId);
                if (routed != null && !ReferenceEquals(routed, current))
                {
                    if (HasPendingOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
                    {
                        SetStatus("当前成果草稿有未保存的修改，请先回到「成果与版本」保存成功后再切换课题。", true);
                        return;
                    }
                    current = routed;
                    ResetContextForProject();
                    reviewFiles.Clear();
                    exerciseDelivery = null;
                    exerciseDeliveryProjectId = "";
                    BindProjects(routed.Id);
                    ShowProjectPanel();
                    selectedStage = IsStandalone ? standaloneStage : NormalizeStage(stageKey);
                    EnsureExerciseDeliveryLoaded();
                    RenderProject();
                    RefreshProjectRows();
                    SetStatus($"已打开「{routed.DisplayTitle}」，内容自动保存在本机。");
                }
                else SelectStage(IsStandalone ? standaloneStage : NormalizeStage(stageKey), notify: false);
                if (autoRun) _ = RunRoutedAsync(projectId);
                return;
            }
            SelectStage(NormalizeStage(stageKey), notify: false);
            return;
        }
        if (HasPendingOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
        {
            SetStatus("当前成果草稿有未保存的修改，请先回到「成果与版本」保存成功后再切换页面或账户。", true);
            return;
        }
        Close();
        backend = service;
        opened = true;
        linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        token = linked.Token;
        store = new TeachingStore(service.AccountRoot, CurrentDesktopProjectFile);
        projects = store.Load();
        current = projectId is { Length: > 0 }
            ? projects.FirstOrDefault(p => p.Id == projectId) ?? projects.FirstOrDefault()
            : projects.FirstOrDefault();
        ResetContextForProject();
        selectedStage = IsStandalone ? standaloneStage : NormalizeStage(stageKey);
        editingMeta = false;
        preferredModelId = modelId ?? "";
        preferredEffort = effort ?? "none";
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        modelNotice = "正在读取 DeepSeek 模型列表…";
        modelNoticeIsError = false;
        modelBusy = true;
        modelCanRefresh = false;
        reviewFiles.Clear();
        exerciseDelivery = null;
        exerciseDeliveryProjectId = "";
        exerciseDeliveryBusy = false;
        RenderModelMenu();
        RenderModelHeader();
        BindProjects(current?.Id);
        if (current != null) ShowProjectPanel(); else ShowWelcome();
        EnsureExerciseDeliveryLoaded();
        RenderProject();
        SetStatus(current == null
            ? (IsStandalone ? $"还没有{StageTitle(standaloneStage)}记录，点击「{StageTitle(standaloneStage)}」页的新建按钮开始。"
                : "还没有教学项目，点击「新建教学项目」开始三步产出。")
            : (IsStandalone ? $"已加载本机{RecordNoun}，所有内容自动保存在本机。"
                : "项目已在本机自动加载；先备课设计，确认后依次进入练习与点评。"));
        _ = LoadInitialAsync(autoRun ? projectId : null);
    }

    private async Task RunRoutedAsync(string projectId)
    {
        var p = current;
        if (p == null || p.Id != projectId || IsBusy) return;
        var stageKey = IsStandalone ? standaloneStage : selectedStage;
        if (stageKey == "review" && p.StudentWork.Trim().Length == 0 && reviewFiles.Count == 0)
        {
            SetStatus("缺少学生作答，无法运行作业点评子智能体；请先粘贴原题与学生作答。", true);
            RecordProgress?.Invoke("review", p.Id, "failed", null);
            return;
        }
        if (!HasModel)
        {
            SetStatus("模型列表尚未就绪，暂时无法运行子智能体，请稍后重试。", true);
            return;
        }
        await RunStageAsync(stageKey, false);
    }

    public void Close() => CloseCore(force: false);

    /// <summary>Closes the page and tears down any in-flight job; used when the window itself is exiting.</summary>
    internal void ForceClose() => CloseCore(force: true);

    private void CloseCore(bool force)
    {
        // A failed/unsaved outcome draft must never be discarded by a page switch: keep the
        // overlay, edits and retry state alive. Returning to this page resumes the same editor.
        if (!force && HasUnsavedOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
        {
            outcomeMessage = "成果草稿有未保存的修改，已保留在当前编辑页；请先在「成果与版本」中保存成功后再离开。";
            RenderOutcome();
            NotifyOutcomeChanged();
            return;
        }
        CloseOutcomeNow();
        SaveStore(quiet: true);
        if (!force && runningStage != null && !token.IsCancellationRequested)
        {
            // Navigation must not cancel an AI generation: keep polling and save the result when it lands.
            detached = true;
            opened = false;
            BackgroundChanged?.Invoke();
            return;
        }
        detached = false;
        var cts = jobCts;
        jobCts = null;
        var wasBusy = runningStage != null;
        runningJobId = null;
        runningStage = null;
        liveText = "";
        livePreview = null;
        linked?.Cancel();
        cts?.Cancel();
        cts?.Dispose();
        linked?.Dispose();
        linked = null;
        token = CancellationToken.None;
        backend = null;
        store = null;
        current = null;
        ResetContextForProject();
        projects = [];
        models = [];
        selectedModel = null;
        opened = false;
        reviewFiles.Clear();
        StageHost.Children.Clear();
        UpdateTeacherEntryVisibility();
        if (wasBusy) BackgroundChanged?.Invoke();
    }

    private async Task LoadInitialAsync(string? autoRunProjectId = null)
    {
        var service = backend;
        var ct = token;
        if (service == null) return;
        await RefreshModelsAsync();
        if (ct.IsCancellationRequested || !ReferenceEquals(service, backend)) return;
        RenderStageStrip();
        RenderStageHost();
        if (autoRunProjectId is { Length: > 0 } && current?.Id == autoRunProjectId)
            _ = RunRoutedAsync(autoRunProjectId);
    }

    private async void ReloadModelsAsync() => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        var service = backend;
        if (service == null || token.IsCancellationRequested) return;
        var ct = token;
        var previousModelId = selectedModel?.Id ?? preferredModelId;
        var previousEffort = selectedModel != null ? selectedEffort : preferredEffort;
        var request = ++modelLoad;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        SetModelState("正在读取 DeepSeek 模型列表…", false, true, false);
        try
        {
            var loaded = await service.Models(ct);
            if (request != modelLoad || service != backend || ct.IsCancellationRequested) return;
            models = loaded ?? [];
            var previous = models.FirstOrDefault(m => m.Id == previousModelId);
            var next = previous ?? models.FirstOrDefault();
            selectedModel = next;
            selectedEffort = next?.ResolveEffort(previous != null ? previousEffort : null) ?? "none";
            var failure = next == null ? "未找到可用的文本模型，请刷新重试。" : "";
            SetModelState(failure, failure.Length > 0, false, true);
            if (current != null && !IsBusy) RenderStageHost();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (request != modelLoad || service != backend || ct.IsCancellationRequested) return;
            models = [];
            selectedModel = null;
            selectedEffort = "none";
            SetModelState(ex is ServiceError ? ex.Message : "无法读取模型列表，请刷新重试。", true, false, true);
        }
    }

    private void RenderModelMenu() =>
        ModelSelector.SetState(models, selectedModel, selectedEffort, modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);

    private void SetModelState(string notice, bool isError, bool busy, bool canRefresh)
    {
        modelNotice = notice;
        modelNoticeIsError = isError;
        modelBusy = busy;
        modelCanRefresh = canRefresh;
        RenderModelMenu();
    }

    private void PickModel(ModelInfo model)
    {
        selectedEffort = model.ResolveEffort(selectedModel?.Id == model.Id ? selectedEffort : null);
        selectedModel = model;
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
        RenderStageHost();
    }

    private void PickEffort(string effort)
    {
        if (selectedModel == null) return;
        selectedEffort = selectedModel.ResolveEffort(effort);
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
    }

    private void ResetModelSelection()
    {
        var first = models.FirstOrDefault();
        if (first == null) return;
        selectedModel = first;
        selectedEffort = first.ResolveEffort();
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
        RenderStageHost();
    }

    private void SetStatus(string text, bool isError = false)
    {
        TeachingStatus.Text = text;
        TeachingStatus.Foreground = isError ? Danger : Muted;
    }

    // ---------------------------------------------------------------- navigation & project list

    private void EnterPanel(FrameworkElement panel)
    {
        var wasVisible = panel.Visibility == Visibility.Visible;
        foreach (var candidate in new FrameworkElement[] { WelcomePanel, CreatePanel, ProjectPanel })
        {
            if (ReferenceEquals(candidate, panel) || candidate.Visibility != Visibility.Visible) continue;
            candidate.BeginAnimation(UIElement.OpacityProperty, null);
            candidate.Visibility = Visibility.Collapsed;
        }
        if (wasVisible) { UpdateTeacherEntryVisibility(); return; }
        panel.Visibility = Visibility.Visible;
        UpdateTeacherEntryVisibility();
        if (IsLoaded && Motion.Enabled) Motion.Enter(panel, 10, Motion.Page);
    }

    private void ShowWelcome()
    {
        editingMeta = false;
        EnterPanel(WelcomePanel);
        RenderModelHeader();
    }

    private void ShowCreate() => EnterPanel(CreatePanel);

    private void ShowProjectPanel()
    {
        editingMeta = false;
        EnterPanel(ProjectPanel);
        RenderModelHeader();
    }

    private void RenderModelHeader()
    {
        UpdateTeacherEntryVisibility();
        if (IsStandalone)
        {
            HeaderTitle.Text = StageTitle(standaloneStage);
            HeaderSub.Text = studentMode
                ? "原题对照 · 作答照片识别 · 得分与错因归因"
                : StageHeaderSub(standaloneStage);
            return;
        }
        HeaderTitle.Text = current != null && ProjectPanel.Visibility == Visibility.Visible
            ? StageTitle(selectedStage) : "教学产出工作台";
            HeaderSub.Text = current != null && ProjectPanel.Visibility == Visibility.Visible
                ? StageHeaderSub(selectedStage) : "设计 → 练习 → 点评 · 阶段确认流转";
    }

    // 教学背景与进度 / 成果与版本 belong to the formal teacher three-stage workbench only.
    // Standalone generators (teacher exercise/review and the student's own review page) never
    // show these entries; nor do the welcome/create panels or a closed/unbound page.
    private void UpdateTeacherEntryVisibility()
    {
        var show = !IsStandalone && opened && current != null && ProjectPanel.Visibility == Visibility.Visible;
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (TeachingContextButton.Visibility != visibility) TeachingContextButton.Visibility = visibility;
        if (TeachingOutcomeButton.Visibility != visibility) TeachingOutcomeButton.Visibility = visibility;
    }

    // 950x660 / 1160x790 with the task sidebar open can leave the workbench only ~300/372 DIPs
    // wide. Below this breakpoint the project list stacks above the work pane, rows wrap and the
    // stage page scrolls vertically; wider layouts keep the original three-column design.
    private const double CompactWidthBreakpoint = 640;

    private void ApplyResponsiveLayout()
    {
        var w = ActualWidth;
        if (double.IsNaN(w) || w <= 0) return;
        var compact = w < CompactWidthBreakpoint;
        var changed = compact != compactLayout;
        compactLayout = compact;
        if (compact)
        {
            HeaderTitle.FontSize = 21;
            HeaderSub.MaxWidth = Math.Max(120, w - 24);
            HeaderSub.Margin = new Thickness(0, 2, 0, 6);
            HeaderSub.VerticalAlignment = VerticalAlignment.Center;
            TeachingContextButton.Margin = new Thickness(0, 0, 8, 6);
            TeachingOutcomeButton.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(FooterActions, 1);
            Grid.SetColumn(FooterActions, 0);
            Grid.SetColumnSpan(FooterActions, 2);
            FooterActions.HorizontalAlignment = HorizontalAlignment.Left;
            FooterActions.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetColumnSpan(TeachingStatus, 2);
            TeachingStatus.TextWrapping = TextWrapping.Wrap;
            TeachingStatus.TextTrimming = TextTrimming.None;

            WelcomeSteps.Columns = 1;
            WelcomeSteps.Rows = 3;

            CreateSubjectGrid.ColumnDefinitions[1].Width = new GridLength(0);
            CreateSubjectGrid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(CreateSubjectLeft, 0); Grid.SetColumn(CreateSubjectLeft, 0); Grid.SetColumnSpan(CreateSubjectLeft, 3);
            Grid.SetRow(CreateSubjectRight, 1); Grid.SetColumn(CreateSubjectRight, 0); Grid.SetColumnSpan(CreateSubjectRight, 3);
            CreateSubjectRight.Margin = new Thickness(0, 8, 0, 0);
            CreateDurationGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            CreateDurationGrid.ColumnDefinitions[1].Width = new GridLength(0);
            CreateDurationGrid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetRow(CreateDurationLeft, 0); Grid.SetColumn(CreateDurationLeft, 0); Grid.SetColumnSpan(CreateDurationLeft, 3);
            Grid.SetRow(CreateDurationRight, 1); Grid.SetColumn(CreateDurationRight, 0); Grid.SetColumnSpan(CreateDurationRight, 3);
            CreateDurationRight.Margin = new Thickness(0, 8, 0, 0);

            Grid.SetRow(ProjectListPane, 0); Grid.SetRowSpan(ProjectListPane, 1);
            Grid.SetColumn(ProjectListPane, 0); Grid.SetColumnSpan(ProjectListPane, 3);
            ProjectListPane.MaxHeight = 180;
            ProjectListPane.Margin = new Thickness(0);
            Grid.SetRow(WorkPane, 2); Grid.SetRowSpan(WorkPane, 1);
            Grid.SetColumn(WorkPane, 0); Grid.SetColumnSpan(WorkPane, 3);
            WorkPane.Margin = new Thickness(0, 12, 0, 0);

            ProjectTitleRow.Orientation = Orientation.Vertical;
            ProjectTitle.TextWrapping = TextWrapping.Wrap;
            ProjectTitle.TextTrimming = TextTrimming.None;
            ProjectTitle.MaxWidth = Math.Max(120, w - 70);
            ProjectMeta.TextWrapping = TextWrapping.Wrap;
            ProjectMeta.TextTrimming = TextTrimming.None;
            EditMetaButton.Margin = new Thickness(0, 5, 0, 0);
            EditMetaButton.HorizontalAlignment = HorizontalAlignment.Left;

            StageStrip.ItemsPanel = (ItemsPanelTemplate)FindResource("StageStripPanelCompact");
        }
        else
        {
            HeaderTitle.FontSize = 25;
            HeaderSub.MaxWidth = double.PositiveInfinity;
            HeaderSub.Margin = new Thickness(12, 0, 0, 6);
            HeaderSub.VerticalAlignment = VerticalAlignment.Bottom;
            TeachingContextButton.Margin = new Thickness(18, 0, 0, 0);
            TeachingOutcomeButton.Margin = new Thickness(8, 0, 0, 0);

            Grid.SetRow(FooterActions, 0);
            Grid.SetColumn(FooterActions, 1);
            Grid.SetColumnSpan(FooterActions, 1);
            FooterActions.HorizontalAlignment = HorizontalAlignment.Right;
            FooterActions.Margin = new Thickness(14, 0, 0, 0);
            Grid.SetColumnSpan(TeachingStatus, 1);
            TeachingStatus.TextWrapping = TextWrapping.NoWrap;
            TeachingStatus.TextTrimming = TextTrimming.CharacterEllipsis;

            WelcomeSteps.Columns = 0;
            WelcomeSteps.Rows = 1;

            CreateSubjectGrid.ColumnDefinitions[1].Width = new GridLength(12);
            CreateSubjectGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(CreateSubjectLeft, 0); Grid.SetColumn(CreateSubjectLeft, 0); Grid.SetColumnSpan(CreateSubjectLeft, 1);
            Grid.SetRow(CreateSubjectRight, 0); Grid.SetColumn(CreateSubjectRight, 2); Grid.SetColumnSpan(CreateSubjectRight, 1);
            CreateSubjectRight.Margin = new Thickness(0);
            CreateDurationGrid.ColumnDefinitions[0].Width = new GridLength(200);
            CreateDurationGrid.ColumnDefinitions[1].Width = new GridLength(12);
            CreateDurationGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(CreateDurationLeft, 0); Grid.SetColumn(CreateDurationLeft, 0); Grid.SetColumnSpan(CreateDurationLeft, 1);
            Grid.SetRow(CreateDurationRight, 0); Grid.SetColumn(CreateDurationRight, 2); Grid.SetColumnSpan(CreateDurationRight, 1);
            CreateDurationRight.Margin = new Thickness(0);

            Grid.SetRow(ProjectListPane, 0); Grid.SetRowSpan(ProjectListPane, 3);
            Grid.SetColumn(ProjectListPane, 0); Grid.SetColumnSpan(ProjectListPane, 1);
            ProjectListPane.MaxHeight = double.PositiveInfinity;
            ProjectListPane.Margin = new Thickness(0);
            Grid.SetRow(WorkPane, 0); Grid.SetRowSpan(WorkPane, 3);
            Grid.SetColumn(WorkPane, 2); Grid.SetColumnSpan(WorkPane, 1);
            WorkPane.Margin = new Thickness(0);

            ProjectTitleRow.Orientation = Orientation.Horizontal;
            ProjectTitle.TextWrapping = TextWrapping.NoWrap;
            ProjectTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            ProjectTitle.MaxWidth = 480;
            ProjectMeta.TextWrapping = TextWrapping.NoWrap;
            ProjectMeta.TextTrimming = TextTrimming.CharacterEllipsis;
            EditMetaButton.Margin = new Thickness(10, 0, 0, 0);
            EditMetaButton.HorizontalAlignment = HorizontalAlignment.Center;

            StageStrip.ItemsPanel = (ItemsPanelTemplate)FindResource("StageStripPanelWide");
        }
        if (changed && current != null && ProjectPanel.Visibility == Visibility.Visible)
        {
            // Rebuild rows that switch between columns/wrapping so every control stays reachable.
            RenderProject();
        }
    }

    private void BindProjects(string? selectedId)
    {
        bindingProjects = true;
        try
        {
            ProjectList.ItemsSource = null;
            ProjectList.ItemsSource = projects;
            ProjectList.SelectedItem = selectedId == null
                ? null
                : projects.FirstOrDefault(p => p.Id == selectedId) ?? projects.FirstOrDefault();
            ListEmpty.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ProjectCount.Text = projects.Count == 0 ? "" : $"{projects.Count} 个";
        }
        finally { bindingProjects = false; }
    }

    private void RefreshProjectRows()
    {
        ProjectList.Items.Refresh();
        ProjectCount.Text = projects.Count == 0 ? "" : $"{projects.Count} 个";
        ListEmpty.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveStore(bool quiet = false)
    {
        if (store == null) return;
        try
        {
            current?.Touch();
            store.Save(projects);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!quiet) SetStatus("保存本地项目失败：" + ex.Message, true);
        }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Back?.Invoke();

    private void NewProjectClick(object sender, RoutedEventArgs e)
    {
        if (backend == null || token.IsCancellationRequested) return;
        editingMeta = false;
        CreateTitle.Text = IsStandalone ? StandaloneNewTitle : "新建教学项目";
        CreateConfirmButton.Content = IsStandalone ? StandaloneCreateLabel : "创建并进入备课设计";
        if (IsStandalone) NewTopicLabel.Text = StandaloneTopicLabel;
        NewTopicBox.Text = "";
        NewSubjectBox.Text = current?.Subject ?? "";
        NewGradeBox.Text = current?.Grade ?? "";
        NewDurationBox.Text = current?.Duration ?? "45 分钟";
        NewLearnerBox.Text = current?.LearnerNote ?? "";
        NewError.Visibility = Visibility.Collapsed;
        ShowCreate();
        Dispatcher.BeginInvoke(new Action(() => NewTopicBox.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void EditMetaClick(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        editingMeta = true;
        CreateTitle.Text = IsStandalone ? StandaloneEditTitle : "编辑项目信息";
        CreateConfirmButton.Content = "保存修改";
        NewTopicBox.Text = current.Topic;
        NewSubjectBox.Text = current.Subject;
        NewGradeBox.Text = current.Grade;
        NewDurationBox.Text = current.Duration;
        NewLearnerBox.Text = current.LearnerNote;
        NewError.Visibility = Visibility.Collapsed;
        ShowCreate();
    }

    private void CreateCancelClick(object sender, RoutedEventArgs e)
    {
        if (current != null) ShowProjectPanel();
        else ShowWelcome();
    }

    private void CreateConfirmClick(object sender, RoutedEventArgs e)
    {
        var topic = NewTopicBox.Text.Trim();
        var subject = NewSubjectBox.Text.Trim();
        var grade = NewGradeBox.Text.Trim();
        if (IsStandalone)
        {
            if (topic.Length == 0)
            {
                NewErrorText.Text = "请填写名称 / 课题。";
                NewError.Visibility = Visibility.Visible;
                return;
            }
        }
        else if (topic.Length == 0 || subject.Length == 0 || grade.Length == 0)
        {
            NewErrorText.Text = "请完整填写课题名称、学科和学段/年级。";
            NewError.Visibility = Visibility.Visible;
            return;
        }
        var duration = string.IsNullOrWhiteSpace(NewDurationBox.Text) ? "45 分钟" : NewDurationBox.Text.Trim();
        if (editingMeta && current != null)
        {
            current.Topic = topic;
            current.Title = topic;
            current.Subject = subject;
            current.Grade = grade;
            current.Duration = duration;
            current.LearnerNote = NewLearnerBox.Text.Trim();
            if (current.ExerciseScope.Length == 0) current.ExerciseScope = topic;
            current.Touch();
            SaveStore();
            RefreshProjectRows();
            ShowProjectPanel();
            RenderProject();
            SetStatus("项目信息已更新并保存在本机。");
            return;
        }

        var created = new TeachingProject
        {
            Title = topic, Topic = topic, Subject = subject, Grade = grade, Duration = duration,
            LearnerNote = NewLearnerBox.Text.Trim(), ExerciseScope = topic,
            GeneratorKind = standaloneStage,
        };
        if (StudentReview) created.ReviewNotes = StudentReviewNotes;
        created.Touch();
        projects.Insert(0, created);
        current = created;
        ResetContextForProject();
        store?.Save(projects);
        BindProjects(created.Id);
        ShowProjectPanel();
        if (IsStandalone)
        {
            selectedStage = standaloneStage;
            RenderProject();
            SetStatus(standaloneStage == "exercise"
                ? "练习任务已创建。填写命题参数后点击「生成练习卷」。"
                : StudentReview
                    ? "点评任务已创建。粘贴题目与你的作答（或上传作业照片）后点击「开始作业点评」。"
                    : "批改任务已创建。粘贴原题与学生作答（或上传作业照片）后点击「开始批改点评」。");
            return;
        }
        SelectStage("design", notify: true);
        SetStatus("项目已创建。请填写教案参数并生成教学设计；确认教案后会自动带入练习生成。");
    }

    private async void DeleteProjectClick(object sender, RoutedEventArgs e)
    {
        if (current == null || backend == null) return;
        if (projectDeletePending) return;
        if (HasPendingOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
        {
            SetStatus("当前成果草稿有未保存的修改，请先保存成功后再删除项目。", true);
            return;
        }
        if (runningStage != null || outcomeBusy || outcomeAdaptPending || outcomeClassifyPending || outcomeCompanionPending)
        {
            SetStatus("请等待当前生成或成果操作完成、先停止对应任务，再删除项目。", true);
            return;
        }
        var target = current;
        var noun = RecordNoun;
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"确定将{noun}「{target.DisplayTitle}」移到回收站吗？\n原项目表单、对应成果、草稿与适配工作稿会一起移入回收站，之后可在回收站恢复；到期后自动彻底删除。仅收藏的快捷入口在项目移入期间失效，独立归档、学习记忆与摘录不受影响；左侧会话历史不会删除。",
            "移到回收站", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        var worker = backend;
        var localStore = store;
        var localProjects = projects;
        if (localStore == null || localProjects == null) return;
        var projectFile = CurrentDesktopProjectFile;
        projectDeletePending = true;
        try
        {
            CloseOutcomeNow();
            var removedFavorites = 0; var preservedArchives = 0;
            var trashId = "";
            try
            {
                var round2Projects = await worker.Round2Request(HttpMethod.Get, "round2/teaching/projects", null, CancellationToken.None);
                var rid = CurrentRound2ProjectId(round2Projects, target.Id);
                // 没有后端成果的纯本机表单也进入同一回收站，由桌面快照负责恢复；绝不直接永久删。
                var projectRef = rid.Length > 0 ? rid : target.Id;
                var moveBody = new Dictionary<string, object?>
                {
                    ["title"] = target.DisplayTitle,
                    ["desktopProject"] = new Dictionary<string, object?>
                    {
                        ["kind"] = "desktop-project-v1",
                        ["file"] = projectFile,
                        ["project"] = System.Text.Json.JsonSerializer.SerializeToElement(target),
                    },
                };
                var moved = await worker.Round2Request(HttpMethod.Post,
                    "round2/outcomes/projects/" + Uri.EscapeDataString(projectRef) + "/trash", moveBody, CancellationToken.None);
                trashId = Str(moved, "trashId");
                if (trashId.Length == 0) throw new ServiceError("回收站未返回条目编号，原项目未改动，请重试。");
                int.TryParse(Str(moved, "removedFavorites"), out removedFavorites);
                int.TryParse(Str(moved, "preservedArchives"), out preservedArchives);
            }
            catch (Exception ex) when (ex is ServiceError or HttpRequestException or TaskCanceledException)
            {
                if (ReferenceEquals(backend, worker))
                    SetStatus("删除未完成：" + ex.Message + "；原项目与已有成果仍保留，可稍后重试。", true);
                return;
            }
            // 后端快照已加密入站后，再原子换写本机项目清单；切换当前项目或关闭页面不取消这一步。
            var index = localProjects.IndexOf(target);
            if (index >= 0) localProjects.RemoveAt(index);
            try { localStore.Save(localProjects); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (index >= 0) localProjects.Insert(Math.Min(index, localProjects.Count), target);
                var rollbackOk = false;
                var rollbackError = "";
                try
                {
                    await worker.Round2Request(HttpMethod.Post,
                        "round2/trash/" + Uri.EscapeDataString(trashId) + "/restore", null, CancellationToken.None);
                    rollbackOk = true;
                }
                catch (Exception rex) when (rex is ServiceError or HttpRequestException or TaskCanceledException)
                {
                    rollbackError = rex.Message;
                }
                if (ReferenceEquals(backend, worker))
                {
                    SetStatus(rollbackOk
                        ? "删除未完成：写入本地项目文件失败：" + ex.Message + "；已撤回回收站移入，原项目与对应成果仍保留，可稍后重试。"
                        : "删除未完成：写入本地项目文件失败：" + ex.Message + "；对应成果暂存于回收站，但自动撤回未完成：" + rollbackError +
                          "。请在回收站核对并恢复后再试，不要重复新建。", true);
                }
                return;
            }
            if (!ReferenceEquals(projects, localProjects) || !ReferenceEquals(store, localStore) ||
                !ReferenceEquals(backend, worker) || !opened) return;
            var cleanupNote = $" 对应成果已一并移入；仅收藏的快捷入口失效 {removedFavorites} 条，独立归档保留 {preservedArchives} 条。";
            if (!ReferenceEquals(current, target))
            {
                BindProjects(current?.Id);
                SetStatus($"已将原{noun}「{target.DisplayTitle}」移到回收站，当前查看的项目未受影响。" + cleanupNote);
                return;
            }
            reviewFiles.Clear();
            current = projects.FirstOrDefault();
            ResetContextForProject();
            BindProjects(current?.Id);
            if (current != null)
            {
                ShowProjectPanel();
                RenderProject();
                SetStatus($"已将原{noun}「{target.DisplayTitle}」移到回收站，切换到下一条。" + cleanupNote);
            }
            else
            {
                ShowWelcome();
                SetStatus($"已将原{noun}「{target.DisplayTitle}」移到回收站，工作台已无其他记录。" + cleanupNote);
            }
        }
        finally { projectDeletePending = false; }
    }

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (store == null) return;
        if (HasPendingOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
        {
            SetStatus("成果草稿有未保存的修改，请先回到「成果与版本」保存成功后再刷新列表。", true);
            return;
        }
        SaveStore(quiet: true);
        var selectedId = current?.Id;
        projects = store.Load();
        current = selectedId == null ? projects.FirstOrDefault() : projects.FirstOrDefault(p => p.Id == selectedId) ?? projects.FirstOrDefault();
        ResetContextForProject();
        BindProjects(current?.Id);
        if (current != null)
        {
            ShowProjectPanel();
            RenderProject();
            SetStatus(IsStandalone ? "已从本机重新读取记录。" : "已从本机重新读取教学项目。");
        }
        else
        {
            ShowWelcome();
            SetStatus(IsStandalone ? "还没有记录。" : "还没有教学项目。");
        }
    }

    private void ProjectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingProjects || ProjectList.SelectedItem is not TeachingProject next) return;
        if (ReferenceEquals(current, next)) return;
        if (HasPendingOutcomeDraft && outcomeOverlay?.Visibility == Visibility.Visible)
        {
            bindingProjects = true;
            try { ProjectList.SelectedItem = current; }
            finally { bindingProjects = false; }
            SetStatus("成果草稿有未保存的修改，请先回到「成果与版本」保存成功后再切换课题。", true);
            return;
        }
        SaveStore(quiet: true);
        current = next;
        ResetContextForProject();
        reviewFiles.Clear();
        if (!string.Equals(exerciseDeliveryProjectId, current.Id, StringComparison.Ordinal))
        {
            exerciseDelivery = null;
            exerciseDeliveryProjectId = "";
        }
        EnsureExerciseDeliveryLoaded();
        ShowProjectPanel();
        RenderProject();
        SetStatus(IsStandalone ? $"已打开「{current.DisplayTitle}」，内容自动保存在本机。" : $"已打开项目「{current.DisplayTitle}」，所有阶段自动保存在本机。");
    }

    private void StageClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) SelectStage(key, notify: true);
    }

    internal void SelectStage(string stageKey, bool notify)
    {
        stageKey = IsStandalone ? standaloneStage : NormalizeStage(stageKey);
        selectedStage = stageKey;
        SaveStore(quiet: true);
        if (ProjectPanel.Visibility != Visibility.Visible && current != null) ShowProjectPanel();
        EnsureExerciseDeliveryLoaded();
        RenderProject();
        if (notify) StageSelected?.Invoke(stageKey);
    }

    private void RenderProject()
    {
        if (current == null) return;
        RenderModelHeader();
        RenderProjectHeader();
        if (IsStandalone)
        {
            StageStrip.Visibility = Visibility.Collapsed;
            StageStrip.ItemsSource = null;
        }
        else
        {
            StageStrip.Visibility = Visibility.Visible;
            RenderStageStrip();
        }
        RenderStageHost();
    }

    private void RenderProjectHeader()
    {
        if (current == null) return;
        ProjectTitle.Text = current.DisplayTitle;
        ProjectMeta.Text = string.Join("　·　",
            new[] { current.MetaLine, current.LearnerNote.Length > 0 ? "学情：" + Shorten(current.LearnerNote, 36) : "" }
                .Where(s => s.Length > 0));
        ProjectStageText.Text = IsStandalone
            ? current.StateLabel(standaloneStage, runningStage == standaloneStage)
            : current.StageSummary;
    }

    private void RenderStageStrip()
    {
        if (current == null || IsStandalone)
        {
            StageStrip.ItemsSource = null;
            return;
        }
        var project = current;
        StageStrip.ItemsSource = new[]
        {
            new TeachingStageItem
            {
                Key = "design", Number = "01", Title = "备课设计",
                StateText = project.StateLabel("design", runningStage == "design"),
                Hint = "产出完整教案（目标、重难点、分段时间流程、评价），确认后供练习生成参考",
                Selected = selectedStage == "design", Busy = runningStage == "design",
            },
            new TeachingStageItem
            {
                Key = "exercise", Number = "02", Title = "练习生成",
                StateText = project.StateLabel("exercise", runningStage == "exercise"),
                Hint = "按教案/课题命制练习卷，自动交付 Word、Markdown 与试卷图片",
                Selected = selectedStage == "exercise", Busy = runningStage == "exercise",
            },
            new TeachingStageItem
            {
                Key = "review", Number = "03", Title = "作业点评",
                StateText = project.StateLabel("review", runningStage == "review"),
                Hint = "对照原题/练习批改学生作答，输出评分、错因分析与教学回补建议",
                Selected = selectedStage == "review", Busy = runningStage == "review",
            },
        };
    }

    // ---------------------------------------------------------------- stage host

    private void RenderStageHost()
    {
        StageHost.Children.Clear();
        livePreview = null;
        if (current == null)
        {
            RenderModelHeader();
            return;
        }
        RenderModelHeader();
        RenderProjectHeader();
        if (IsStandalone)
        {
            StageStrip.Visibility = Visibility.Collapsed;
            StageStrip.ItemsSource = null;
        }
        else RenderStageStrip();
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        FrameworkElement form = selectedStage switch
        {
            "exercise" => BuildExerciseForm(),
            "review" => BuildReviewForm(),
            _ => BuildDesignForm(),
        };
        Grid.SetRow(form, 0);
        root.Children.Add(form);

        var runningThis = runningStage == selectedStage;
        var error = StageError(current, selectedStage);
        var notices = new StackPanel();
        if (error.Length > 0)
            notices.Children.Add(Notice(error, Danger, PaleDanger));
        if (runningThis)
            notices.Children.Add(Notice($"正在使用「{selectedModel?.Name ?? selectedModel?.Id}」生成{StageTitle(selectedStage)}，完成后可确认或按意见修改…", Amber, PaleAmber));

        var draftText = runningThis && liveText.Length > 0 ? liveText : StageDraft(current, selectedStage);
        FrameworkElement preview;
        if (!string.IsNullOrWhiteSpace(draftText))
        {
            var view = new MarkdownView
            {
                Text = draftText, FontSize = 14, PlainMode = runningThis,
                Margin = new Thickness(14, 10, 10, 10),
            };
            var stageLabel = StageTitle(selectedStage);
            view.SelectionSnapshotChanged += snapshot => PreviewSelectionChanged?.Invoke(view, stageLabel, snapshot);
            view.Unloaded += (_, _) => PreviewSelectionChanged?.Invoke(view, stageLabel, null);
            preview = new Border
            {
                Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Child = view,
            };
            if (runningThis) livePreview = view;
        }
        else
        {
            var emptyHint = selectedStage switch
            {
                "design" => "填写上方教案参数后点击「生成教学设计」；也可以点「导入备课讨论」把讨论结论作为参考材料。",
                "exercise" => !IsStandalone && current.DesignDraft.Length > 0
                    ? "当前项目已有教学设计，将默认参考该教案命题。点击「生成练习卷」开始。"
                    : "填写上方命题参数后点击「生成练习卷」开始；生成后会自动产出可打印的 Word、Markdown 与图片文件。",
                _ => StudentReview
                    ? "粘贴题目与你的作答（或直接上传作业照片），点击「开始作业点评」。"
                    : "粘贴原题与学生作答（或直接上传作业照片），点击「开始批改点评」。",
            };
            preview = new Border
            {
                Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = new TextBlock
                {
                    Text = emptyHint, FontSize = 13.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(24),
                },
            };
        }
        if (notices.Children.Count > 0)
        {
            var wrap = new Grid();
            wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            wrap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(notices, 0);
            Grid.SetRow(preview, 1);
            wrap.Children.Add(notices);
            wrap.Children.Add(preview);
            Grid.SetRow(wrap, 1);
            root.Children.Add(wrap);
        }
        else
        {
            Grid.SetRow(preview, 1);
            root.Children.Add(preview);
        }

        var footer = BuildFooter(selectedStage);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        StageHost.Children.Add(root);
    }

    private void UpdateLivePreview(string text)
    {
        if (livePreview == null) return;
        livePreview.Text = text;
        livePreview.PlainMode = true;
    }

    // ---------------------------------------------------------------- design form

    private FrameworkElement BuildDesignForm()
    {
        var p = current!;
        var card = FormCard();
        var panel = new StackPanel();
        panel.Children.Add(CardHeader("教案参数（产出结构化成稿，非开放式闲聊）",
            ("导入备课讨论", ImportDiscussionClick, "TeachingImportDiscussion", !IsBusy && HasModel),
            ("导入参考文件…", ImportRefFileClick, "TeachingImportRef", !IsBusy)));

        panel.Children.Add(FieldLabel("课时与课型（如：45 分钟 · 新授课）"));
        panel.Children.Add(InputBox(p.DesignDuration.Length > 0 ? p.DesignDuration : p.Duration + " · " + p.DesignLessonType, false, 30,
            v => p.DesignDuration = v, "课时与课型", "TeachingDesignDuration"));
        var row1 = new TwoColRow(54);
        row1.AddLeft("教学目标与重难点（可选，留空自动拟定）",
            InputBox(p.DesignGoal, true, 46, v => p.DesignGoal = v, "教学目标与重难点", "TeachingDesignGoal"));
        row1.AddRight("活动偏好（如：生活情境导入、小组探究）",
            InputBox(p.DesignActivity, true, 46, v => p.DesignActivity = v, "活动偏好", "TeachingDesignActivity"));
        row1.SetCompact(compactLayout);
        panel.Children.Add((Grid)row1);
        panel.Children.Add(FieldLabel("参考材料 / 已导入的备课讨论纪要（可选）"));
        panel.Children.Add(InputBox(p.DesignRef, true, 46, v => p.DesignRef = v, "参考材料", "TeachingDesignRef"));
        card.Child = panel;
        return card;
    }

    // ---------------------------------------------------------------- exercise form

    private FrameworkElement BuildExerciseForm()
    {
        var p = current!;
        var card = FormCard();
        var panel = new StackPanel();
        if (IsStandalone)
        {
            panel.Children.Add(CardHeader("命题参数（独立生成，自动产出 Word / Markdown / 试卷图片）"));
        }
        else
        {
            panel.Children.Add(CardHeader("命题参数（自动产出 Word / Markdown / 试卷图片）",
                ("查看关联教案", (_, _) => SelectStage("design", true), "TeachingViewDesign", true),
                (p.ExerciseUseDesign ? "取消参考教案" : "参考本项目教案", (_, _) => ToggleUseDesign(), "TeachingToggleUseDesign", true)));
        }

        if (!IsStandalone && p.ExerciseWeakRef.Trim().Length > 0)
        {
            var strip = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
            var clear = ActionButton("移除薄弱点参考", false, (_, _) =>
            {
                p.ExerciseWeakRef = "";
                SaveStore(quiet: true);
                RenderStageHost();
            }, "TeachingClearWeakRef");
            clear.FontSize = 11;
            clear.VerticalAlignment = VerticalAlignment.Center;
            clear.Padding = new Thickness(8, 3, 8, 3);
            DockPanel.SetDock(clear, Dock.Right);
            strip.Children.Add(clear);
            var banner = Notice("已带入作业点评薄弱点：" + Shorten(p.ExerciseWeakRef, 56), Teal, PaleTeal);
            banner.Margin = new Thickness(0, 0, 6, 0);
            strip.Children.Add(banner);
            panel.Children.Add(strip);
        }

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scopeField = ColumnField(0, "练习范围 / 知识点（留空覆盖课题）",
            InputBox(p.ExerciseScope, false, 46, v => p.ExerciseScope = v, "练习范围", "TeachingExerciseScope"));
        var formatField = ColumnField(2, "题型与数量",
            InputBox(p.ExerciseFormat, false, 46, v => p.ExerciseFormat = v, "题型与数量", "TeachingExerciseFormat"));
        var difficultyField = ColumnField(4, "难度与易错点要求",
            InputBox(p.ExerciseDifficulty, false, 46, v => p.ExerciseDifficulty = v, "难度要求", "TeachingExerciseDifficulty"));
        row.Children.Add(scopeField);
        row.Children.Add(formatField);
        row.Children.Add(difficultyField);
        if (compactLayout)
        {
            row.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            row.ColumnDefinitions[1].Width = new GridLength(0);
            row.ColumnDefinitions[2].Width = new GridLength(0);
            row.ColumnDefinitions[3].Width = new GridLength(0);
            row.ColumnDefinitions[4].Width = new GridLength(0);
            var fields = new[] { scopeField, formatField, difficultyField };
            for (var fi = 0; fi < fields.Length; fi++)
            {
                Grid.SetRow(fields[fi], fi);
                Grid.SetColumn(fields[fi], 0);
                Grid.SetColumnSpan(fields[fi], 5);
                fields[fi].Margin = fi == 0 ? new Thickness(0) : new Thickness(0, 8, 0, 0);
            }
        }
        panel.Children.Add(row);

        if (IsStandalone)
        {
            panel.Children.Add(FieldLabel("参考材料 / 教案要点（可选，作为命题依据；独立于备课设计项目）"));
            panel.Children.Add(InputBox(p.DesignRef, true, 46, v => p.DesignRef = v, "参考材料", "TeachingExerciseRef"));
            panel.Children.Add(Label("独立生成：不读取备课设计项目；生成后自动交付 Word / Markdown / 试卷图片，并在右侧预览打开。",
                11.5, foreground: Muted, wrap: true).WithMargin(0, 5, 0, 0));
        }
        else
        {
            var linkNote = !p.ExerciseUseDesign
                ? "联动状态：本次不参考教案（已取消关联），仅按上方练习范围与题型命制。"
                : p.DesignDraft.Trim().Length > 0
                    ? "联动状态：" + (p.DesignConfirmed ? "已关联已确认的教案" : "已关联当前教案草稿（尚未确认）") +
                      "；第 3 步「带入本项目练习」可一键把练习填入批改原题。"
                    : "联动状态：本项目还没有教案草稿，可先按课题命题或回「备课设计」生成。";
            panel.Children.Add(Label(linkNote, 11.5, foreground: Muted, wrap: true).WithMargin(0, 5, 0, 0));
        }
        card.Child = panel;
        return card;
    }

    private void ToggleUseDesign()
    {
        if (current == null) return;
        current.ExerciseUseDesign = !current.ExerciseUseDesign;
        SaveStore(quiet: true);
        RenderStageHost();
    }

    // ---------------------------------------------------------------- review form

    private FrameworkElement BuildReviewForm()
    {
        var p = current!;
        var card = FormCard();
        var panel = new StackPanel();
        if (IsStandalone)
            panel.Children.Add(CardHeader(StudentReview ? "我的作业（题目 + 我的作答 → 得分与错因报告）" : "批改输入（原题 + 学生作答 → 评分与错因报告）",
                (StudentReview ? "上传作业照片/文件…" : "上传作业图片/文件…", ReviewUploadClick, "TeachingUploadReview", !IsBusy && CanUploadAttachments(out _))));
        else
            panel.Children.Add(CardHeader("批改输入（原题 + 学生作答 → 评分与错因报告）",
                ("带入本项目练习", BringExerciseToReview, "TeachingBringExercise", true),
                ("上传作业图片/文件…", ReviewUploadClick, "TeachingUploadReview", !IsBusy && CanUploadAttachments(out _))));

        var row1 = new TwoColRow(64);
        row1.AddLeft(StudentReview ? "题目与参考答案（可编辑）" : "原题与参考答案（可编辑）",
            InputBox(p.ReviewQuestion, true, 58, v => p.ReviewQuestion = v, StudentReview ? "题目与参考答案" : "原题与参考答案", "TeachingReviewQuestion"));
        row1.AddRight(StudentReview ? "点评要求" : "批改要求",
            InputBox(p.ReviewNotes, true, 58, v => p.ReviewNotes = v, StudentReview ? "点评要求" : "批改要求", "TeachingReviewNotes"));
        row1.SetCompact(compactLayout);
        panel.Children.Add((Grid)row1);

        panel.Children.Add(FieldLabel(StudentReview ? "我的作答（可粘贴文字，也可只上传作业照片）" : "学生作答（可粘贴文字，也可只上传作业照片）"));
        panel.Children.Add(InputBox(p.StudentWork, true, 50, v => p.StudentWork = v, StudentReview ? "我的作答" : "学生作答", "TeachingStudentWork"));

        if (reviewFiles.Count > 0)
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            for (var i = 0; i < reviewFiles.Count; i++)
            {
                var index = i;
                var chip = new Border
                {
                    Background = PaleTeal, CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 3, 4, 3),
                    Margin = new Thickness(0, 0, 6, 2),
                    Child = new StackPanel { Orientation = Orientation.Horizontal },
                };
                var stack = (StackPanel)chip.Child;
                stack.Children.Add(Label(reviewFiles[i].ShortName, 11, foreground: Teal).WithMargin(0, 0, 4, 0));
                var remove = new Button
                {
                    Content = "×", FontSize = 11, Padding = new Thickness(3, 0, 3, 0),
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Teal,
                    Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "移除 " + reviewFiles[i].Name,
                };
                AutomationProperties.SetName(remove, "移除附件 " + reviewFiles[i].Name);
                remove.Click += (_, _) =>
                {
                    if (index < reviewFiles.Count) reviewFiles.RemoveAt(index);
                    RenderStageHost();
                };
                stack.Children.Add(remove);
                chips.Children.Add(chip);
            }
            panel.Children.Add(chips);
        }
        card.Child = panel;
        return card;
    }

    private bool CanUploadAttachments(out string reason)
    {
        var avail = new ApiMultimodalGateway().Availability(selectedModel, backend != null && backend.Username != null);
        reason = avail.ImageReason.Length > 0 ? avail.ImageReason : avail.FileReason;
        return avail.Images || avail.Files;
    }

    private void BringExerciseToReview(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        if (current.ExerciseDraft.Trim().Length == 0)
        {
            SetStatus("本项目还没有练习卷草稿，请先在「练习生成」产出练习，或手动粘贴原题。", true);
            return;
        }
        current.ReviewQuestion = current.ExerciseDraft.Trim();
        SaveStore(quiet: true);
        RenderStageHost();
        SetStatus("已把本项目的练习卷填入「原题与参考答案」，可直接粘贴学生作答进行批改。");
    }

    private async void ReviewUploadClick(object sender, RoutedEventArgs e)
    {
        if (!CanUploadAttachments(out var reason))
        {
            MessageBox.Show(Window.GetWindow(this), reason.Length > 0 ? reason : "当前模型不支持图片/文件输入。",
                "多模态附件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "选择学生作业图片或文件", Multiselect = true,
            Filter = "作业图片/文档|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.txt;*.md;*.pdf|图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif|文本文件|*.txt;*.md",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var added = 0;
        foreach (var file in dialog.FileNames)
        {
            if (reviewFiles.Count >= 4) break;
            try
            {
                var bytes = await File.ReadAllBytesAsync(file, token);
                if (bytes.Length > 6 * 1024 * 1024)
                {
                    SetStatus($"文件「{Path.GetFileName(file)}」超过 6 MB，未添加。", true);
                    continue;
                }
                reviewFiles.Add(new ReviewFileChip(Path.GetFileName(file), bytes));
                added++;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                SetStatus("读取文件失败：" + ex.Message, true);
            }
        }
        RenderStageHost();
        if (added > 0) SetStatus($"已添加 {added} 个附件，点击「开始批改点评」时随批改一并上传给模型。");
    }

    private void ImportRefFileClick(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择参考材料文本", Filter = "文本 / Markdown|*.txt;*.md|所有文件|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var text = File.ReadAllText(dialog.FileName);
            AppendDesignRef(current, $"【参考文件：{Path.GetFileName(dialog.FileName)}】\n{text}");
            SaveStore(quiet: true);
            RenderStageHost();
            SetStatus("已把参考文件内容追加到「参考材料」。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("读取参考文件失败：" + ex.Message, true);
        }
    }

    private static void AppendDesignRef(TeachingProject p, string addition)
    {
        var combined = p.DesignRef.Trim().Length > 0 ? p.DesignRef.Trim() + "\n\n" + addition.Trim() : addition.Trim();
        p.DesignRef = combined.Length > 12000 ? combined[^12000..] : combined;
    }

    private async void ImportDiscussionClick(object sender, RoutedEventArgs e)
    {
        var service = backend;
        var project = current;
        if (service == null || project == null || IsBusy) return;
        var ct = token;
        SetStatus("正在从备课讨论会话中查找最近一条讨论结论…");
        try
        {
            var api = new StudioApi(service);
            var sessions = await api.ListSessionsAsync(1, 12, null, ct);
            foreach (var session in sessions.Items)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(project, current)) return;
                var turns = await api.GetTurnsAsync(session.Id, 1, 50, ct);
                var hit = turns.Items.LastOrDefault(t => t.Action == "discussion" && t.State == "completed" &&
                    t.AssistantMessage != null && !string.IsNullOrWhiteSpace(t.AssistantMessage.Content));
                if (hit?.AssistantMessage == null) continue;
                var source = $"【来自备课讨论「{session.DisplayTitle}」第 {hit.Ordinal} 轮】\n提问：{hit.UserMessage?.Content}\n讨论结论：\n{hit.AssistantMessage.Content}";
                AppendDesignRef(project, source);
                SaveStore(quiet: true);
                if (ReferenceEquals(project, current) && selectedStage == "design") RenderStageHost();
                SetStatus($"已导入备课讨论「{session.DisplayTitle}」的最新结论作为设计参考。");
                return;
            }
            if (!ct.IsCancellationRequested)
                SetStatus("近期备课讨论中还没有完成的讨论结果；可先在「备课讨论」交流，或直接点「导入参考文件」。", true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                SetStatus(ex is ServiceError ? ex.Message : "读取备课讨论历史失败，可直接粘贴参考材料。", true);
        }
    }

    // ---------------------------------------------------------------- footer & stage actions

    private FrameworkElement BuildFooter(string stageKey)
    {
        var p = current!;
        var box = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var draft = StageDraft(p, stageKey);
        var busyHere = runningStage != null;
        var isRunningThis = runningStage == stageKey;

        if (isRunningThis)
        {
            var stopRow = new WrapPanel { Orientation = Orientation.Horizontal };
            stopRow.Children.Add(ActionButton("停止本次生成", false, StopRunningClick, "TeachingStop"));
            stopRow.Children.Add(Label("正在生成中，表单可继续编辑；离开页面会自动保存当前内容。", 11.5, foreground: Muted, wrap: true).WithMargin(0, 0, 0, 0).Center());
            box.Children.Add(stopRow);
            return box;
        }

        if (draft.Length > 0)
        {
            box.Children.Add(Label("修改意见（可选；留空点击「重改」时按当前参数整体优化）", 12, FontWeights.SemiBold));
            box.Children.Add(InputBox(StageFeedback(p, stageKey), true, 42, v => SetStageFeedback(p, stageKey, v),
                "修改意见", "TeachingFeedback"));

            if (stageKey == "exercise")
            {
                var deliveryRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
                if (exerciseDelivery != null && exerciseDeliveryProjectId == p.Id &&
                    (exerciseDelivery.Files.Count > 0 || exerciseDelivery.Error != null))
                {
                    foreach (var group in exerciseDelivery.Files.GroupBy(f => f.Format).Take(3))
                    {
                        var captured = group.First();
                        var count = group.Count();
                        var openLabel = captured.Format switch
                        {
                            "png" => count > 1 ? $"试卷图片（{count} 页）" : "试卷图片",
                            "docx" => "打开 Word",
                            _ => "打开 Markdown",
                        };
                        deliveryRow.Children.Add(ActionButton(openLabel, false, (_, _) =>
                        {
                            if (captured.Format == "png" && count > 1) RevealFolder(exerciseDelivery.Folder);
                            else OpenDelivery(captured);
                        }, "TeachingDelivery_" + captured.Format));
                    }
                    if (exerciseDelivery.Folder.Length > 0)
                        deliveryRow.Children.Add(ActionButton("打开交付文件夹", false, (_, _) => RevealFolder(exerciseDelivery.Folder), "TeachingDeliveryFolder"));
                }
                else
                {
                    deliveryRow.Children.Add(ActionButton(exerciseDeliveryBusy ? "正在生成试卷文件…" : "生成 Word / Markdown / 试卷图片",
                        false, async (_, _) => await BuildExerciseDeliveryAsync(p, Guid.NewGuid().ToString("N"), true), "TeachingBuildDelivery"));
                }
                box.Children.Add(deliveryRow);
            }

            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            if (stageKey == "design")
            {
                row.Children.Add(ActionButton(p.DesignConfirmed ? "已确认教案，去生成练习 →" : "确认教案，进入配套练习 →", true, (_, _) => ConfirmAndNext("design"), "TeachingDesignApprove"));
                row.Children.Add(ActionButton("按意见重改", false, async (_, _) => await RunStageAsync("design", true), "TeachingDesignRevise", !IsBusy && HasModel));
                row.Children.Add(ActionButton("导出教案 Word", false, (_, _) => ExportDocx("design"), "TeachingExportDesign", !IsBusy));
            }
            else if (stageKey == "exercise")
            {
                row.Children.Add(IsStandalone
                    ? ActionButton(p.ExerciseConfirmed ? "练习卷已确认 ✓" : "确认并保存练习卷", true, (_, _) => ConfirmStandalone("exercise"), "TeachingExerciseApprove")
                    : ActionButton(p.ExerciseConfirmed ? "已确认练习，去批改作业 →" : "确认练习，进入作业点评 →", true, (_, _) => ConfirmAndNext("exercise"), "TeachingExerciseApprove"));
                row.Children.Add(ActionButton("按意见重改", false, async (_, _) => await RunStageAsync("exercise", true), "TeachingExerciseRevise", !IsBusy && HasModel));
            }
            else
            {
                row.Children.Add(ActionButton(p.ReviewConfirmed
                    ? (StudentReview ? "点评已确认 ✓" : "点评报告已确认 ✓")
                    : (StudentReview ? "确认并保存点评" : "确认并保存点评报告"),
                    true, (_, _) => ConfirmReview(), "TeachingReviewApprove"));
                if (!IsStandalone)
                    row.Children.Add(ActionButton("据此出巩固练习 →", true, (_, _) => JumpToReinforcementExercise(), "TeachingReinforce", !IsBusy));
                row.Children.Add(ActionButton("按意见重改", false, async (_, _) => await RunStageAsync("review", true), "TeachingReviewRevise", !IsBusy && HasModel));
                row.Children.Add(ActionButton("导出点评 Word", false, (_, _) => ExportDocx("review"), "TeachingExportReview", !IsBusy));
            }
            row.Children.Add(ActionButton("复制全文", false, (_, _) => CopyText(draft), "TeachingCopy"));
            if (!IsStandalone && busyHere) row.Children.Add(Label("另一阶段正在生成中，请稍候。", 11.5, foreground: Muted).WithMargin(4, 0, 0, 0).Center());
            box.Children.Add(row);
            return box;
        }

        // No draft yet: single clear primary call-to-action + mode note.
        var startRow = new WrapPanel { Orientation = Orientation.Horizontal };
        var label = stageKey switch { "design" => "生成教学设计", "exercise" => "生成练习卷", _ => ReviewStartLabel };
        var id = stageKey switch { "design" => "TeachingStartDesign", "exercise" => "TeachingStartExercise", _ => "TeachingStartReview" };
        var start = ActionButton(label, true, async (_, _) => await RunStageAsync(stageKey, false), id, !IsBusy && HasModel);
        startRow.Children.Add(start);
        var hint = stageKey switch
        {
            "design" => p.DesignRef.Trim().Length > 0 ? "已附参考材料；生成后需确认再进入练习。" : "教案确认后将作为练习命题依据。",
            "exercise" => IsStandalone
                ? "独立命题：按上方命题参数直接生成完整练习卷，并自动交付文件。"
                : p.DesignDraft.Length > 0 ? "已关联本项目教案草稿。" : "尚未生成教案，将按课题直接命题。",
            _ => StudentReview ? "缺少作答时会提示补充，不会凭空点评。" : "缺少学生作答时会提示补充，不会凭空批改。",
        };
        startRow.Children.Add(Label(hint, 11.5, foreground: Muted, wrap: true).WithMargin(0, 0, 0, 0).Center());
        box.Children.Add(startRow);
        return box;
    }

    private static string ShortFormat(string format) => format == "docx" ? "Word" : format == "markdown" ? "Markdown" : format;

    private void ConfirmAndNext(string stageKey)
    {
        if (current == null) return;
        SaveStore(quiet: true);
        if (stageKey == "design")
        {
            if (current.DesignDraft.Trim().Length == 0) return;
            current.DesignConfirmed = true;
            if (current.ExerciseScope.Trim().Length == 0) current.ExerciseScope = current.Topic;
            SaveStore(quiet: true);
            RefreshProjectRows();
            SelectStage("exercise", notify: true);
            SetStatus("教案已确认，并自动作为练习生成页的命题参考。");
        }
        else
        {
            if (current.ExerciseDraft.Trim().Length == 0) return;
            current.ExerciseConfirmed = true;
            var autoFilled = current.ReviewQuestion.Trim().Length == 0;
            if (autoFilled) current.ReviewQuestion = current.ExerciseDraft.Trim();
            SaveStore(quiet: true);
            RefreshProjectRows();
            SelectStage("review", notify: true);
            SetStatus(autoFilled
                ? "练习已确认并进入作业点评；练习内容已自动填入「原题与参考答案」，请粘贴学生作答。"
                : "练习已确认并进入作业点评；「原题」保留了你的手动填写内容，可点「带入本项目练习」更新。");
        }
    }

    private void ConfirmStandalone(string stageKey)
    {
        if (current == null) return;
        var draft = StageDraft(current, stageKey);
        if (draft.Trim().Length == 0) return;
        SetStageConfirmed(current, stageKey, true);
        SaveStore(quiet: true);
        RefreshProjectRows();
        RenderProject();
        SetStatus(stageKey == "exercise"
            ? "练习卷已确认保存在本机；可打开交付文件、按意见重改或复制全文。"
            : "点评报告已确认保存在本机；可导出 Word 或复制全文。");
    }

    private void ConfirmReview()
    {
        if (current == null || current.ReviewDraft.Trim().Length == 0) return;
        current.ReviewConfirmed = true;
        SaveStore(quiet: true);
        RefreshProjectRows();
        RenderProject();
        SetStatus(StudentReview
            ? "点评已确认保存在本机；可导出 Word 或复制全文。"
            : IsStandalone
                ? "点评报告已确认保存在本机；可导出 Word 或复制全文。"
                : "点评报告已确认保存在本机；可导出 Word 或点击「据此出巩固练习」完成教学闭环。");
    }

    private void JumpToReinforcementExercise()
    {
        if (current == null || current.ReviewDraft.Trim().Length == 0) return;
        var review = current.ReviewDraft;
        var weakStart = review.LastIndexOf("四、", StringComparison.Ordinal);
        var section = weakStart >= 0 ? review[weakStart..] : review;
        var headingEnd = section.IndexOf('\n');
        var body = headingEnd >= 0 && headingEnd < 80 ? section[(headingEnd + 1)..] : section;
        body = body.TrimStart('#', '*', ' ', '\r', '\n');
        current.ExerciseWeakRef = TeachingProject.Clip(body, 1400);
        current.ExerciseFeedback = "请针对上述作业点评暴露的薄弱点，额外命制 3 道针对性巩固练习（附答案与解析）。";
        if (current.ExerciseScope.Trim().Length == 0) current.ExerciseScope = current.Topic + "（薄弱点巩固）";
        SaveStore(quiet: true);
        SelectStage("exercise", notify: true);
        SetStatus("已把作业点评暴露的薄弱点带入练习生成；确认题型与数量后点击「生成练习卷」或「按意见重改」。");
        PromptFocusFeedback();
    }

    private void PromptFocusFeedback()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var box = FindBoxByAutomationId(StageHost, "TeachingFeedback");
            box?.Focus();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private static TextBox? FindBoxByAutomationId(DependencyObject root, string id)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb && AutomationProperties.GetAutomationId(tb) == id) return tb;
            var found = FindBoxByAutomationId(child, id);
            if (found != null) return found;
        }
        return null;
    }

    private async void StopRunningClick(object sender, RoutedEventArgs e)
    {
        var service = backend;
        var jobId = runningJobId;
        jobCts?.Cancel();
        if (service != null && jobId is { Length: > 0 } && jobId != "starting")
        {
            try { await service.Cancel(jobId, CancellationToken.None); } catch { }
        }
    }

    private async Task RunStageAsync(string stageKey, bool revise)
    {
        var service = backend;
        var p = current;
        if (service == null || p == null || IsBusy || !HasModel) return;
        var ct = token;
        SaveStore(quiet: true);
        stageKey = NormalizeStage(stageKey);
        var hasAttachments = false;
        if (stageKey == "review")
        {
            if (p.StudentWork.Trim().Length == 0 && reviewFiles.Count == 0)
            {
                SetStatus(StudentReview
                    ? "请先粘贴你的作答文字，或点击「上传作业照片」添加作业照片后再点评。"
                    : "请先粘贴学生作答文字，或点击「上传作业图片」添加作业照片后再批改。", true);
                return;
            }
            hasAttachments = reviewFiles.Count > 0;
        }

        // 5A–5C：先把教师确认过的课题背景、班级/长期偏好与实际进度带入本次生成请求。
        // 有效课时/课题背景同时用于原始 prompt 与追加块（同一组有效值，不改任何持久字段），避免两份内容互相矛盾（m11578）。
        var contextBlock = "";
        if (!IsStandalone && !ct.IsCancellationRequested) contextBlock = await BuildContextPromptAsync(p, ct);
        var promptBudget = contextBlock.Length > 0 ? Math.Max(1500, 7800 - contextBlock.Length - 2) : 7800;
        var prompt = stageKey switch
        {
            "design" => p.BuildDesignPrompt(revise, IsStandalone ? null : contextEffectiveDurationMin, IsStandalone ? null : contextEffectiveBackground, promptBudget),
            "exercise" => p.BuildExercisePrompt(revise, IsStandalone ? p.DesignRef : p.DesignDraft, IsStandalone ? null : contextEffectiveBackground, promptBudget),
            _ => studentMode ? p.BuildStudentReviewPrompt(revise, hasAttachments) : p.BuildReviewPrompt(revise, hasAttachments),
        };
        if (contextBlock.Length > 0) prompt = prompt + "\n\n" + contextBlock;

        SetStageError(p, stageKey, "");
        runningStage = stageKey;
        runningJobId = "starting";
        liveText = "";
        jobCts?.Dispose();
        jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var jobToken = jobCts.Token;
        RenderProject();
        RecordProgress?.Invoke(stageKey, p.Id, "running", null);
        SetStatus($"正在提交{StageTitle(stageKey)}任务…");

        try
        {
            var attachmentIds = new List<string>();
            if (stageKey == "review" && reviewFiles.Count > 0)
            {
                foreach (var chip in reviewFiles.ToList())
                {
                    var uploaded = await service.UploadAttachment(chip.Name, chip.Data, jobToken);
                    attachmentIds.Add(uploaded.Id);
                }
                if (jobToken.IsCancellationRequested) return;
            }

            var job = await service.Submit(ModeCodeForStage(stageKey), prompt, ModelId, Effort, jobToken,
                history: null, workflow: false, confirmSend: false,
                attachments: attachmentIds.Count > 0 ? attachmentIds : null);
            if (jobToken.IsCancellationRequested) return;
            runningJobId = job.Id;
            if (!IsStandalone) ConsumeContextTaskSnapshot(p, stageKey);
            liveText = job.Answer ?? "";
            if (attachmentIds.Count > 0) reviewFiles.Clear();
            if (!ct.IsCancellationRequested) RenderStageHost();

            while (!jobToken.IsCancellationRequested)
            {
                await Task.Delay(450, jobToken);
                var snapshot = await service.Poll(job.Id, jobToken);
                if (jobToken.IsCancellationRequested || !ReferenceEquals(p, current)) return;
                if (!string.IsNullOrWhiteSpace(snapshot.Answer)) liveText = snapshot.Answer;

                if (snapshot.State == "completed")
                {
                    var finalText = string.IsNullOrWhiteSpace(snapshot.Answer) ? liveText : snapshot.Answer;
                    StoreDraft(p, stageKey, finalText.Trim());
                    SetStageConfirmed(p, stageKey, false);
                    SetStageFeedback(p, stageKey, "");
                    SetStageError(p, stageKey, "");
                    FinishRun();
                    SaveStore(quiet: true);
                    RefreshProjectRows();
                    if (!ct.IsCancellationRequested) RenderProject();
                    SetStatus(IsStandalone
                        ? $"{StageTitle(stageKey)}草稿已生成，请审阅内容并确认保存。"
                        : $"{StageTitle(stageKey)}草稿已生成，请审阅内容；确认后可自动进入下一阶段。");
                    RecordProgress?.Invoke(stageKey, p.Id, "completed", null);
                    RaiseTaskCompleted(p, stageKey, false);
                    if (stageKey == "exercise" && finalText.Trim().Length > 0)
                        _ = BuildExerciseDeliveryAsync(p, job.Id, false);
                    return;
                }
                if (snapshot.State is "failed" or "cancelled")
                {
                    if (!string.IsNullOrWhiteSpace(snapshot.Answer))
                        StoreDraft(p, stageKey, snapshot.Answer.Trim());
                    var message = snapshot.State == "cancelled" ? "本次生成已取消。" :
                        (string.IsNullOrWhiteSpace(snapshot.Error) ? "模型生成失败，请重试。" : snapshot.Error);
                    SetStageError(p, stageKey, message);
                    FinishRun();
                    SaveStore(quiet: true);
                    RefreshProjectRows();
                    if (!ct.IsCancellationRequested) RenderProject();
                    SetStatus(message, snapshot.State == "failed");
                    RecordProgress?.Invoke(stageKey, p.Id, snapshot.State, null);
                    RaiseTaskCompleted(p, stageKey, snapshot.State == "failed");
                    return;
                }

                // Throttled streaming preview; form TextBoxes are left untouched so typing keeps focus.
                if (Environment.TickCount64 - lastPreviewTick > 900 && livePreview != null)
                {
                    lastPreviewTick = Environment.TickCount64;
                    UpdateLivePreview(liveText);
                }
            }
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            // Stopped manually by the teacher (not closing the whole window).
            if (ct.IsCancellationRequested || !ReferenceEquals(p, current)) return;
            if (liveText.Trim().Length > 0) StoreDraft(p, stageKey, liveText.Trim());
            SetStageError(p, stageKey, "已手动停止本次生成，可修改参数后重新生成。");
            FinishRun();
            SaveStore(quiet: true);
            RefreshProjectRows();
            RenderProject();
            SetStatus("已停止本次生成。");
            RecordProgress?.Invoke(stageKey, p.Id, "cancelled", null);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(p, current)) return;
            if (liveText.Trim().Length > 0) StoreDraft(p, stageKey, liveText.Trim());
            var message = ex is ServiceError or HttpRequestException ? ex.Message : "提交失败：" + ex.Message;
            SetStageError(p, stageKey, message);
            FinishRun();
            SaveStore(quiet: true);
            RenderProject();
            SetStatus(message, true);
            RecordProgress?.Invoke(stageKey, p.Id, "failed", null);
            RaiseTaskCompleted(p, stageKey, true);
        }
    }

    private void RaiseTaskCompleted(TeachingProject p, string stageKey, bool isError)
    {
        var title = $"{StageTitle(stageKey)}{(isError ? "未完成" : "已完成")}";
        TaskCompleted?.Invoke(BackgroundSource, title, isError, p.Id, stageKey);
        BackgroundChanged?.Invoke();
    }

    /// <summary>Requests cancellation of the running job (tray "stop tasks and exit").</summary>
    internal Task CancelBackground()
    {
        var service = backend;
        var jobId = runningJobId;
        jobCts?.Cancel();
        if (service != null && jobId is { Length: > 0 } && jobId != "starting")
        {
            try { return service.Cancel(jobId, CancellationToken.None); } catch { }
        }
        return Task.CompletedTask;
    }

    private void FinishRun()
    {
        runningJobId = null;
        runningStage = null;
        liveText = "";
        livePreview = null;
        jobCts?.Dispose();
        jobCts = null;
    }

    // ---------------------------------------------------------------- local export & delivery

    private void ExportDocx(string stageKey)
    {
        if (current == null || backend == null) return;
        var draft = StageDraft(current, stageKey);
        if (draft.Trim().Length == 0) return;
        var isDesign = stageKey == "design";
        var brand = isDesign ? "FinEdu · 备课设计" : "FinEdu · 作业点评";
        var defaultName = TeachingProject.SafeFileName(current.DisplayTitle + (isDesign ? "_教学设计" : "_作业点评报告")) + ".docx";
        var dialog = new SaveFileDialog
        {
            Title = isDesign ? "导出教案 Word" : StudentReview ? "导出点评 Word" : "导出点评报告 Word",
            FileName = defaultName, Filter = "Word 文档|*.docx", DefaultExt = ".docx", AddExtension = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var bytes = WorksheetDocx.BuildDoc(brand, defaultName[..^5].Replace('_', ' '), draft);
            File.WriteAllBytes(dialog.FileName, bytes);
            SetStatus("已导出 Word：" + dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("导出失败（文件可能正被其他程序打开）：" + ex.Message, true);
        }
    }

    private async Task BuildExerciseDeliveryAsync(TeachingProject p, string jobId, bool manual)
    {
        var service = backend;
        if (service == null || exerciseDeliveryBusy) return;
        var ct = token;
        exerciseDeliveryBusy = true;
        if (manual) SetStatus("正在本地排版并生成 Word、Markdown 和试卷图片…");
        if (ReferenceEquals(p, current) && selectedStage == "exercise") RenderStageHost();
        try
        {
            var pkg = await DeliveryBuilder.BuildAsync(p.DeliveryTitle, p.ExerciseDraft, jobId, service.AccountRoot, ct);
            if (ct.IsCancellationRequested) return;
            p.ExerciseDeliveryFolder = pkg.Folder;
            exerciseDelivery = pkg;
            exerciseDeliveryProjectId = p.Id;
            SaveStore(quiet: true);
            if (pkg.Files.Count > 0) DeliveryReady?.Invoke(pkg);
            RecordProgress?.Invoke("exercise", p.Id, pkg.Files.Count > 0 ? "delivered" : "delivery-failed", pkg);
            if (manual) SetStatus("试卷文件已生成：" + (string.IsNullOrWhiteSpace(pkg.Error) ? pkg.Folder : pkg.Error), pkg.Error != null);
            if (ReferenceEquals(p, current) && selectedStage == "exercise" && !IsBusy)
                RenderStageHost();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && manual) SetStatus("试卷文件生成失败：" + ex.Message, true);
        }
        finally { exerciseDeliveryBusy = false; }
    }

    private void EnsureExerciseDeliveryLoaded()
    {
        if (selectedStage != "exercise" || current == null) return;
        if (string.Equals(exerciseDeliveryProjectId, current.Id, StringComparison.Ordinal) && exerciseDelivery != null) return;
        exerciseDelivery = null;
        exerciseDeliveryProjectId = current.Id;
        exerciseDelivery = LoadDeliveryPackage(current.ExerciseDeliveryFolder);
    }

    /// <summary>Rebuilds the delivered worksheet package (Markdown / Word / page images) from a folder.</summary>
    internal static DeliveryPackage? LoadDeliveryPackage(string folder)
    {
        if (folder.Length == 0 || !Directory.Exists(folder)) return null;
        try
        {
            var files = new List<DeliveryFile>();
            foreach (var format in new[] { "markdown", "docx" })
            {
                var ext = format == "markdown" ? "*.md" : "*.docx";
                var path = Directory.GetFiles(folder, ext).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (path == null) continue;
                files.Add(new DeliveryFile
                {
                    Format = format, Label = format == "markdown" ? "Markdown 文档" : "Word 文档",
                    Path = path, FileName = Path.GetFileName(path), Detail = "",
                    OpenName = "打开 " + Path.GetFileName(path), AutomationId = "DeliveryOpen_" + format,
                    Glyph = "\uE8A5", InApp = format == "markdown",
                });
            }
            var pngs = Directory.GetFiles(folder, "*.png").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < pngs.Count; i++)
            {
                files.Add(new DeliveryFile
                {
                    Format = "png", Label = $"图片 第 {i + 1} 页", Path = pngs[i], FileName = Path.GetFileName(pngs[i]),
                    Detail = "", OpenName = Path.GetFileName(pngs[i]), AutomationId = $"DeliveryOpen_png_{i + 1}",
                    Glyph = "\uEB9F", InApp = false,
                });
            }
            return files.Count > 0 ? new DeliveryPackage { Files = files, Folder = folder } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void OpenDelivery(DeliveryFile file)
    {
        try
        {
            if (file.InApp)
            {
                var win = new DocumentWindow(file.Path);
                var owner = Window.GetWindow(this);
                if (owner != null) win.Owner = owner;
                win.ShowDialog();
            }
            else DeliveryOpen.External(file.Path);
        }
        catch (Exception ex)
        {
            SetStatus("打开文件失败：" + ex.Message, true);
        }
    }

    private void RevealFolder(string folder)
    {
        try { DeliveryOpen.Reveal(folder); }
        catch (Exception ex) { SetStatus("打开文件夹失败：" + ex.Message, true); }
    }

    private void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            SetStatus("已复制全文到剪贴板。");
        }
        catch (Exception)
        {
            SetStatus("剪贴板暂时被占用，请稍后再试。", true);
        }
    }

    // ---------------------------------------------------------------- stage field helpers

    private static string StageDraft(TeachingProject p, string key) => NormalizeStage(key) switch
    {
        "exercise" => p.ExerciseDraft,
        "review" => p.ReviewDraft,
        _ => p.DesignDraft,
    };

    private static void StoreDraft(TeachingProject p, string key, string value)
    {
        switch (NormalizeStage(key))
        {
            case "exercise": p.ExerciseDraft = value; break;
            case "review": p.ReviewDraft = value; break;
            default: p.DesignDraft = value; break;
        }
    }

    private static string StageError(TeachingProject p, string key) => NormalizeStage(key) switch
    {
        "exercise" => p.ExerciseError,
        "review" => p.ReviewError,
        _ => p.DesignError,
    };

    private static void SetStageError(TeachingProject p, string key, string value)
    {
        switch (NormalizeStage(key))
        {
            case "exercise": p.ExerciseError = value; break;
            case "review": p.ReviewError = value; break;
            default: p.DesignError = value; break;
        }
    }

    private static void SetStageConfirmed(TeachingProject p, string key, bool value)
    {
        switch (NormalizeStage(key))
        {
            case "exercise": p.ExerciseConfirmed = value; break;
            case "review": p.ReviewConfirmed = value; break;
            default: p.DesignConfirmed = value; break;
        }
    }

    private static string StageFeedback(TeachingProject p, string key) => NormalizeStage(key) switch
    {
        "exercise" => p.ExerciseFeedback,
        "review" => p.ReviewFeedback,
        _ => p.DesignFeedback,
    };

    private static void SetStageFeedback(TeachingProject p, string key, string value)
    {
        switch (NormalizeStage(key))
        {
            case "exercise": p.ExerciseFeedback = value; break;
            case "review": p.ReviewFeedback = value; break;
            default: p.DesignFeedback = value; break;
        }
    }

    private static string Shorten(string text, int max)
    {
        var clean = text.ReplaceLineEndings(" ").Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    private static TextBlock Label(string text, double size = 13, FontWeight? weight = null, Brush? foreground = null, bool wrap = false) =>
        new()
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal,
            Foreground = foreground ?? Ink, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };

    private static TextBlock FieldLabel(string text) => Label(text, 11.5, FontWeights.SemiBold, Muted).WithMargin(0, 5, 0, 3);

    private static Border FormCard() => new()
    {
        Background = Freeze(247, 250, 250), BorderBrush = Line, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 0, 0, 8),
    };

    private static Border Notice(string text, Brush? foreground = null, Brush? background = null) => new()
    {
        Background = background ?? PaleTeal, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6),
        Margin = new Thickness(0, 0, 0, 6),
        Child = new TextBlock
        {
            Text = text, Foreground = foreground ?? Teal, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, LineHeight = 18,
        },
    };

    private FrameworkElement CardHeader(string title, params (string Text, RoutedEventHandler Click, string Id, bool Enabled)[] buttons)
    {
        Button MakeHeaderButton((string Text, RoutedEventHandler Click, string Id, bool Enabled) item)
        {
            var (text, click, id, enabled) = item;
            var b = new Button
            {
                Content = text, Style = (Style)Application.Current.Resources["GhostCompact"],
                FontSize = 11, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(4, 0, 0, compactLayout ? 2 : 0),
                IsEnabled = enabled,
            };
            AutomationProperties.SetName(b, text);
            AutomationProperties.SetAutomationId(b, id);
            b.Click += click;
            return b;
        }
        if (compactLayout)
        {
            var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            var titleBlock = Label(title, 12, FontWeights.SemiBold, Teal);
            titleBlock.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(titleBlock);
            if (buttons.Length > 0)
            {
                var buttonRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                foreach (var item in buttons) buttonRow.Children.Add(MakeHeaderButton(item));
                stack.Children.Add(buttonRow);
            }
            return stack;
        }
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(right, Dock.Right);
        foreach (var item in buttons) right.Children.Add(MakeHeaderButton(item));
        dock.Children.Add(right);
        dock.Children.Add(Label(title, 12, FontWeights.SemiBold, Teal).WithMargin(0, 0, 0, 0).Center());
        return dock;
    }

    private Button ActionButton(string text, bool primary, RoutedEventHandler click, string? automationId = null, bool enabled = true)
    {
        var button = new Button
        {
            Content = text, Margin = new Thickness(0, 6, 6, 0),
            Style = (Style)FindResource(primary ? "PrimaryCompact" : "SecondaryCompact"),
            IsEnabled = enabled,
        };
        AutomationProperties.SetName(button, text);
        if (automationId != null) AutomationProperties.SetAutomationId(button, automationId);
        button.Click += click;
        return button;
    }

    private static TextBox InputBox(string value, bool multiline, double height, Action<string> onChange, string label, string automationId)
    {
        var box = new TextBox
        {
            Text = value, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5,
            Padding = new Thickness(8, 5, 8, 5), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, MaxLength = 8000,
            AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Height = height, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        box.SetResourceReference(FrameworkElement.StyleProperty, "FieldTextBox");
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetAutomationId(box, automationId);
        box.TextChanged += (_, _) => onChange(box.Text);
        return box;
    }

    private sealed class TwoColRow : Grid
    {
        private readonly StackPanel left = new();
        private readonly StackPanel right = new();
        private readonly ColumnDefinition gap;
        private readonly ColumnDefinition rightColumn;

        public TwoColRow(double minHeight)
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gap = new ColumnDefinition { Width = new GridLength(10) };
            ColumnDefinitions.Add(gap);
            rightColumn = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            ColumnDefinitions.Add(rightColumn);
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        public void AddLeft(string label, TextBox box)
        {
            left.Children.Add(FieldLabel(label));
            left.Children.Add(box);
            Grid.SetRow(left, 0);
            Grid.SetColumn(left, 0);
            Children.Add(left);
        }
        public void AddRight(string label, TextBox box)
        {
            right.Children.Add(FieldLabel(label));
            right.Children.Add(box);
            Grid.SetRow(right, 0);
            Grid.SetColumn(right, 2);
            Children.Add(right);
        }
        public void SetCompact(bool compact)
        {
            if (compact)
            {
                gap.Width = new GridLength(0);
                rightColumn.Width = new GridLength(0);
                Grid.SetColumnSpan(left, 3);
                Grid.SetRow(right, 1);
                Grid.SetColumn(right, 0);
                Grid.SetColumnSpan(right, 3);
                right.Margin = new Thickness(0, 8, 0, 0);
            }
            else
            {
                gap.Width = new GridLength(10);
                rightColumn.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumnSpan(left, 1);
                Grid.SetRow(right, 0);
                Grid.SetColumn(right, 2);
                Grid.SetColumnSpan(right, 1);
                right.Margin = new Thickness(0);
            }
        }
    }

    private static FrameworkElement ColumnField(int column, string label, TextBox box)
    {
        var stack = new StackPanel();
        stack.Children.Add(FieldLabel(label));
        stack.Children.Add(box);
        Grid.SetColumn(stack, column);
        return stack;
    }
}

internal static class TeachingUiFluent
{
    public static TextBlock WithMargin(this TextBlock block, double l, double t, double r, double b)
    {
        block.Margin = new Thickness(l, t, r, b);
        return block;
    }

    public static T Center<T>(this T element) where T : FrameworkElement
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        return element;
    }
}
