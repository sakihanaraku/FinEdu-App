using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>
/// AI 学习空间：学生三动作同一会话 / 教师独立课题四入口。
/// 会话与整理本各自使用独立加密库；本窗口只通过 StudioApi 访问新接口，不改变经典主流程。
/// </summary>
public partial class StudioWindow : Window
{
    private readonly StudioApi _api;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _isStudent;
    private readonly string _roleLabel;
    private readonly string[] _actions;
    private readonly List<RadioButton> _actionButtons = new();
    private readonly Dictionary<string, string> _actionLabels = new();
    private string _currentAction;

    private bool _started;
    private bool _busy;
    private bool _opening;
    private bool _appClosing;
    private bool _stopRequested;
    private bool _closed;
    private bool _suppressActionEvent;
    private string _activeJobId = "";
    private StudioTurn? _pendingTurn;
    private NotebookWindow? _notebook;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _requestedAction;
    private string? _requestedSessionId;
    private bool _requestedNewSession;

    // Current thread.
    private StudioSessionSummary? _current;
    private List<StudioTurn> _turns = new();
    private int _turnPage = 1;
    private bool _hasOlderTurns;
    private string? _highlightTurnId;
    private string? _highlightMessageId;

    // Session history.
    private readonly List<StudioSessionSummary> _sessions = new();
    private int _sessionPage = 1;
    private bool _hasMoreSessions;
    private string _sessionQuery = "";
    private readonly HashSet<string> _expandedSessions = new();
    private readonly Dictionary<string, SessionTurns> _sessionTurnCache = new();

    // Composer state.
    private string? _quote;
    private string? _followUpTurnId;
    private StudioContextItem? _contextItem;
    private CoachAccess _coachAccess = CoachAccess.Ask;
    private string? _pendingPermissionPrompt;
    private readonly List<StudioAttachmentInfo> _pendingAttachments = new();
    private List<StudioAttachmentInfo>? _sentAttachments;
    private bool _attachBusy;
    private string? _pendingDraftJobId;
    private List<ArchiveDraft> _pendingDrafts = new();
    private bool _draftBusy;
    private DeliveryPackage? _deliveryPackage;
    private bool _deliveryBusy;
    private readonly Dictionary<string, string> _selectedByTurn = new();
    private readonly Dictionary<string, MarkdownView> _turnViews = new();
    private readonly Dictionary<string, Button> _quoteButtons = new();
    private readonly Dictionary<string, Button> _saveButtons = new();
    private readonly Dictionary<string, Button> _followButtons = new();
    private readonly Dictionary<string, Button> _retryButtons = new();
    private readonly Dictionary<string, Button> _suggestionButtons = new();
    private readonly Dictionary<string, Border> _suggestionPanels = new();
    private readonly HashSet<string> _dismissedSuggestions = new();
    private string _visibleSuggestionMessageId = "";
    private string _visibleSuggestionTurnId = "";

    private sealed class SessionTurns
    {
        public List<StudioTurn> Items { get; set; } = new();
        public int Page { get; set; } = 1;
        public bool HasMore { get; set; }
    }

    private sealed record EffortOption(string Key, string Label);

    internal event Action? ClosedByUser;
    internal bool IsUsable => !_closed && !_appClosing;
    internal bool IsSending => _busy || _opening;

    internal StudioWindow(StudioApi api, string? initialAction = null, string? initialSessionId = null, bool startNew = false,
        CoachAccess coachAccess = CoachAccess.Ask)
    {
        _api = api;
        _isStudent = api.IsStudent;
        _coachAccess = coachAccess;
        _roleLabel = _isStudent ? "学生" : "教师";
        _actions = _isStudent
            ? new[] { "coach", "practice", "review" }
            : new[] { "discussion", "design", "exercise", "feedback" };
        _currentAction = _actions[0];
        if (initialAction != null && _actions.Contains(initialAction)) _currentAction = initialAction;
        _requestedAction = initialAction != null && _actions.Contains(initialAction) ? initialAction : null;
        _requestedSessionId = initialSessionId;
        _requestedNewSession = startNew;
        _actionLabels["coach"] = "学习教练";
        _actionLabels["practice"] = "练习生成";
        _actionLabels["review"] = "作业点评";
        _actionLabels["discussion"] = "备课讨论";
        _actionLabels["design"] = "备课设计";
        _actionLabels["exercise"] = "练习生成";
        _actionLabels["feedback"] = "作业点评";
        InitializeComponent();
        BuildActionButtons();
        ConfigureRoleUi();
        _initializedUi = true;
        ApplyActionUi();
        UpdateHeaderUi();
        UpdateComposerState();
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private bool _initializedUi;

    private void ConfigureRoleUi()
    {
        BrandSubtitle.Text = _isStudent ? "学生学习空间 · 三动作同一会话" : "教师备课空间 · 独立课题四入口";
        AccountText.Text = $"{(string.IsNullOrWhiteSpace(_api.Username) ? "当前账户" : _api.Username)} · {_roleLabel}";
        NotebookButton.Visibility = _isStudent ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.Content = _isStudent ? "导出学习对话" : "导出备课对话";
        ExportButton.ToolTip = _isStudent ? "导出学习教练对话（本地 Word / Markdown）" : "导出备课讨论（本地 Word / Markdown）";
        if (!_isStudent)
        {
            EmptyTip2.Text = "· 回答生成后，在回答中划选文字可“引用选中”，作为本轮追问的参考。";
            EmptyTip3.Text = "· 引用只在当前课题内生效；针对结果追问时只附带该结果的必要上下文，不发送整个课题历史。";
        }
    }

    private void BuildActionButtons()
    {
        foreach (var action in _actions)
        {
            var rb = new RadioButton
            {
                Content = _actionLabels[action],
                Style = (Style)FindResource("SAction"),
                GroupName = "StudioActions",
                Tag = action
            };
            AutomationProperties.SetAutomationId(rb, "StudioAction_" + action);
            AutomationProperties.SetName(rb, "动作：" + _actionLabels[action]);
            rb.Checked += ActionChecked;
            _actionButtons.Add(rb);
            ActionPanel.Children.Add(rb);
        }
        _suppressActionEvent = true;
        (_actionButtons.FirstOrDefault(button => (string)button.Tag == _currentAction) ?? _actionButtons[0]).IsChecked = true;
        _suppressActionEvent = false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        _opening = true;
        UpdateComposerState();
        try
        {
            // Offline keeps the classic local Q&A path; Studio only reads local history/notebook.
            if (!_api.IsOffline) await LoadModelsAsync();
            await LoadSessionsAsync();
            var requestedOpened = false;
            if (!string.IsNullOrWhiteSpace(_requestedSessionId))
            {
                var requested = _requestedSessionId;
                _requestedSessionId = null;
                _opening = false;
                requestedOpened = await OpenSessionAsync(requested);
                _opening = true;
            }
            // A requested session must stay on screen after it opens. The blank draft is only for a
            // new-thread request or when nothing could be opened.
            if (!requestedOpened)
            {
                if (!_requestedNewSession && _sessions.Count > 0)
                {
                    _opening = false;
                    await OpenSessionAsync(_sessions[0].Id);
                }
                else
                {
                    StartDraft(clearPrompt: true, clearNotice: false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex) { ShowNotice(ex.Message, error: true); }
        catch (Exception)
        {
            ShowNotice("无法加载 AI 学习空间，请检查本地服务后重试。", error: true);
        }
        finally
        {
            if (_requestedAction != null)
            {
                var action = _requestedAction;
                _requestedAction = null;
                SelectAction(action, clearFollowUp: false);
            }
            _requestedNewSession = false;
            _opening = false;
            UpdateComposerState();
            UpdateHeaderUi();
            UpdateEmptyState();
            UpdateAttachmentUi();
            if (_api.IsOffline && string.IsNullOrEmpty(StatusText.Text))
                ShowNotice("离线授权：可查阅本机历史与整理本；生成请返回主界面使用经典本地问答。");
            _ready.TrySetResult();
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy && !_appClosing)
        {
            // Keep the generation alive in the background; reopening the window shows the result.
            e.Cancel = true;
            Hide();
            return;
        }
        if (!_busy)
        {
            try { _lifetime.Cancel(); } catch { }
        }
        _notebook?.CloseForApp();
        _notebook = null;
        CleanupPendingAttachments();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _notebook?.CloseForApp();
        _notebook = null;
        ClosedByUser?.Invoke();
    }

    /// <summary>Called by MainWindow when the app is really exiting.</summary>
    internal void CloseForApp()
    {
        _appClosing = true;
        try { _lifetime.Cancel(); } catch { }
        var jobId = _activeJobId;
        if (_busy && jobId.Length > 0)
        {
            _ = Task.Run(async () =>
            {
                try { await _api.CancelJobAsync(jobId).ConfigureAwait(false); } catch { }
            });
        }
        _notebook?.CloseForApp();
        _notebook = null;
        try { if (IsLoaded) Close(); } catch { }
    }

    internal void ShowFromMain()
    {
        if (_closed || _appClosing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Main-window mode tab or "new task": reuse the one Studio window and switch action.</summary>
    internal void OpenActionFromMain(string action)
    {
        if (!_actions.Contains(action)) action = _actions[0];
        ShowFromMain();
        if (!_ready.Task.IsCompleted)
        {
            _requestedAction = action;
            return;
        }
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再切换动作。", error: true);
            return;
        }
        SelectAction(action, clearFollowUp: true);
        ShowNotice("已切换到「" + ActionLabel(action) + "」，仍在当前会话中。");
    }

    /// <summary>Start a blank Studio thread from the original "新建任务" entry.</summary>
    internal void NewSessionFromMain(string? action)
    {
        if (action != null && _actions.Contains(action)) _requestedAction = action;
        ShowFromMain();
        if (!_ready.Task.IsCompleted)
        {
            _requestedNewSession = true;
            return;
        }
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再新建会话。", error: true);
            return;
        }
        if (_requestedAction != null)
        {
            var requested = _requestedAction;
            _requestedAction = null;
            SelectAction(requested, clearFollowUp: false);
        }
        StartDraft(clearPrompt: true, clearNotice: true);
        PromptBox.Focus();
        ShowNotice("已新建空白会话；发送第一条问题后保存到历史。");
    }

    /// <summary>Open a session chosen in the main-window history list.</summary>
    internal async Task OpenSessionFromMainAsync(string sessionId)
    {
        ShowFromMain();
        await _ready.Task;
        if (_closed || _appClosing) return;
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再切换会话。", error: true);
            return;
        }
        if (_current?.Id == sessionId)
        {
            PromptBox.Focus();
            return;
        }
        await OpenSessionAsync(sessionId, clearPrompt: true);
    }

    /// <summary>Open the Studio window (if needed) and jump to the source turn saved in the notebook.</summary>
    internal async Task<bool> OpenSourceFromMainAsync(string sessionId, string turnId, string? messageId)
    {
        ShowFromMain();
        await _ready.Task;
        if (_closed || _appClosing) return false;
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再回到原对话。", error: true);
            return false;
        }
        return await NavigateToSourceAsync(sessionId, turnId, messageId);
    }

    /// <summary>
    /// Accepts a prompt typed in the original main composer and sends it inside the current Studio
    /// thread (or the blank draft opened from "new task"). Returns true once the turn was accepted
    /// by the backend, so the caller may clear its input and keep the persisted history in sync.
    /// </summary>
    internal async Task<bool> SendFromMainAsync(string action, string prompt,
        IReadOnlyList<StudioAttachmentInfo>? attachments = null, CoachAccess? access = null,
        string? modelId = null, string? effort = null)
    {
        if (_closed || _appClosing) return false;
        ShowFromMain();
        await _ready.Task;
        if (_closed || _appClosing) return false;
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再从主界面发送。", error: true);
            return false;
        }
        if (_api.IsOffline)
        {
            ShowNotice("离线模式仅支持经典本机问答；AI 学习空间生成需要联网登录。你仍可查看本地历史与整理本。", error: true);
            return false;
        }
        if (!_actions.Contains(action)) action = _currentAction;
        if (action != _currentAction) SelectAction(action, clearFollowUp: true);
        // Carry the model the user picked in the original composer when Studio offers it; otherwise
        // keep Studio's own selection so a model switch never silently changes another window.
        if (!string.IsNullOrWhiteSpace(modelId) && ModelBox.ItemsSource is IEnumerable<ModelInfo> models)
        {
            var wanted = models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
            if (wanted != null && !ReferenceEquals(ModelBox.SelectedItem, wanted))
                ModelBox.SelectedItem = wanted;
            if (!string.IsNullOrWhiteSpace(effort) && EffortBox.ItemsSource is IEnumerable<EffortOption> options &&
                options.Any(o => o.Key == effort))
                EffortBox.SelectedValue = effort;
        }
        // The main composer never displays Studio's quote/follow-up chips, so do not attach hidden state.
        _quote = null;
        _followUpTurnId = null;
        if (access is { } granted)
        {
            _coachAccess = granted;
            PermissionPanel.Visibility = Visibility.Collapsed;
            _pendingPermissionPrompt = null;
        }
        HashSet<string>? handoffIds = null;
        if (attachments != null)
        {
            handoffIds = attachments.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            // Unsent Studio chips are replaced by this handoff; release them so retries never leak uploads.
            var replaced = _pendingAttachments.ToList();
            _pendingAttachments.Clear();
            _pendingAttachments.AddRange(attachments);
            await DiscardQuietlyAsync(replaced);
        }
        UpdateAttachmentUi();
        PromptBox.Text = prompt;
        PromptBox.CaretIndex = PromptBox.Text.Length;
        UpdateComposerState();
        var accepted = await SendAsync();
        // A pre-turn rejection (invalid request, server unavailable) leaves the uploaded handoff chips
        // pending; release them so the main composer can keep the original files and retry cleanly.
        if (!accepted && handoffIds is { Count: > 0 } && !_closed && !_appClosing && !_busy && !_opening &&
            _pendingAttachments.Count > 0 && _pendingAttachments.All(a => handoffIds.Contains(a.Id)))
            await ClearPendingAttachmentsAsync("未发送的附件已撤回，可从主界面重试。");
        return accepted;
    }

    private void BackClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _visibleSuggestionMessageId.Length > 0)
        {
            DismissCurrentSuggestion();
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ models

    private async Task LoadModelsAsync()
    {
        try
        {
            var models = await _api.ModelsAsync(_lifetime.Token);
            ModelBox.ItemsSource = models;
            ModelBox.DisplayMemberPath = "Name";
            if (models.Length > 0)
            {
                ModelBox.SelectedIndex = 0;
            }
            else
            {
                EffortBox.ItemsSource = null;
                ShowNotice("还没有可用模型，请先返回主界面完成模型设置。", error: true);
            }
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex)
        {
            ModelBox.ItemsSource = null;
            ShowNotice("模型列表加载失败：" + ex.Message, error: true);
        }
        catch (Exception)
        {
            ModelBox.ItemsSource = null;
            ShowNotice("模型列表加载失败，请检查本地服务或网络连接。", error: true);
        }
    }

    private void ModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initializedUi) return;
        var model = ModelBox.SelectedItem as ModelInfo;
        if (model == null)
        {
            EffortBox.ItemsSource = null;
            EffortBox.IsEnabled = false;
            return;
        }
        var options = model.Levels.Length == 0
            ? new List<EffortOption> { new("none", "关闭") }
            : model.Levels.Select(level => new EffortOption(level, EffortLabel(level))).ToList();
        EffortBox.DisplayMemberPath = "Label";
        EffortBox.SelectedValuePath = "Key";
        EffortBox.ItemsSource = options;
        EffortBox.SelectedValue = model.ResolveEffort();
        EffortBox.IsEnabled = !_busy && !_opening && model.Levels.Length > 1;
    }

    private void EffortSelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private static string EffortLabel(string? value) => value switch
    {
        null or "" or "none" => "关闭",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "max" => "最高",
        _ => value
    };

    private ModelInfo? SelectedModel => ModelBox.SelectedItem as ModelInfo;

    private string SelectedEffort()
    {
        var model = SelectedModel;
        return model == null ? "none" : model.ResolveEffort(EffortBox.SelectedValue as string);
    }

    // ------------------------------------------------------------------ actions & composer state

    private string ActionLabel(string action) =>
        _actionLabels.TryGetValue(action, out var label) ? label : action;

    private string ActionPlaceholder(string action) => action switch
    {
        "coach" => "说说你卡在哪里：可以贴出题目、写出思路，或说明想先弄懂什么…",
        "practice" => "说明想练习的知识点、题型、数量或难度；也可以指定“仿照刚才的错题”…",
        "review" => "贴上作业内容或拍照转写文字，说明老师的要求与你不确定的地方…",
        "discussion" => "输入备课问题，例如“怎样讲解这个概念更贴近学情？”可继续追问…",
        "design" => "描述课题、学段/年级、学情、课时目标与希望的活动形式…",
        "exercise" => "说明练习范围、学段/年级、题型、数量、难度与需要覆盖的易错点…",
        "feedback" => "粘贴学生作业或说明批改要求、评分重点与希望给出的反馈方式…",
        _ => "输入你的问题…"
    };

    private void ActionChecked(object sender, RoutedEventArgs e)
    {
        if (!_initializedUi || _suppressActionEvent || _busy || _opening) return;
        if (sender is not RadioButton { Tag: string action } || action == _currentAction) return;
        _currentAction = action;
        ClearFollowUpTarget();
        ResetContextSelection();
        ApplyActionUi();
        UpdateEmptyState();
        ShowNotice("已切换本轮动作，仍保持在当前会话，不会新建会话。");
    }

    private void SelectAction(string action, bool clearFollowUp = true)
    {
        if (!_actions.Contains(action)) return;
        if (clearFollowUp) ClearFollowUpTarget();
        if (action == _currentAction) { ApplyActionUi(); return; }
        _suppressActionEvent = true;
        foreach (var button in _actionButtons)
        {
            if (button.Tag is string tag && tag == action) button.IsChecked = true;
        }
        _currentAction = action;
        _suppressActionEvent = false;
        ResetContextSelection();
        ApplyActionUi();
        UpdateEmptyState();
    }

    private void ApplyActionUi()
    {
        PromptPlaceholder.Text = ActionPlaceholder(_currentAction);
        if (!_isStudent)
        {
            ContextRow.Visibility = Visibility.Collapsed;
            return;
        }
        ContextRow.Visibility = Visibility.Visible;
        if (_currentAction == "coach")
        {
            ContextHint.Text = "系统按当前问题自动筛选相关学习画像摘要；仅随本次请求发送必要片段，不发送完整档案或整理本。";
        }
        else if (_currentAction == "practice")
        {
            ContextHint.Text = "系统按当前问题自动筛选相关学习记忆摘要；仅随本次请求发送必要片段，不发送完整记忆库或整理本。";
        }
        else
        {
            ContextHint.Text = "作业点评只依据当前会话与本次问题，不会自动带入档案或记忆。";
        }
    }

    private void PromptTextChanged(object sender, TextChangedEventArgs e)
    {
        if (PromptPlaceholder == null) return;
        PromptPlaceholder.Visibility = string.IsNullOrEmpty(PromptBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateComposerState();
    }

    private void PromptPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            SendClick(sender, e);
        }
    }

    private void UpdateComposerState()
    {
        if (SendButton == null) return;
        var locked = _busy || _opening;
        PromptBox.IsEnabled = !locked;
        SendButton.IsEnabled = !locked && !_api.IsOffline && PromptBox.Text.Trim().Length > 0;
        StopButton.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = _busy && !_stopRequested;
        StopButton.Content = _stopRequested ? "正在停止…" : "停止生成";
        ModelBox.IsEnabled = !locked;
        var model = SelectedModel;
        EffortBox.IsEnabled = !locked && model != null && model.Levels.Length > 1;
        foreach (var rb in _actionButtons) rb.IsEnabled = !locked;
        NewSessionButton.IsEnabled = !locked;
        SessionSearchBox.IsEnabled = !locked;
        LoadMoreSessionsButton.IsEnabled = !locked;
        EditInfoButton.IsEnabled = !locked && _current != null;
        ExportButton.IsEnabled = !locked && !_exportBusy && _current != null;
        BackButton.Content = _busy ? "返回主界面（后台生成）" : "返回主界面";
        NotebookButton.IsEnabled = !locked;
        ClearQuoteButton.IsEnabled = !locked;
        ClearFollowUpButton.IsEnabled = !locked;
        // Quote stays clickable whenever the window is idle; if nothing is selected the click shows
        // a clear hint instead of silently disabling. This also works for UIA/TextPattern selection.
        foreach (var button in _quoteButtons.Values) button.IsEnabled = !locked;
        foreach (var button in _saveButtons.Values) button.IsEnabled = !locked;
        foreach (var button in _followButtons.Values) button.IsEnabled = !locked;
        foreach (var button in _retryButtons.Values) button.IsEnabled = !locked;
        if (AttachButton != null) AttachButton.IsEnabled = !locked && !_attachBusy && !_api.IsOffline;
        if (ClearAttachmentsButton != null) ClearAttachmentsButton.IsEnabled = !locked && !_attachBusy;
        if (PermissionAllowButton != null) PermissionAllowButton.IsEnabled = !locked;
        if (PermissionCancelButton != null) PermissionCancelButton.IsEnabled = !locked;
        if (DraftApproveButton != null) DraftApproveButton.IsEnabled = !_draftBusy;
        if (DraftRejectButton != null) DraftRejectButton.IsEnabled = !_draftBusy;
    }

    private void ShowNotice(string message, bool error = false)
    {
        if (StatusText == null) return;
        StatusText.Text = message ?? "";
        StatusText.ToolTip = message ?? "";
        StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(error ? "#AB391F" : "#5B727B"));
    }

    private void ShowInfoDialog(string message, string title = "AI 学习空间") =>
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    private bool ConfirmDialog(string message, string title = "AI 学习空间") =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static string Excerpt(string? text, int max = 90)
    {
        var single = (text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
        return single.Length <= max ? single : single[..Math.Max(0, max - 1)] + "…";
    }

    private static void SetAutomation(FrameworkElement element, string id, string name)
    {
        AutomationProperties.SetAutomationId(element, id);
        AutomationProperties.SetName(element, name);
    }

    private Button SmallButton(string content, string automationId, string automationName, RoutedEventHandler? click = null)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("SSmall"),
            Margin = new Thickness(0, 0, 6, 0)
        };
        SetAutomation(button, automationId, automationName);
        if (click != null) button.Click += click;
        return button;
    }

}
