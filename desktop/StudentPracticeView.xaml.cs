using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// Student practice loop workbench modeled on TeachingDeskView: 生成 → 提交 → 诊断 → 教练记忆分析.
/// A record keeps its parameters, questions, answers, diagnosis and coach analysis in the local
/// student account directory. The model is only asked for the three structured steps, and every
/// step is validated by the backend before it reaches this page.
/// </summary>
public partial class StudentPracticeView : UserControl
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
    private static readonly Brush Good = Freeze(31, 158, 143);
    private static readonly Brush SoftTeal = Freeze(75, 185, 166);
    private static readonly Brush Warn = Freeze(232, 177, 106);
    private static readonly Brush Bad = Freeze(217, 105, 74);

    private Backend? backend;
    private CancellationTokenSource? linked;
    private CancellationToken token;
    private PracticeStore? store;
    private List<PracticeRecord> records = [];
    private PracticeRecord? current;
    private string selectedStage = "generate";
    private bool bindingRecords;
    private bool editingMeta;
    private bool opened;
    // 4A: 逐题永久书签（服务端 /round2/bookmarks，targetKind=practice）与从「近期」定位回原题的状态。
    private readonly Dictionary<(string RecordId, int QuestionNo), string> bookmarkIds = [];
    private string pendingLocateRecordId = "";
    private int pendingLocateQuestionNo;
    private string locateHighlightKey = "";
    private bool bookmarkBusy;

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

    // One model step at a time on this page; jobCts stops polling without closing the page.
    private CancellationTokenSource? jobCts;
    private string? runningJobId;
    private string? runningStage;
    private TextBlock? progressLabel;
    // True after navigation hid this page while a job is still generating in the background.
    private bool detached;

    // ---- responsive layout state (compact standby for narrow standalone workbench windows) ----
    private const double CompactWidth = 560;
    private bool? compactChrome;
    private int stageColumns = 4;
    private int bodyLayoutKey = -1;
    private Grid? generateRow;
    private List<StackPanel>? generateFields;
    private Grid? diagnoseTop;
    private Border? diagnoseScore;
    private Border? diagnosePieCard;
    private Grid? diagnosePieGrid;
    private FrameworkElement? diagnoseChart;
    private StackPanel? diagnoseLegend;
    private readonly List<Action<bool>> masteryLayouts = [];

    public event Action? Back;
    /// <summary>Raised when the student wants to continue the conversation in 学习教练.</summary>
    public event Action? CoachRequested;
    /// <summary>Raised when the student explicitly asks the 学习教练 about one practice question or set.</summary>
    internal event Action<PracticeCoachReference>? ReferenceRequested;
    /// <summary>Raised when the student wants to read the study archive.</summary>
    public event Action? ArchiveRequested;
    /// <summary>Raised after a practice-question bookmark is added/removed or a deleted record's bookmarks are invalidated.</summary>
    internal event Action? BookmarksChanged;
    /// <summary>Raised when a running background job starts, finishes or resumes (tray tooltip + close prompt).</summary>
    internal event Action? BackgroundChanged;
    /// <summary>Raised once per terminal background outcome: (source, title, isError, recordId, stageKey).</summary>
    internal event Action<string, string, bool, string, string>? TaskCompleted;

    /// <summary>True while this page still has a generation job in flight, visible or in the background.</summary>
    internal bool IsGenerating => runningStage != null;
    internal string GeneratingLabel
    {
        get
        {
            var p = current;
            return p == null || runningStage == null ? "学生练习" : $"练习 · {p.DisplayTitle}（{StageTitle(runningStage)}）";
        }
    }

    public StudentPracticeView()
    {
        InitializeComponent();
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        Loaded += (_, _) => ApplyResponsiveLayout();
        StageHost.SizeChanged += (_, _) => ApplyBodyLayout();
        StageStrip.SizeChanged += (_, _) => ApplyStageColumns();
    }

    /// <summary>The local (never generated) practice reference payloads for the current account and record.</summary>
    internal PracticeCoachReferenceSet BuildCoachReference() =>
        PracticeReferenceBuilder.Build(records, current?.Id);

    private void ReferenceQuestionClick(int number)
    {
        if (current is not { } record || number < 1 || number > record.Questions.Count) return;
        var set = PracticeReferenceBuilder.Build(records, record.Id);
        var entry = set.Entries.FirstOrDefault(e => e.RecordId == record.Id && !e.IsSummary && e.QuestionNo == number);
        if (entry != null) ReferenceRequested?.Invoke(entry);
    }

    private void ReferenceSummaryClick()
    {
        if (current is not { } record || record.Questions.Count == 0) return;
        var set = PracticeReferenceBuilder.Build(records, record.Id);
        var entry = set.Entries.FirstOrDefault(e => e.RecordId == record.Id && e.IsSummary);
        if (entry != null) ReferenceRequested?.Invoke(entry);
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private bool HasModel => selectedModel != null;
    private string ModelId => selectedModel?.Id ?? "";
    private string Effort => selectedModel?.ResolveEffort(selectedEffort) ?? "none";
    private bool IsBusy => runningStage != null;

    private static string StageTitle(string stage) => stage switch
    {
        "submit" => "提交作答",
        "diagnose" => "诊断结果",
        "coach" => "教练记忆分析",
        _ => "生成练习",
    };

    // ---------------------------------------------------------------- lifecycle

    internal void Open(Backend service, CancellationToken lifetimeToken, string? modelId = null,
        string? effort = null, string? recordId = null)
    {
        // Coming back to a page whose previous job is still running resumes it in place instead of
        // discarding the in-flight generation. Results stay in `current` and are saved when they land.
        if (detached && ReferenceEquals(backend, service) && IsBusy && !token.IsCancellationRequested)
        {
            detached = false;
            opened = true;
            BackgroundChanged?.Invoke();
            return;
        }
        if (opened && ReferenceEquals(backend, service) && store != null && !token.IsCancellationRequested)
        {
            if (recordId is { Length: > 0 })
            {
                SaveStore(quiet: true);
                records = store.Load();
                var routed = records.FirstOrDefault(p => p.Id == recordId);
                if (routed != null && !ReferenceEquals(routed, current))
                {
                    current = routed;
                    BindRecords(routed.Id);
                    ShowRecordPanel();
                    RenderRecord();
                    SetStatus($"已打开「{routed.DisplayTitle}」，内容自动保存在本机。");
                }
            }
            _ = RefreshBookmarksAsync();
            return;
        }
        Close();
        backend = service;
        opened = true;
        linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        token = linked.Token;
        store = new PracticeStore(service.AccountRoot);
        records = store.Load();
        current = recordId is { Length: > 0 }
            ? records.FirstOrDefault(p => p.Id == recordId) ?? records.FirstOrDefault()
            : records.FirstOrDefault();
        selectedStage = "generate";
        editingMeta = false;
        preferredModelId = modelId ?? "";
        preferredEffort = effort ?? "none";
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        SetModelState("正在读取 DeepSeek 模型列表…", false, true, false);
        BindRecords(current?.Id);
        if (current != null) ShowRecordPanel(); else ShowWelcome();
        RenderRecord();
        SetStatus(current == null
            ? "还没有练习记录，点击「新建练习」开始四步闭环。"
            : "已加载本机练习记录，所有内容自动保存在本机。");
        _ = LoadInitialAsync();
        _ = RefreshBookmarksAsync();
    }

    public void Close() => CloseCore(force: false);

    /// <summary>Closes the page and tears down any in-flight job; used when the window itself is exiting.</summary>
    internal void ForceClose() => CloseCore(force: true);

    private void CloseCore(bool force)
    {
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
        linked?.Cancel();
        cts?.Cancel();
        cts?.Dispose();
        linked?.Dispose();
        linked = null;
        token = CancellationToken.None;
        backend = null;
        store = null;
        current = null;
        records = [];
        models = [];
        selectedModel = null;
        opened = false;
        progressLabel = null;
        StageHost.Children.Clear();
        bookmarkIds.Clear();
        pendingLocateRecordId = "";
        pendingLocateQuestionNo = 0;
        locateHighlightKey = "";
        bookmarkBusy = false;
        if (wasBusy) BackgroundChanged?.Invoke();
    }

    private async Task LoadInitialAsync()
    {
        var service = backend;
        var ct = token;
        if (service == null) return;
        await RefreshModelsAsync();
        if (ct.IsCancellationRequested || !ReferenceEquals(service, backend)) return;
        RenderStageStrip();
        RenderStageHost();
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
        PracticeStatus.Text = text;
        PracticeStatus.Foreground = isError ? Danger : Muted;
    }

    // ---------------------------------------------------------------- navigation & record list

    private void EnterPanel(FrameworkElement panel)
    {
        var wasVisible = panel.Visibility == Visibility.Visible;
        foreach (var candidate in new FrameworkElement[] { WelcomePanel, CreatePanel, RecordPanel })
        {
            if (ReferenceEquals(candidate, panel) || candidate.Visibility != Visibility.Visible) continue;
            candidate.BeginAnimation(UIElement.OpacityProperty, null);
            candidate.Visibility = Visibility.Collapsed;
        }
        if (wasVisible) return;
        panel.Visibility = Visibility.Visible;
        if (IsLoaded && Motion.Enabled) Motion.Enter(panel, 10, Motion.Page);
    }

    private void ShowWelcome()
    {
        editingMeta = false;
        EnterPanel(WelcomePanel);
    }

    private void ShowCreate() => EnterPanel(CreatePanel);

    private void ShowRecordPanel()
    {
        editingMeta = false;
        EnterPanel(RecordPanel);
    }

    private void BindRecords(string? selectedId)
    {
        bindingRecords = true;
        try
        {
            RecordList.ItemsSource = null;
            RecordList.ItemsSource = records;
            RecordList.SelectedItem = selectedId == null
                ? null
                : records.FirstOrDefault(p => p.Id == selectedId) ?? records.FirstOrDefault();
            ListEmpty.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RecordCount.Text = records.Count == 0 ? "" : $"{records.Count} 个";
        }
        finally { bindingRecords = false; }
    }

    private void RefreshRows()
    {
        RecordList.Items.Refresh();
        RecordCount.Text = records.Count == 0 ? "" : $"{records.Count} 个";
        ListEmpty.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveStore(bool quiet = false)
    {
        if (store == null) return;
        try
        {
            current?.Touch();
            store.Save(records);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!quiet) SetStatus("保存本地练习记录失败：" + ex.Message, true);
        }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Back?.Invoke();

    private void NewRecordClick(object sender, RoutedEventArgs e)
    {
        if (backend == null || token.IsCancellationRequested) return;
        editingMeta = false;
        CreateTitle.Text = "新建练习";
        CreateConfirmButton.Content = "创建并进入练习生成";
        NewTitleBox.Text = "";
        NewSubjectBox.Text = current?.Subject ?? "";
        NewGradeBox.Text = current?.Grade ?? "";
        NewError.Visibility = Visibility.Collapsed;
        ShowCreate();
        Dispatcher.BeginInvoke(new Action(() => NewTitleBox.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void EditMetaClick(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        editingMeta = true;
        CreateTitle.Text = "编辑练习信息";
        CreateConfirmButton.Content = "保存修改";
        NewTitleBox.Text = current.Title;
        NewSubjectBox.Text = current.Subject;
        NewGradeBox.Text = current.Grade;
        NewError.Visibility = Visibility.Collapsed;
        ShowCreate();
    }

    private void CreateCancelClick(object sender, RoutedEventArgs e)
    {
        if (current != null) ShowRecordPanel();
        else ShowWelcome();
    }

    private void CreateConfirmClick(object sender, RoutedEventArgs e)
    {
        var title = NewTitleBox.Text.Trim();
        if (title.Length == 0)
        {
            NewErrorText.Text = "请填写练习名称。";
            NewError.Visibility = Visibility.Visible;
            return;
        }
        var subject = NewSubjectBox.Text.Trim();
        var grade = NewGradeBox.Text.Trim();
        if (editingMeta && current != null)
        {
            current.Title = title;
            current.Subject = subject;
            current.Grade = grade;
            if (current.Scope.Length == 0) current.Scope = title;
            current.Touch();
            SaveStore();
            RefreshRows();
            ShowRecordPanel();
            RenderRecord();
            SetStatus("练习信息已更新并保存在本机。");
            return;
        }

        var created = new PracticeRecord { Title = title, Subject = subject, Grade = grade, Scope = title };
        created.Touch();
        records.Insert(0, created);
        current = created;
        store?.Save(records);
        BindRecords(created.Id);
        ShowRecordPanel();
        selectedStage = "generate";
        RenderRecord();
        SetStatus("练习已创建。填写命题参数后点击「生成练习」。");
    }

    private void DeleteRecordClick(object sender, RoutedEventArgs e)
    {
        if (current == null || backend == null) return;
        if (runningStage != null)
        {
            SetStatus("请等待当前任务完成或先停止，再删除记录。", true);
            return;
        }
        var target = current;
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"确定删除练习记录「{target.DisplayTitle}」吗？\n仅删除本机保存的题目、作答、诊断与教练分析，不删除学习档案和学习记忆。",
            "删除练习记录", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        records.Remove(target);
        try { store?.Save(records); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("删除时写入本地文件失败：" + ex.Message, true);
            return;
        }
        // 删除原练习后立即让服务端书签失效：失效书签只保留位置提示，不再展示已删正文。
        _ = NotifyPracticeTargetsDeletedAsync(target.Id);
        current = records.FirstOrDefault();
        BindRecords(current?.Id);
        if (current != null)
        {
            ShowRecordPanel();
            RenderRecord();
            SetStatus("已删除原记录，切换到下一条。");
        }
        else
        {
            ShowWelcome();
            SetStatus("已删除全部练习记录。");
        }
    }

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (store == null) return;
        SaveStore(quiet: true);
        var selectedId = current?.Id;
        records = store.Load();
        current = selectedId == null ? records.FirstOrDefault() : records.FirstOrDefault(p => p.Id == selectedId) ?? records.FirstOrDefault();
        BindRecords(current?.Id);
        if (current != null)
        {
            ShowRecordPanel();
            RenderRecord();
            SetStatus("已从本机重新读取练习记录。");
        }
        else
        {
            ShowWelcome();
            SetStatus("还没有练习记录。");
        }
    }

    private void RecordSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingRecords || RecordList.SelectedItem is not PracticeRecord next) return;
        if (ReferenceEquals(current, next)) return;
        SaveStore(quiet: true);
        current = next;
        ShowRecordPanel();
        RenderRecord();
        SetStatus($"已打开「{current.DisplayTitle}」，内容自动保存在本机。");
    }

    private void StageClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) SelectStage(key);
    }

    private void SelectStage(string stage)
    {
        selectedStage = stage is "submit" or "diagnose" or "coach" ? stage : "generate";
        SaveStore(quiet: true);
        if (RecordPanel.Visibility != Visibility.Visible && current != null) ShowRecordPanel();
        RenderRecord();
    }

    // ---------------------------------------------------------------- stage host

    private void RenderRecord()
    {
        if (current == null) return;
        RenderRecordHeader();
        RenderStageStrip();
        RenderStageHost();
    }

    private void RenderRecordHeader()
    {
        if (current == null) return;
        RecordTitle.Text = current.DisplayTitle;
        RecordMeta.Text = string.Join("　·　",
            new[] { current.MetaLine, current.Scope.Length > 0 ? "范围：" + Shorten(current.Scope, 40) : "" }
                .Where(s => s.Length > 0));
        RecordStageText.Text = current.StateLabel(selectedStage, runningStage == selectedStage);
    }

    private void RenderStageStrip()
    {
        if (current == null)
        {
            StageStrip.ItemsSource = null;
            return;
        }
        var p = current;
        StageStrip.ItemsSource = new[]
        {
            new TeachingStageItem
            {
                Key = "generate", Number = "01", Title = "生成练习",
                StateText = p.StateLabel("generate", runningStage == "generate"),
                Hint = "按知识点、题型与难度出题；参考答案在提交前隐藏",
                Selected = selectedStage == "generate", Busy = runningStage == "generate",
            },
            new TeachingStageItem
            {
                Key = "submit", Number = "02", Title = "提交作答",
                StateText = p.StateLabel("submit", runningStage == "diagnose"),
                Hint = "逐题作答后提交，模型对照参考答案诊断",
                Selected = selectedStage == "submit", Busy = runningStage == "diagnose",
            },
            new TeachingStageItem
            {
                Key = "diagnose", Number = "03", Title = "诊断结果",
                StateText = p.StateLabel("diagnose", runningStage == "diagnose"),
                Hint = "得分、作答分布饼图、掌握程度排行与模型诊断语",
                Selected = selectedStage == "diagnose", Busy = runningStage == "diagnose",
            },
            new TeachingStageItem
            {
                Key = "coach", Number = "04", Title = "教练记忆分析",
                StateText = p.StateLabel("coach", runningStage == "coach"),
                Hint = "把错题、掌握度与薄弱点交给教练记忆，再由教练结合档案分析",
                Selected = selectedStage == "coach", Busy = runningStage == "coach",
            },
        };
    }

    private void RenderStageHost()
    {
        StageHost.Children.Clear();
        progressLabel = null;
        // Layout references point at elements of the previous stage page; the builders below
        // register fresh ones for the page they create.
        generateRow = null;
        generateFields = null;
        diagnoseTop = null;
        diagnoseScore = null;
        diagnosePieCard = null;
        diagnosePieGrid = null;
        diagnoseChart = null;
        diagnoseLegend = null;
        masteryLayouts.Clear();
        bodyLayoutKey = -1;
        if (current == null) return;
        RenderRecordHeader();
        RenderStageStrip();
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var notices = new StackPanel();
        var error = current.StageError(selectedStage);
        if (error.Length > 0) notices.Children.Add(Notice(error, Danger, PaleDanger));
        if (runningStage == selectedStage) notices.Children.Add(Notice(BusyText(selectedStage), Amber, PaleAmber));
        Grid.SetRow(notices, 0);
        root.Children.Add(notices);

        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 4, 0),
            Content = selectedStage switch
            {
                "submit" => BuildSubmitBody(current),
                "diagnose" => BuildDiagnoseBody(current),
                "coach" => BuildCoachBody(current),
                _ => BuildGenerateBody(current),
            },
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var footer = BuildFooter(selectedStage);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        StageHost.Children.Add(root);
        ApplyBodyLayout();
    }

    private string BusyText(string stage) => stage switch
    {
        "generate" => $"正在使用「{selectedModel?.Name ?? selectedModel?.Id}」出题，完成后进入「提交作答」…",
        "diagnose" => "正在对照参考答案逐题诊断你的作答…",
        _ => "正在把诊断结果交给教练记忆（错题、掌握度、薄弱点），并生成教练分析…",
    };

    // ---------------------------------------------------------------- 01 生成练习

    private FrameworkElement BuildGenerateBody(PracticeRecord p)
    {
        var stack = new StackPanel();
        var card = FormCard();
        var panel = new StackPanel();
        panel.Children.Add(CardHeader("命题参数（按知识点与难度出题；参考答案在提交前不会显示）"));
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scopeField = ColumnField(0, "练习范围 / 知识点",
            InputBox(p.Scope, false, 46, v => p.Scope = v, "练习范围", "PracticeScope", 300));
        var formatField = ColumnField(2, "题型",
            InputBox(p.Format, false, 46, v => p.Format = v, "题型", "PracticeFormat", 300));
        var difficultyField = ColumnField(4, "难度要求",
            InputBox(p.Difficulty, false, 46, v => p.Difficulty = v, "难度要求", "PracticeDifficulty", 300));
        var countField = ColumnField(6, "题量", CountBox(p));
        generateRow = row;
        generateFields = [scopeField, formatField, difficultyField, countField];
        row.Children.Add(scopeField);
        row.Children.Add(formatField);
        row.Children.Add(difficultyField);
        row.Children.Add(countField);
        panel.Children.Add(row);
        panel.Children.Add(FieldLabel("补充要求（可选）"));
        panel.Children.Add(InputBox(p.Notes, true, 46, v => p.Notes = v, "补充要求", "PracticeNotes", 2000));
        panel.Children.Add(Label("出题会参考学习记忆和教练档案里的待加强知识点；生成后进入「提交作答」逐题作答。",
            11.5, foreground: Muted, wrap: true).WithMargin(0, 5, 0, 0));
        card.Child = panel;
        stack.Children.Add(card);

        if (p.Questions.Count > 0)
        {
            stack.Children.Add(Label($"本次练习共 {p.Questions.Count} 题（参考答案已隐藏）", 12, FontWeights.SemiBold, wrap: true)
                .WithMargin(2, 4, 0, 6));
            for (var i = 0; i < p.Questions.Count; i++)
                stack.Children.Add(QuestionCard(p.Questions[i], i, withOptions: true));
        }
        else
        {
            stack.Children.Add(EmptyHint("填写上方命题参数后点击「生成练习」；生成后可以直接进入「提交作答」。"));
        }
        return stack;
    }

    private TextBox CountBox(PracticeRecord p)
    {
        var box = InputBox(p.Count.ToString(), false, 46, v =>
        {
            if (int.TryParse(v.Trim(), out var count) && count is >= 1 and <= 12) p.Count = count;
        }, "题量", "PracticeCount");
        box.MaxLength = 2;
        return box;
    }

    // ---------------------------------------------------------------- 02 提交作答

    private FrameworkElement BuildSubmitBody(PracticeRecord p)
    {
        if (!p.HasQuestions) return EmptyHint("请先在「生成练习」出题，再回到这里作答。");
        var stack = new StackPanel();
        progressLabel = Label(SubmitProgress(p), 12, FontWeights.SemiBold, Muted, wrap: true).WithMargin(2, 0, 0, 6);
        stack.Children.Add(progressLabel);
        for (var i = 0; i < p.Questions.Count; i++)
        {
            var index = i;
            var q = p.Questions[index];
            var card = QuestionCard(q, index, withOptions: false);
            var inner = (StackPanel)card.Child;
            if (q.Options.Count > 0)
            {
                var options = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
                for (var k = 0; k < q.Options.Count; k++)
                {
                    var option = q.Options[k];
                    var button = new Button
                    {
                        Content = option, FontSize = 12, Padding = new Thickness(9, 4, 9, 4),
                        Margin = new Thickness(0, 0, 6, 4),
                        Style = (Style)FindResource("SecondaryCompact"),
                    };
                    AutomationProperties.SetName(button, $"第 {index + 1} 题选项 {option}");
                    AutomationProperties.SetAutomationId(button, $"PracticeOption_{q.Id}_{k}");
                    button.Click += (_, _) =>
                    {
                        EnsureAnswer(p, index);
                        p.Answers[index] = OptionLetter(option);
                        SaveStore(quiet: true);
                        if (ReferenceEquals(p, current) && selectedStage == "submit") RenderStageHost();
                    };
                    options.Children.Add(button);
                }
                inner.Children.Add(options);
            }
            inner.Children.Add(FieldLabel("我的作答"));
            inner.Children.Add(InputBox(AnswerAt(p, index), true, 62, v =>
            {
                EnsureAnswer(p, index);
                p.Answers[index] = v;
                UpdateProgress();
            }, $"第 {index + 1} 题作答", $"PracticeAnswer_{q.Id}", 2000));
            // 第 9 阶段：真实的提示使用记录。提示只是本地题目资料，不调用模型；是否打开提示由学生自愿决定，
            // 不要求为了统计填写任何额外内容。打开过就记 true（成长反馈显示“使用了提示”），
            // 未打开按本次作答的界面记录在提交时明确上报 false；旧记录无此字段仍保持未知。
            bool hintUsed = HintAt(p, index) == true;
            var hintRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            var hintButton = ActionButton(hintUsed ? "已使用提示" : "查看提示", false, (_, _) =>
            {
                EnsureHint(p, index);
                p.HintUsed[index] = true;
                p.Touch();
                SaveStore(quiet: true);
                if (ReferenceEquals(p, current) && selectedStage == "submit") RenderStageHost();
            }, $"PracticeHint_{q.Id}", !hintUsed);
            hintButton.FontSize = 12;
            hintRow.Children.Add(hintButton);
            hintRow.Children.Add(Label(hintUsed ? "已记为使用了提示，不扣分" : "可选：打开后记为使用了提示；没打开只表示没看本应用提示，不代表独立完成", 11.5, foreground: Muted, wrap: true)
                .WithMargin(8, 8, 0, 0));
            inner.Children.Add(hintRow);
            if (hintUsed)
            {
                var hintBox = new Border
                {
                    Background = PaleAmber, BorderBrush = Line, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 6, 9, 7),
                    Margin = new Thickness(0, 5, 0, 0),
                };
                AutomationProperties.SetAutomationId(hintBox, $"PracticeHintText_{q.Id}");
                var hintStack = new StackPanel();
                hintStack.Children.Add(Label("提示（来自这道题本身，不是评分依据）", 11.5, FontWeights.SemiBold, Amber, wrap: true));
                hintStack.Children.Add(Label(HintText(q), 12.5, foreground: Ink, wrap: true).WithMargin(0, 3, 0, 0));
                hintBox.Child = hintStack;
                inner.Children.Add(hintBox);
            }
            stack.Children.Add(card);
        }
        return stack;
    }

    private static string SubmitProgress(PracticeRecord p) =>
        $"已作答 {p.AnsweredCount} / {p.Questions.Count} 题 · 提交后由模型逐题诊断并给出得分";

    private void UpdateProgress()
    {
        if (progressLabel != null && current != null) progressLabel.Text = SubmitProgress(current);
    }

    private static void EnsureAnswer(PracticeRecord p, int index)
    {
        while (p.Answers.Count <= index) p.Answers.Add("");
    }

    private static string AnswerAt(PracticeRecord p, int index) => index < p.Answers.Count ? p.Answers[index] : "";

    private static bool? HintAt(PracticeRecord p, int index) =>
        index >= 0 && index < p.HintUsed.Count ? p.HintUsed[index] : null;

    private static void EnsureHint(PracticeRecord p, int index)
    {
        while (p.HintUsed.Count <= index) p.HintUsed.Add(null);
    }

    /// <summary>
    /// 第 9 阶段：作答前可选的本地提示。只按题目元数据（知识点 + 题型）给出解题思路，
    /// 绝不使用 q.Explanation / q.Answer：两者是完整解析与标准答案，只在提交并诊断后的
    /// 「诊断结果」里由 ReviewCard 原入口展示。提示是本地生成的，不调用模型。
    /// </summary>
    private static string HintText(PracticeQuestion q)
    {
        var topic = string.IsNullOrWhiteSpace(q.Knowledge) ? "这道题" : "「" + q.Knowledge.Trim() + "」";
        var step = (q.Type ?? "").Trim() switch
        {
            "choice" => "先把题干中的已知条件逐条圈出来，再逐个检查选项是否满足这些条件；能排除的先排除，不要只凭印象选。",
            "judge" => "先找题干里决定对错的关键词或条件，再想一想有没有反例，最后判断并写出理由。",
            "fill" => "先写出已知量和要求的量，回想相关定义或公式，把中间步骤写在草稿上，再填入最终结果并检查。",
            _ => "先写出已知条件和要求的量，联想相关定义、公式或方法，把解题过程分成几步写在草稿上，再检查一遍。",
        };
        return $"关于 {topic} 的思路提示：{step} 这是本地生成的学习提示，不包含标准答案或完整解析；提交并诊断后，可在「诊断结果」查看原参考答案与解析。";
    }

    private static string OptionLetter(string option)
    {
        var text = option.TrimStart();
        return text.Length >= 2 && char.IsAsciiLetterUpper(text[0]) && text[1] is '.' or '、' or ')' or ':' or '：' or ' '
            ? text[0].ToString()
            : text;
    }

    // ---------------------------------------------------------------- 03 诊断结果

    private FrameworkElement BuildDiagnoseBody(PracticeRecord p)
    {
        if (p.Diagnosis is not { } d)
            return EmptyHint(p.HasQuestions
                ? "在「提交作答」完成作答后点击「提交作答并诊断」，这里会显示得分、作答分布、掌握程度排行和模型诊断语。"
                : "请先在「生成练习」出题并完成作答。");
        var stack = new StackPanel();

        var top = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        diagnoseTop = top;

        var scoreCard = new Border { Background = PaleTeal, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12) };
        AutomationProperties.SetName(scoreCard, $"本次得分 {d.Score} 分");
        AutomationProperties.SetAutomationId(scoreCard, "PracticeDiagnoseScore");
        var scoreStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var scoreCaption = Label("本次得分", 12, FontWeights.SemiBold, Teal);
        scoreCaption.HorizontalAlignment = HorizontalAlignment.Center;
        var scoreRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        scoreRow.Children.Add(Label(d.Score.ToString("0"), 46, FontWeights.Bold, Teal));
        scoreRow.Children.Add(Label("/ 100", 14, foreground: Muted).WithMargin(4, 0, 0, 12));
        var scoreDetail = Label($"正确 {d.Correct} · 部分正确 {d.Partial} · 错误 {d.Wrong}", 11.5, foreground: Muted, wrap: true);
        scoreDetail.HorizontalAlignment = HorizontalAlignment.Center;
        scoreDetail.TextAlignment = TextAlignment.Center;
        scoreStack.Children.Add(scoreCaption);
        scoreStack.Children.Add(scoreRow);
        scoreStack.Children.Add(scoreDetail);
        scoreCard.Child = scoreStack;
        top.Children.Add(scoreCard);
        diagnoseScore = scoreCard;

        var pieCard = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10),
        };
        AutomationProperties.SetName(pieCard, $"作答分布：正确 {d.Correct} 题，部分正确 {d.Partial} 题，错误 {d.Wrong} 题");
        AutomationProperties.SetAutomationId(pieCard, "PracticePie");
        var pieGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        pieGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pieGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pieGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var chartHost = new Grid { Width = 168, Height = 168, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
        chartHost.Children.Add(new PieChart
        {
            Width = 168, Height = 168,
            Slices = d.Distribution.Select(row => new PieSlice(row.Label, row.Count, VerdictColor(row.Key))).ToList(),
        });
        var centerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var centerCaption = Label("作答分布", 11, FontWeights.SemiBold, Muted);
        centerCaption.HorizontalAlignment = HorizontalAlignment.Center;
        var centerValue = Label($"{d.Items.Count} 题", 15, FontWeights.Bold, Ink);
        centerValue.HorizontalAlignment = HorizontalAlignment.Center;
        centerText.Children.Add(centerCaption);
        centerText.Children.Add(centerValue);
        chartHost.Children.Add(centerText);
        pieGrid.Children.Add(chartHost);
        var legend = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 170 };
        foreach (var row in d.Distribution) legend.Children.Add(LegendRow(row));
        Grid.SetColumn(legend, 1);
        pieGrid.Children.Add(legend);
        pieCard.Child = pieGrid;
        diagnosePieCard = pieCard;
        diagnosePieGrid = pieGrid;
        diagnoseChart = chartHost;
        diagnoseLegend = legend;
        Grid.SetColumn(pieCard, 2);
        top.Children.Add(pieCard);
        stack.Children.Add(top);

        var quote = new Border
        {
            Background = Brushes.White, BorderBrush = Teal, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetAutomationId(quote, "PracticeDiagnosisText");
        var quoteStack = new StackPanel();
        quoteStack.Children.Add(Label("模型诊断语", 11.5, FontWeights.SemiBold, Teal));
        quoteStack.Children.Add(new TextBlock
        {
            Text = "“" + d.Diagnosis + "”", FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = Ink,
            TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 4, 0, 0),
        });
        quote.Child = quoteStack;
        stack.Children.Add(quote);

        var rank = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(rank, "掌握程度排行");
        AutomationProperties.SetAutomationId(rank, "PracticeMasteryList");
        var rankStack = new StackPanel();
        rankStack.Children.Add(Label("掌握程度排行（按掌握度从高到低）", 13, FontWeights.SemiBold, wrap: true).WithMargin(0, 0, 0, 8));
        for (var i = 0; i < d.Mastery.Count; i++) rankStack.Children.Add(MasteryRow(i + 1, d.Mastery[i]));
        rank.Child = rankStack;
        stack.Children.Add(rank);

        stack.Children.Add(Label("逐题诊断", 13, FontWeights.SemiBold).WithMargin(2, 2, 0, 6));
        foreach (var item in d.Items)
        {
            var index = p.Questions.FindIndex(q => q.Id == item.Id);
            if (index < 0) continue;
            stack.Children.Add(ReviewCard(p.Questions[index], index, item));
        }
        return stack;
    }

    private static FrameworkElement LegendRow(PracticeDistributionRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dot = new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(3), Background = VerdictColor(row.Key),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
        };
        var name = Label(row.Label, 12.5).Center();
        var value = Label($"{row.Count} 题 · {row.Percent:0.#}%", 12, FontWeights.SemiBold, Muted).Center();
        Grid.SetColumn(name, 1);
        Grid.SetColumn(value, 2);
        grid.Children.Add(dot);
        grid.Children.Add(name);
        grid.Children.Add(value);
        return grid;
    }

    private FrameworkElement MasteryRow(int rank, PracticeMasteryRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        var number = Label(rank.ToString("00"), 11.5, FontWeights.SemiBold, Muted).Center();
        var name = new TextBlock
        {
            Text = row.Knowledge, FontSize = 12.5, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = row.Knowledge,
        };
        var bar = MasteryBar(row.Mastery, LevelColor(row.Level));
        var percent = Label($"{Math.Round(row.Mastery * 100)}%", 12.5, FontWeights.SemiBold, Ink).Center();
        percent.HorizontalAlignment = HorizontalAlignment.Right;
        var level = Badge(row.Level, LevelInk(row.Level), LevelFill(row.Level));
        level.HorizontalAlignment = HorizontalAlignment.Left;
        var detail = Label($"{row.Correct}/{row.Total} 题", 11.5, foreground: Muted).Center();
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        grid.Children.Add(number);
        grid.Children.Add(name);
        grid.Children.Add(bar);
        grid.Children.Add(percent);
        grid.Children.Add(level);
        grid.Children.Add(detail);

        void Layout(bool compact)
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            if (!compact)
            {
                // Original single-line layout: 26 + 150 + bar* + 58 + 74 + 56.
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                name.TextWrapping = TextWrapping.NoWrap;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.Margin = new Thickness(0, 0, 8, 0);
                percent.Margin = new Thickness(8, 0, 8, 0);
                bar.Margin = new Thickness(0, 0, 8, 0);
                level.Margin = new Thickness(0);
                detail.Margin = new Thickness(0);
                Grid.SetRowSpan(name, 1); Grid.SetRowSpan(bar, 1); Grid.SetRowSpan(detail, 1);
                Place(number, 0, 0, 1); Place(name, 1, 0, 1); Place(bar, 2, 0, 1);
                Place(percent, 3, 0, 1); Place(level, 4, 0, 1); Place(detail, 5, 0, 1);
            }
            else
            {
                // Compact: 3 lines per item — rank/name/percent, bar, level/detail — every value stays visible.
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                for (var r = 0; r < 3; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                name.TextWrapping = TextWrapping.Wrap;
                name.TextTrimming = TextTrimming.None;
                name.Margin = new Thickness(0, 0, 6, 0);
                percent.Margin = new Thickness(4, 0, 0, 0);
                bar.Margin = new Thickness(0, 5, 0, 0);
                level.Margin = new Thickness(0, 5, 0, 0);
                detail.Margin = new Thickness(0, 5, 0, 0);
                Grid.SetRowSpan(name, 1); Grid.SetRowSpan(bar, 1); Grid.SetRowSpan(detail, 1);
                Place(number, 0, 0, 1); Place(name, 1, 0, 2); Place(percent, 3, 0, 1);
                Place(bar, 1, 1, 3); Place(level, 1, 2, 1); Place(detail, 2, 2, 2);
            }
        }
        static void Place(FrameworkElement element, int column, int row, int span)
        {
            Grid.SetColumn(element, column);
            Grid.SetRow(element, row);
            Grid.SetColumnSpan(element, span);
        }

        masteryLayouts.Add(Layout);
        Layout(false);
        return grid;
    }

    private static FrameworkElement MasteryBar(double value, Brush color)
    {
        var ratio = Math.Clamp(value, 0, 1);
        var grid = new Grid { Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
        var fill = new Border { Background = color, CornerRadius = new CornerRadius(4) };
        var rest = new Border { Background = Freeze(238, 243, 243), CornerRadius = new CornerRadius(4) };
        Grid.SetColumn(rest, 1);
        grid.Children.Add(fill);
        grid.Children.Add(rest);
        return grid;
    }

    private FrameworkElement ReviewCard(PracticeQuestion q, int index, PracticeItem item)
    {
        var card = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 7),
        };
        AutomationProperties.SetAutomationId(card, $"PracticeReview_{q.Id}");
        if (locateHighlightKey == q.Id + ":" + (index + 1))
        {
            card.BorderBrush = SoftTeal;
            card.BorderThickness = new Thickness(2);
            card.Background = PaleTeal;
            AutomationProperties.SetName(card, $"已定位：第 {index + 1} 题");
        }
        var stack = new StackPanel();
        var head = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        head.Children.Add(Badge(item.VerdictLabel, VerdictInk(item.Verdict), VerdictFill(item.Verdict)));
        head.Children.Add(Label($"第 {index + 1} 题", 12.5, FontWeights.SemiBold).WithMargin(0, 0, 8, 0).Center());
        head.Children.Add(Badge(q.Knowledge, Amber, PaleAmber));
        head.Children.Add(Label($"{item.Score:0.#} / {item.Max:0.#} 分", 12, FontWeights.SemiBold, Muted).WithMargin(0, 0, 8, 0).Center());
        if (item.ErrorType.Length > 0) head.Children.Add(Badge("错因：" + item.ErrorType, Danger, PaleDanger));
        var reference = ActionButton("引用此题问教练", false, (_, _) => ReferenceQuestionClick(index + 1), $"PracticeReference_{q.Id}");
        reference.Margin = new Thickness(4, 0, 0, 0);
        reference.Padding = new Thickness(8, 2, 8, 2);
        head.Children.Add(reference);
        head.Children.Add(QuestionBookmarkButton(q, index));
        stack.Children.Add(head);
        stack.Children.Add(new MarkdownView { Text = q.Stem, Compact = true, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 4) });
        stack.Children.Add(AnswerLine("我的作答", item.Answer.Length > 0 ? item.Answer : "（未作答）",
            item.Verdict == "correct" ? Ink : Danger));
        stack.Children.Add(MarkdownLine("参考答案", q.Answer));
        if (item.Comment.Length > 0) stack.Children.Add(AnswerLine("点评", item.Comment, Ink));
        if (q.Explanation.Length > 0) stack.Children.Add(MarkdownLine("解析", q.Explanation));
        card.Child = stack;
        return card;
    }

    private static Brush VerdictColor(string key) => key switch
    {
        "correct" => Good,
        "partial" => Warn,
        _ => Bad,
    };

    private static Brush VerdictInk(string key) => key switch
    {
        "correct" => Teal,
        "partial" => Amber,
        _ => Danger,
    };

    private static Brush VerdictFill(string key) => key switch
    {
        "correct" => PaleTeal,
        "partial" => PaleAmber,
        _ => PaleDanger,
    };

    private static Brush LevelColor(string level) => level switch
    {
        "熟练" => Good,
        "掌握" => SoftTeal,
        "基本掌握" => Warn,
        _ => Bad,
    };

    private static Brush LevelInk(string level) => level switch
    {
        "熟练" or "掌握" => Teal,
        "基本掌握" => Amber,
        _ => Danger,
    };

    private static Brush LevelFill(string level) => level switch
    {
        "熟练" or "掌握" => PaleTeal,
        "基本掌握" => PaleAmber,
        _ => PaleDanger,
    };

    // ---------------------------------------------------------------- 04 教练记忆分析

    private FrameworkElement BuildCoachBody(PracticeRecord p)
    {
        if (p.Handoff is not { } handoff || p.Analysis.Length == 0)
            return EmptyHint(p.HasDiagnosis
                ? "诊断已完成。点击「交给教练记忆分析」，把错题、掌握度与薄弱点写入教练档案和学习记忆，再由教练结合档案给出分析。"
                : "完成诊断后，再把结果交给教练记忆分析。");
        var stack = new StackPanel();
        var card = FormCard();
        AutomationProperties.SetName(card, "已交给教练记忆");
        AutomationProperties.SetAutomationId(card, "PracticeHandoff");
        var panel = new StackPanel();
        panel.Children.Add(CardHeader("已交给教练记忆（自动写入本机学习档案与学习记忆）"));
        var chips = new WrapPanel { Margin = new Thickness(0, 3, 0, 2) };
        chips.Children.Add(Chip($"错题归档 {handoff.Mistakes} 道"));
        chips.Children.Add(Chip($"掌握度更新 {handoff.Mastery} 项"));
        chips.Children.Add(Chip($"薄弱点记忆 {handoff.Memories} 条"));
        chips.Children.Add(Chip($"学习任务 {handoff.Tasks} 条"));
        panel.Children.Add(chips);
        foreach (var note in handoff.Notes)
        {
            var notice = Notice(note, Amber, PaleAmber);
            notice.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(notice);
        }
        card.Child = panel;
        stack.Children.Add(card);

        var analysis = new Border
        {
            Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 12),
        };
        var inner = new StackPanel();
        inner.Children.Add(Label("教练记忆分析", 13, FontWeights.SemiBold, Teal).WithMargin(0, 0, 0, 6));
        var view = new MarkdownView { Text = p.Analysis, Compact = true, FontSize = 14 };
        AutomationProperties.SetName(view, "教练记忆分析");
        AutomationProperties.SetAutomationId(view, "PracticeCoachAnalysis");
        inner.Children.Add(view);
        analysis.Child = inner;
        stack.Children.Add(analysis);
        return stack;
    }

    // ---------------------------------------------------------------- footer & actions

    private FrameworkElement BuildFooter(string stage)
    {
        var p = current!;
        var box = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (runningStage == stage)
        {
            var stopRow = new WrapPanel { Orientation = Orientation.Horizontal };
            stopRow.Children.Add(ActionButton("停止本次任务", false, StopRunningClick, "PracticeStop"));
            stopRow.Children.Add(Label("正在处理中，作答内容会保留；离开页面会自动保存。", 11.5, foreground: Muted, wrap: true).Center());
            box.Children.Add(stopRow);
            return box;
        }

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        switch (stage)
        {
            case "generate":
                if (p.HasQuestions)
                {
                    row.Children.Add(ActionButton("开始作答 →", true, (_, _) => SelectStage("submit"), "PracticeToSubmit"));
                    row.Children.Add(ActionButton("重新生成", false, async (_, _) => await RunStageAsync("generate"),
                        "PracticeRegenerate", !IsBusy && HasModel));
                    row.Children.Add(ActionButton("引用练习问教练", false, (_, _) => ReferenceSummaryClick(), "PracticeReferenceSummary"));
                }
                else
                {
                    row.Children.Add(ActionButton("生成练习", true, async (_, _) => await RunStageAsync("generate"),
                        "PracticeStartGenerate", !IsBusy && HasModel));
                    row.Children.Add(Label("出题需要一点时间，可以先检查上面的参数。", 11.5, foreground: Muted, wrap: true)
                        .WithMargin(0, 0, 0, 0).Center());
                }
                break;
            case "submit":
                row.Children.Add(ActionButton("提交作答并诊断", true, async (_, _) => await RunStageAsync("diagnose"),
                    "PracticeSubmitDiagnose", !IsBusy && HasModel && p.HasQuestions));
                row.Children.Add(ActionButton("返回修改参数", false, (_, _) => SelectStage("generate"), "PracticeBackToGenerate"));
                break;
            case "diagnose":
                if (p.HasDiagnosis)
                {
                    if (p.HandedOff)
                        row.Children.Add(ActionButton("查看教练记忆分析 →", true, (_, _) => SelectStage("coach"), "PracticeToCoach"));
                    else
                        row.Children.Add(ActionButton("交给教练记忆分析 →", true, async (_, _) => await RunStageAsync("coach"),
                            "PracticeSubmitCoach", !IsBusy && HasModel));
                    row.Children.Add(ActionButton("重新作答", false, (_, _) => SelectStage("submit"), "PracticeRetry"));
                    row.Children.Add(ActionButton("复制诊断结果", false, (_, _) => CopyText(DiagnosisText(p)), "PracticeCopyDiagnosis"));
                }
                break;
            default:
                if (p.HandedOff)
                {
                    row.Children.Add(ActionButton("去学习教练继续 →", true, (_, _) => CoachRequested?.Invoke(), "PracticeOpenCoach"));
                    row.Children.Add(ActionButton("打开学习档案", false, (_, _) => ArchiveRequested?.Invoke(), "PracticeOpenArchive"));
                    row.Children.Add(ActionButton("复制分析", false, (_, _) => CopyText(p.Analysis), "PracticeCopyAnalysis"));
                }
                break;
        }
        box.Children.Add(row);
        return box;
    }

    private static string DiagnosisText(PracticeRecord p)
    {
        var d = p.Diagnosis!;
        var lines = new List<string>
        {
            $"练习：{p.DisplayTitle}",
            $"得分：{d.Score} / 100（正确 {d.Correct} · 部分正确 {d.Partial} · 错误 {d.Wrong}）",
            $"诊断语：{d.Diagnosis}",
            "掌握程度排行：",
        };
        for (var i = 0; i < d.Mastery.Count; i++)
        {
            var row = d.Mastery[i];
            lines.Add($"{i + 1}. {row.Knowledge} {Math.Round(row.Mastery * 100)}%（{row.Level}，{row.Correct}/{row.Total} 题正确）");
        }
        return string.Join("\n", lines);
    }

    private void CopyText(string text)
    {
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
            SetStatus("已复制到剪贴板。");
        }
        catch (Exception)
        {
            SetStatus("剪贴板暂时被占用，请稍后再试。", true);
        }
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

    private async Task RunStageAsync(string stage)
    {
        var service = backend;
        var p = current;
        if (service == null || p == null || IsBusy || !HasModel) return;
        var ct = token;
        if (stage == "diagnose" && p.AnsweredCount == 0)
        {
            SetStatus("请先至少作答一道题再提交诊断。", true);
            return;
        }
        if (stage == "coach" && !p.HasDiagnosis)
        {
            SetStatus("请先完成诊断，再交给教练记忆分析。", true);
            return;
        }
        SaveStore(quiet: true);
        var (path, payload) = stage switch
        {
            "generate" => ("practice/generate", GeneratePayload(p)),
            "diagnose" => ("practice/diagnose", SubmissionPayload(p)),
            _ => ("practice/coach", CoachPayload(p)),
        };
        p.SetStageError(stage, "");
        runningStage = stage;
        runningJobId = "starting";
        jobCts?.Dispose();
        jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var jobToken = jobCts.Token;
        RenderRecord();
        SetStatus(stage switch
        {
            "generate" => "正在提交出题任务…",
            "diagnose" => "正在提交诊断任务…",
            _ => "正在把诊断结果交给教练记忆…",
        });

        try
        {
            var job = await service.PracticeSubmit(path, payload, jobToken);
            if (jobToken.IsCancellationRequested) return;
            runningJobId = job.Id;
            while (!jobToken.IsCancellationRequested)
            {
                await Task.Delay(450, jobToken);
                var snapshot = await service.Poll(job.Id, jobToken);
                if (jobToken.IsCancellationRequested || !ReferenceEquals(p, current)) return;
                if (snapshot.State == "completed")
                {
                    if (snapshot.Practice?.Result is not { } result)
                    {
                        Fail(p, stage, "模型未返回有效的练习数据，请重试。", true);
                        return;
                    }
                    ApplyResult(p, stage, result);
                    FinishRun();
                    SaveStore(quiet: true);
                    RefreshRows();
                    if (!ct.IsCancellationRequested) RenderRecord();
                    SetStatus(stage switch
                    {
                        "generate" => $"练习已生成，共 {p.Questions.Count} 题；点击「开始作答」逐题作答。",
                        "diagnose" => $"诊断完成，本次得分 {p.Diagnosis?.Score} 分；可把结果交给教练记忆分析。",
                        _ => "已交给教练记忆，教练分析已生成。",
                    });
                    RaiseTaskCompleted(p, stage, false);
                    return;
                }
                if (snapshot.State is "failed" or "cancelled")
                {
                    var message = snapshot.State == "cancelled" ? "本次任务已取消。" :
                        (string.IsNullOrWhiteSpace(snapshot.Error) ? "模型生成失败，请重试。" : snapshot.Error);
                    Fail(p, stage, message, snapshot.State == "failed");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            // Stopped manually by the student (not closing the whole window).
            if (ct.IsCancellationRequested || !ReferenceEquals(p, current)) return;
            Fail(p, stage, "已手动停止本次任务，可调整后重试。", notify: false);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(p, current)) return;
            var message = ex is ServiceError or HttpRequestException ? ex.Message : "提交失败：" + ex.Message;
            Fail(p, stage, message, true);
        }
    }

    private void Fail(PracticeRecord p, string stage, string message, bool isError = false, bool notify = true)
    {
        p.SetStageError(stage, message);
        FinishRun();
        SaveStore(quiet: true);
        RefreshRows();
        RenderRecord();
        SetStatus(message, isError);
        if (notify) RaiseTaskCompleted(p, stage, isError);
    }

    private void RaiseTaskCompleted(PracticeRecord p, string stage, bool isError)
    {
        var title = StageTitle(stage) + (isError ? "未完成" : "已完成");
        TaskCompleted?.Invoke("practice", title, isError, p.Id, stage);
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
        jobCts?.Dispose();
        jobCts = null;
    }

    private static void ApplyResult(PracticeRecord p, string stage, PracticeResult result)
    {
        switch (stage)
        {
            case "generate":
                p.Questions = (result.Questions ?? []).Select(ToQuestion).ToList();
                p.Answers = p.Questions.Select(_ => "").ToList();
                p.HintUsed = p.Questions.Select(_ => (bool?)null).ToList();
                p.Diagnosis = null;
                p.Handoff = null;
                p.Analysis = "";
                p.DiagnoseError = "";
                p.CoachError = "";
                break;
            case "diagnose":
                p.Diagnosis = ToDiagnosis(result);
                p.Handoff = null;
                p.Analysis = "";
                p.CoachError = "";
                break;
            default:
                p.Handoff = ToHandoff(result.Handoff);
                p.Analysis = result.Analysis ?? "";
                break;
        }
    }

    private static PracticeQuestion ToQuestion(PracticeQuestionInfo info) => new()
    {
        Id = info.Id,
        Type = info.Type,
        Stem = info.Stem,
        Options = [.. info.Options ?? []],
        Knowledge = info.Knowledge,
        Difficulty = info.Difficulty,
        Answer = info.Answer,
        Explanation = info.Explanation,
    };

    private static PracticeDiagnosis ToDiagnosis(PracticeResult result) => new()
    {
        Score = result.Score,
        Correct = result.Correct,
        Partial = result.Partial,
        Wrong = result.Wrong,
        Diagnosis = result.Diagnosis ?? "",
        Distribution = (result.Distribution ?? []).Select(row => new PracticeDistributionRow
        {
            Key = row.Key, Label = row.Label, Count = row.Count, Percent = row.Percent,
        }).ToList(),
        Mastery = (result.Mastery ?? []).Select(row => new PracticeMasteryRow
        {
            Knowledge = row.Knowledge, Mastery = row.Mastery, Level = row.Level, Correct = row.Correct, Total = row.Total,
        }).ToList(),
        Items = (result.Items ?? []).Select(item => new PracticeItem
        {
            Id = item.Id, Verdict = item.Verdict, VerdictLabel = item.VerdictLabel, Score = item.Score, Max = item.Max,
            Knowledge = item.Knowledge, ErrorType = item.ErrorType, Comment = item.Comment, Answer = item.Answer,
        }).ToList(),
    };

    private static PracticeHandoff ToHandoff(PracticeHandoffInfo? info) => info == null
        ? new PracticeHandoff()
        : new PracticeHandoff
        {
            Mistakes = info.Mistakes,
            Mastery = info.Mastery,
            Memories = info.Memories,
            Tasks = info.Tasks,
            Notes = [.. info.Notes ?? []],
        };

    // ---------------------------------------------------------------- request payloads

    private Dictionary<string, object> ModelPayload() => new() { ["model"] = ModelId, ["effort"] = Effort };

    /// <summary>Keep a field inside the backend's validation limits so a long paste never fails a step.</summary>
    private static string Fit(string text, int max)
    {
        var clean = (text ?? "").Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }

    private Dictionary<string, object> GeneratePayload(PracticeRecord p)
    {
        var payload = ModelPayload();
        payload["title"] = Fit(p.DisplayTitle, 80);
        payload["subject"] = Fit(p.Subject, 40);
        payload["grade"] = Fit(p.Grade, 40);
        payload["scope"] = Fit(p.Scope, 300);
        payload["format"] = Fit(p.Format, 300);
        payload["difficulty"] = Fit(p.Difficulty, 300);
        payload["notes"] = Fit(p.Notes, 2000);
        payload["count"] = p.Count;
        return payload;
    }

    private static Dictionary<string, object> QuestionPayload(PracticeQuestion q) => new()
    {
        ["id"] = q.Id,
        ["type"] = Fit(q.Type, 20),
        ["stem"] = Fit(q.Stem, 1200),
        ["options"] = q.Options.Take(6).Select(option => Fit(option, 300)).ToList(),
        ["knowledge"] = Fit(q.Knowledge, 40),
        ["difficulty"] = Fit(q.Difficulty, 20),
        ["answer"] = Fit(q.Answer, 1200),
        ["explanation"] = Fit(q.Explanation, 1200),
    };

    private Dictionary<string, object> SubmissionPayload(PracticeRecord p)
    {
        var payload = ModelPayload();
        payload["title"] = Fit(p.DisplayTitle, 80);
        payload["subject"] = Fit(p.Subject, 40);
        payload["questions"] = p.Questions.Select(QuestionPayload).ToList();
        var answers = new List<Dictionary<string, object>>();
        for (var i = 0; i < p.Questions.Count; i++)
        {
            var q = p.Questions[i];
            // 提交这一刻把本次作答界面的明确观察写下来：打开过提示=true；本次界面未打开=false。
            // 旧记录/其他入口的既有证据没有这个字段，仍然是“未记录”，不会走到这里被补成 false。
            EnsureHint(p, i);
            if (p.HintUsed[i] is null) p.HintUsed[i] = false;
            answers.Add(new Dictionary<string, object>
            {
                ["id"] = q.Id,
                ["answer"] = Fit(AnswerAt(p, i), 2000),
                ["hintUsed"] = p.HintUsed[i] == true,
            });
        }
        payload["answers"] = answers;
        return payload;
    }

    private Dictionary<string, object> CoachPayload(PracticeRecord p)
    {
        var payload = SubmissionPayload(p);
        var d = p.Diagnosis!;
        payload["diagnosis"] = new Dictionary<string, object>
        {
            ["diagnosis"] = d.Diagnosis,
            ["items"] = d.Items.Select(item => new Dictionary<string, object>
            {
                ["id"] = item.Id,
                ["verdict"] = item.Verdict,
                ["score"] = item.Score,
                ["max"] = item.Max,
                ["errorType"] = item.ErrorType,
                ["comment"] = item.Comment,
            }).ToList(),
        };
        return payload;
    }

    // ---------------------------------------------------------------- responsive layout

    /// <summary>
    /// The standalone student workbench can be docked beside the file drawer at ~300 DIP wide.
    /// Chrome switches once per threshold (never rebuilds forms), while the stage pages re-flow
    /// inside ApplyBodyLayout based on the real body width. Wide layouts are the original ones.
    /// </summary>
    private void ApplyResponsiveLayout()
    {
        if (!IsInitialized) return;
        var width = ActualWidth;
        if (width <= 0) return;
        ApplyWelcomeLayout(width);
        ApplyCreateLayout(width);
        var compact = width < CompactWidth;
        if (compactChrome == compact) return;
        compactChrome = compact;

        HeaderPanel.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        if (compact)
        {
            HeaderSub.VerticalAlignment = VerticalAlignment.Top;
            HeaderSub.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            HeaderSub.VerticalAlignment = VerticalAlignment.Bottom;
            HeaderSub.Margin = new Thickness(12, 0, 0, 6);
        }

        // Footer: wide = status left + buttons right on one line; compact = wrapping status on top and a
        // WrapPanel of model/back buttons below so both stay reachable at full size.
        DockPanel.SetDock(FooterActions, compact ? Dock.Bottom : Dock.Right);
        FooterActions.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(14, 0, 0, 0);
        FooterActions.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        PracticeStatus.TextWrapping = compact ? TextWrapping.Wrap : TextWrapping.NoWrap;
        PracticeStatus.TextTrimming = compact ? TextTrimming.None : TextTrimming.CharacterEllipsis;

        ApplyRecordLayout(compact);
    }

    private int welcomeColumns;

    private void ApplyWelcomeLayout(double viewWidth)
    {
        var bodyWidth = Math.Max(200, Math.Min(700, viewWidth - 36));
        if (double.IsNaN(WelcomeBody.Width) || Math.Abs(WelcomeBody.Width - bodyWidth) > 0.5) WelcomeBody.Width = bodyWidth;
        WelcomeTitle.FontSize = bodyWidth < 440 ? 21 : 25;
        var columns = bodyWidth < 440 ? 1 : bodyWidth < 688 ? 2 : 4;
        if (welcomeColumns == columns) return;
        welcomeColumns = columns;
        StepsGrid.Rows = (4 + columns - 1) / columns;
        StepsGrid.Columns = columns;
        var steps = new[] { StepOne, StepTwo, StepThree, StepFour };
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i].Margin = columns switch
            {
                4 => i == 0 ? new Thickness(0, 0, 6, 0) : i == 3 ? new Thickness(6, 0, 0, 0) : new Thickness(6, 0, 6, 0),
                2 => new Thickness(i % 2 == 0 ? 0 : 4, 0, i % 2 == 0 ? 4 : 0, i < 2 ? 8 : 0),
                _ => new Thickness(0, 0, 0, i < 3 ? 8 : 0),
            };
        }
    }

    private bool? createStacked;

    private void ApplyCreateLayout(double viewWidth)
    {
        var target = Math.Max(200, Math.Min(590, viewWidth - 28));
        if (double.IsNaN(CreateBody.Width) || Math.Abs(CreateBody.Width - target) > 0.5) CreateBody.Width = target;
        var stack = target < 400;
        if (createStacked == stack) return;
        createStacked = stack;
        CreateMetaGrid.ColumnDefinitions.Clear();
        CreateMetaGrid.RowDefinitions.Clear();
        CreateMetaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (stack)
        {
            CreateMetaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CreateMetaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(CreateSubjectField, 0);
            Grid.SetRow(CreateSubjectField, 0);
            CreateSubjectField.Margin = new Thickness(0);
            Grid.SetColumn(CreateGradeField, 0);
            Grid.SetRow(CreateGradeField, 1);
            CreateGradeField.Margin = new Thickness(0, 10, 0, 0);
        }
        else
        {
            CreateMetaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CreateMetaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            CreateMetaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(CreateSubjectField, 0);
            Grid.SetRow(CreateSubjectField, 0);
            CreateSubjectField.Margin = new Thickness(0);
            Grid.SetColumn(CreateGradeField, 2);
            Grid.SetRow(CreateGradeField, 0);
            CreateGradeField.Margin = new Thickness(0);
        }
    }

    private void ApplyRecordLayout(bool compact)
    {
        RecordLayout.ColumnDefinitions.Clear();
        RecordLayout.RowDefinitions.Clear();
        if (compact)
        {
            // Narrow workbench: record list on top (internally scrolling, capped height) and the whole
            // record page below; the outer scroller keeps every stage/body/footer control reachable at
            // small window heights. Widths come from the viewport, so nothing is clipped horizontally.
            RecordLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            RecordLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RecordLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
            RecordLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(RecordListPane, 0);
            Grid.SetRow(RecordListPane, 0);
            Grid.SetColumn(RecordWorkPane, 0);
            Grid.SetRow(RecordWorkPane, 2);
            RecordListPane.MaxHeight = 190;
            RecordScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            // Original 218 / 12 / * split; the stage body keeps its own internal vertical scroll.
            RecordLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(218) });
            RecordLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            RecordLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            RecordLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(RecordListPane, 0);
            Grid.SetRow(RecordListPane, 0);
            Grid.SetColumn(RecordWorkPane, 2);
            Grid.SetRow(RecordWorkPane, 0);
            RecordListPane.MaxHeight = double.PositiveInfinity;
            RecordScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }
        RecordMeta.TextWrapping = compact ? TextWrapping.Wrap : TextWrapping.NoWrap;
        RecordMeta.TextTrimming = compact ? TextTrimming.None : TextTrimming.CharacterEllipsis;
    }

    private void ApplyStageColumns()
    {
        var width = StageStrip.ActualWidth;
        if (width <= 0) return;
        // 4 stages stay visible: 4 columns when wide, 2x2 at workbench widths, one column when tiny.
        var columns = width >= 520 ? 4 : width >= 246 ? 2 : 1;
        if (columns == stageColumns) return;
        stageColumns = columns;
        var factory = new FrameworkElementFactory(typeof(UniformGrid));
        factory.SetValue(UniformGrid.ColumnsProperty, columns);
        factory.SetValue(UniformGrid.RowsProperty, (4 + columns - 1) / columns);
        StageStrip.ItemsPanel = new ItemsPanelTemplate { VisualTree = factory };
    }

    private void ApplyBodyLayout()
    {
        var width = StageHost.ActualWidth;
        if (width <= 0) return;
        var generateCompact = width < 520;
        var diagnoseStacked = width < 640;
        var pieOuter = diagnoseStacked ? width : width - 242;
        // 168 chart + 16 gap + 170 legend = 354 needed inside the pie card (its padding/border take 30).
        var pieStacked = pieOuter < 384;
        var masteryCompact = width < 560;
        var key = (generateCompact ? 1 : 0) | (diagnoseStacked ? 2 : 0) | (pieStacked ? 4 : 0) | (masteryCompact ? 8 : 0);
        if (key == bodyLayoutKey) return;
        bodyLayoutKey = key;
        if (generateRow != null) ApplyGenerateLayout(generateCompact);
        if (diagnoseTop != null || diagnosePieGrid != null) ApplyDiagnoseLayout(diagnoseStacked, pieStacked, masteryCompact);
    }

    private void ApplyGenerateLayout(bool compact)
    {
        var row = generateRow;
        var fields = generateFields;
        if (row == null || fields == null) return;
        row.ColumnDefinitions.Clear();
        row.RowDefinitions.Clear();
        if (compact)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < fields.Count; i++)
            {
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(fields[i], 0);
                Grid.SetRow(fields[i], i);
                fields[i].Margin = i < fields.Count - 1 ? new Thickness(0, 0, 0, 10) : new Thickness(0);
            }
        }
        else
        {
            // Original 1.2* / 10 / 1.2* / 10 / 1.2* / 10 / 84 columns.
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var columns = new[] { 0, 2, 4, 6 };
            for (var i = 0; i < fields.Count && i < columns.Length; i++)
            {
                Grid.SetColumn(fields[i], columns[i]);
                Grid.SetRow(fields[i], 0);
                fields[i].Margin = new Thickness(0);
            }
        }
    }

    private void ApplyDiagnoseLayout(bool stacked, bool pieStacked, bool masteryCompact)
    {
        if (diagnoseTop is { } top && diagnoseScore is { } score && diagnosePieCard is { } pie)
        {
            top.ColumnDefinitions.Clear();
            top.RowDefinitions.Clear();
            if (stacked)
            {
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                top.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
                top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(score, 0);
                Grid.SetRow(score, 0);
                Grid.SetColumn(pie, 0);
                Grid.SetRow(pie, 2);
            }
            else
            {
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(score, 0);
                Grid.SetRow(score, 0);
                Grid.SetColumn(pie, 2);
                Grid.SetRow(pie, 0);
            }
        }
        if (diagnosePieGrid is { } pieGrid && diagnoseChart is { } chart && diagnoseLegend is { } legend)
        {
            pieGrid.ColumnDefinitions.Clear();
            pieGrid.RowDefinitions.Clear();
            if (pieStacked)
            {
                // Chart above a full-width legend when 168 + 170 + padding no longer fits.
                pieGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pieGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                pieGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                chart.HorizontalAlignment = HorizontalAlignment.Center;
                chart.Margin = new Thickness(0, 0, 0, 10);
                Grid.SetColumn(chart, 0);
                Grid.SetRow(chart, 0);
                legend.HorizontalAlignment = HorizontalAlignment.Stretch;
                legend.MinWidth = 0;
                Grid.SetColumn(legend, 0);
                Grid.SetRow(legend, 1);
            }
            else
            {
                pieGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pieGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pieGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                chart.HorizontalAlignment = HorizontalAlignment.Stretch;
                chart.Margin = new Thickness(0, 0, 16, 0);
                Grid.SetColumn(chart, 0);
                Grid.SetRow(chart, 0);
                legend.HorizontalAlignment = HorizontalAlignment.Stretch;
                legend.MinWidth = 170;
                Grid.SetColumn(legend, 1);
                Grid.SetRow(legend, 0);
            }
        }
        foreach (var apply in masteryLayouts) apply(masteryCompact);
    }

    // ---------------------------------------------------------------- field helpers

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

    private static TextBlock FieldLabel(string text) => Label(text, 11.5, FontWeights.SemiBold, Muted, wrap: true).WithMargin(0, 5, 0, 3);

    private static Border FormCard() => new()
    {
        Background = Freeze(247, 250, 250), BorderBrush = Line, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 0, 0, 8),
    };

    private static Border EmptyHint(string text) => new()
    {
        Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), MinHeight = 150,
        Child = new TextBlock
        {
            Text = text, FontSize = 13.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(24), LineHeight = 22,
        },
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

    private static Border Badge(string text, Brush foreground, Brush background) => new()
    {
        Background = background, CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = foreground, FontWeight = FontWeights.SemiBold },
    };

    private static Border Chip(string text) => new()
    {
        Background = PaleTeal, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock { Text = text, FontSize = 12, Foreground = Teal, FontWeight = FontWeights.SemiBold },
    };

    private static DockPanel CardHeader(string title)
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        dock.Children.Add(Label(title, 12, FontWeights.SemiBold, Teal, wrap: true).Center());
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

    private static TextBox InputBox(string value, bool multiline, double height, Action<string> onChange, string label, string automationId,
        int maxLength = 8000)
    {
        var box = new TextBox
        {
            Text = value, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12.5,
            Padding = new Thickness(8, 5, 8, 5), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, MaxLength = maxLength,
            AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Height = height, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
        box.SetResourceReference(FrameworkElement.StyleProperty, "FieldTextBox");
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetAutomationId(box, automationId);
        box.TextChanged += (_, _) => onChange(box.Text);
        return box;
    }

    private static StackPanel ColumnField(int column, string label, TextBox box)
    {
        var stack = new StackPanel();
        stack.Children.Add(FieldLabel(label));
        stack.Children.Add(box);
        Grid.SetColumn(stack, column);
        return stack;
    }

    private Border QuestionCard(PracticeQuestion q, int index, bool withOptions)
    {
        var card = new Border
        {
            Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 7),
        };
        AutomationProperties.SetAutomationId(card, $"PracticeQuestion_{q.Id}");
        if (locateHighlightKey == q.Id + ":" + (index + 1))
        {
            card.BorderBrush = SoftTeal;
            card.BorderThickness = new Thickness(2);
            card.Background = PaleTeal;
            AutomationProperties.SetName(card, $"已定位：第 {index + 1} 题");
        }
        var stack = new StackPanel();
        var head = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        head.Children.Add(Label($"第 {index + 1} 题", 12.5, FontWeights.SemiBold).WithMargin(0, 0, 8, 0).Center());
        head.Children.Add(Badge(q.TypeLabel, Teal, PaleTeal));
        head.Children.Add(Badge(q.Difficulty, Muted, Mist));
        head.Children.Add(Badge(q.Knowledge, Amber, PaleAmber));
        var reference = ActionButton("引用此题问教练", false, (_, _) => ReferenceQuestionClick(index + 1), $"PracticeQuestionReference_{q.Id}");
        reference.Margin = new Thickness(4, 0, 0, 0);
        reference.Padding = new Thickness(8, 2, 8, 2);
        head.Children.Add(reference);
        head.Children.Add(QuestionBookmarkButton(q, index));
        stack.Children.Add(head);
        stack.Children.Add(new MarkdownView { Text = q.Stem, Compact = true, FontSize = 14, Margin = new Thickness(0, 0, 0, 4) });
        if (withOptions)
            foreach (var option in q.Options)
                stack.Children.Add(Label(option, 12.5, foreground: Ink, wrap: true).WithMargin(4, 0, 0, 2));
        card.Child = stack;
        return card;
    }

    // —— 4A 逐题永久书签 + 从「近期」精确定位回原练习原题 ——

    private static string JsonText(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int JsonInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private bool QuestionBookmarked(string recordId, int number) => bookmarkIds.ContainsKey((recordId, number));

    private Button QuestionBookmarkButton(PracticeQuestion q, int index)
    {
        var recordId = current?.Id ?? "";
        var number = index + 1;
        var marked = QuestionBookmarked(recordId, number);
        var button = ActionButton(marked ? "已书签" : "书签", false, (_, _) => ToggleQuestionBookmark(number), $"PracticeBookmark_{q.Id}");
        button.Margin = new Thickness(4, 0, 0, 0);
        button.Padding = new Thickness(8, 2, 8, 2);
        AutomationProperties.SetName(button, (marked ? "移除书签：" : "书签：") + $"第 {number} 题");
        return button;
    }

    /// <summary>从「近期」打开一条练习书签：打开对应练习记录并定位到签下的那道题。</summary>
    internal bool OpenAt(Backend service, CancellationToken lifetimeToken, string recordId, int questionNo, string? modelId = null, string? effort = null)
    {
        if (string.IsNullOrWhiteSpace(recordId) || questionNo < 1) return false;
        if (!new PracticeStore(service.AccountRoot).Load().Any(p => p.Id == recordId)) return false;
        locateHighlightKey = "";
        // Open() 内部的 Close() 会清空 pending 定位，所以先打开记录，再挂上定位。
        Open(service, lifetimeToken, modelId, effort, recordId);
        pendingLocateRecordId = recordId;
        pendingLocateQuestionNo = questionNo;
        ApplyPendingLocate();
        return true;
    }

    private void ApplyPendingLocate()
    {
        if (pendingLocateRecordId.Length == 0 || current == null || current.Id != pendingLocateRecordId) return;
        var number = pendingLocateQuestionNo;
        pendingLocateRecordId = "";
        pendingLocateQuestionNo = 0;
        if (number < 1 || number > current.Questions.Count)
        {
            locateHighlightKey = "";
            SetStatus("原练习中已找不到这道题；书签已失效，不再显示原题内容。", true);
            return;
        }
        var q = current.Questions[number - 1];
        locateHighlightKey = q.Id + ":" + number;
        selectedStage = current.HasDiagnosis && (current.Diagnosis?.Items?.Count ?? 0) >= number
            ? "diagnose"
            : current.HasQuestions ? "submit" : "generate";
        SaveStore(quiet: true);
        BindRecords(current.Id);
        ShowRecordPanel();
        RenderRecord();
        var cardId = (selectedStage == "diagnose" ? "PracticeReview_" : "PracticeQuestion_") + q.Id;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!opened || current == null) return;
            var card = FindByAutomationId(this, cardId);
            card?.BringIntoView();
        }), DispatcherPriority.Loaded);
    }

    private static FrameworkElement? FindByAutomationId(DependencyObject root, string automationId)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && AutomationProperties.GetAutomationId(fe) == automationId) return fe;
            var found = FindByAutomationId(child, automationId);
            if (found != null) return found;
        }
        return null;
    }

    private async Task RefreshBookmarksAsync()
    {
        if (backend == null) return;
        try
        {
            var json = await backend.Round2Request(HttpMethod.Get, "round2/bookmarks", null, CancellationToken.None);
            bookmarkIds.Clear();
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    if (JsonText(it, "targetKind") != "practice" || JsonText(it, "state") != "active") continue;
                    var no = JsonInt(it, "questionNo");
                    var id = JsonText(it, "id");
                    var target = JsonText(it, "targetId");
                    if (no > 0 && id.Length > 0 && target.Length > 0) bookmarkIds[(target, no)] = id;
                }
            }
            if (opened && IsVisible && current != null && runningStage == null) RenderStageHost();
        }
        catch (Exception)
        {
            // 书签读取失败不影响练习本身；按钮保持未标记状态，写操作时再提示。
        }
    }

    private async void ToggleQuestionBookmark(int number)
    {
        if (bookmarkBusy || current == null || backend == null) return;
        var record = current;
        if (number < 1 || number > record.Questions.Count) return;
        var q = record.Questions[number - 1];
        var key = (record.Id, number);
        bookmarkBusy = true;
        try
        {
            if (bookmarkIds.TryGetValue(key, out var existing) && existing.Length > 0)
            {
                await backend.Round2Request(HttpMethod.Delete, "round2/bookmarks/" + Uri.EscapeDataString(existing), null, CancellationToken.None);
                bookmarkIds.Remove(key);
                SetStatus($"已取消第 {number} 题的书签。");
            }
            else
            {
                var stem = q.Stem ?? "";
                var preview = stem.Length > 120 ? stem[..120] : stem;
                var body = new Dictionary<string, object?>
                {
                    ["targetKind"] = "practice",
                    ["targetId"] = record.Id,
                    ["questionNo"] = number,
                    ["title"] = record.DisplayTitle,
                    ["subject"] = record.Subject,
                    ["topic"] = q.Knowledge,
                    ["preview"] = preview,
                    ["positionLabel"] = $"练习第 {number} 题",
                };
                var json = await backend.Round2Request(HttpMethod.Post, "round2/bookmarks", body, CancellationToken.None);
                var id = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("item", out var item) ? JsonText(item, "id") : "";
                if (id.Length > 0) bookmarkIds[key] = id;
                SetStatus($"已把第 {number} 题加入书签，可在「近期」里再次定位。");
            }
            BookmarksChanged?.Invoke();
            if (opened && ReferenceEquals(current, record)) RenderStageHost();
        }
        catch (Exception ex)
        {
            SetStatus("书签操作失败：" + ex.Message, true);
        }
        finally
        {
            bookmarkBusy = false;
        }
    }

    private async Task NotifyPracticeTargetsDeletedAsync(string recordId)
    {
        if (backend == null || recordId.Length == 0) return;
        try
        {
            await backend.Round2Request(HttpMethod.Post, "round2/bookmarks/targets/delete",
                new Dictionary<string, object?> { ["targetKind"] = "practice", ["targetId"] = recordId }, CancellationToken.None);
        }
        catch (Exception)
        {
            // 服务端不可达时由欢迎区刷新时再对齐；本机已删除的记录不会再被打开。
        }
        foreach (var key in bookmarkIds.Keys.Where(k => k.RecordId == recordId).ToList()) bookmarkIds.Remove(key);
        if (pendingLocateRecordId == recordId) { pendingLocateRecordId = ""; pendingLocateQuestionNo = 0; }
        BookmarksChanged?.Invoke();
    }

    private static FrameworkElement AnswerLine(string title, string text, Brush color)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var head = Label(title, 11.5, FontWeights.SemiBold, Muted);
        head.VerticalAlignment = VerticalAlignment.Top;
        head.Margin = new Thickness(0, 2, 0, 0);
        var body = new TextBlock
        {
            Text = text, FontSize = 12.5, Foreground = color, TextWrapping = TextWrapping.Wrap, LineHeight = 20,
        };
        Grid.SetColumn(body, 1);
        grid.Children.Add(head);
        grid.Children.Add(body);
        return grid;
    }

    private static FrameworkElement MarkdownLine(string title, string markdown)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var head = Label(title, 11.5, FontWeights.SemiBold, Muted);
        head.VerticalAlignment = VerticalAlignment.Top;
        head.Margin = new Thickness(0, 2, 0, 0);
        var body = new MarkdownView { Text = markdown, Compact = true, FontSize = 12.5 };
        Grid.SetColumn(body, 1);
        grid.Children.Add(head);
        grid.Children.Add(body);
        return grid;
    }
}
