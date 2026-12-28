using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

// 6A/6B/6C：在原版「备课设计」页内以浮层提供成果版本与采用清单、草稿编辑（自动保存 + 手动确认）、
// 局部/整篇修改的差异预览、接受/忽略/撤销。所有版本、草稿与审阅记录都保存在第二轮本地服务的
// /round2/outcomes 接口；桌面端只负责编辑与展示，不替换原版工作台草稿、确认与练习交付路径。
public partial class TeachingDeskView
{
    internal bool OutcomeVisible => outcomeOverlay?.Visibility == Visibility.Visible;
    internal bool OutcomeBusy => outcomeBusy || outcomeDraftSaveActive > 0;
    internal bool OutcomeAiPending => outcomeAiPending;
    internal string OutcomeMessage => outcomeMessage;
    internal string OutcomeRound2Id => outcomeRound2Id;
    internal string ActiveOutcomeDesktopProjectId => current?.Id ?? "";
    /// <summary>The local draft buffer differs from what the server last confirmed; never discard on close/navigation.</summary>
    internal bool HasUnsavedOutcomeDraft => outcomeDraftText != outcomeSavedContent;
    /// <summary>Dirty or currently-being-written draft that still needs the server round-trip.</summary>
    internal bool HasPendingOutcomeDraft => HasUnsavedOutcomeDraft || outcomeDraftSaveActive > 0;
    internal event Action? OutcomeChanged;
    internal event Action<OutcomeReferenceSnapshot>? OutcomeChatRequested;

    private Border? outcomeOverlay;
    private Grid? outcomeHost;
    private StackPanel? outcomeBody;
    private TextBox? outcomeDraftBox;
    private TextBox? outcomeEditsBox;
    private TextBlock? outcomeDraftStatus;
    private TextBlock? outcomeMessageText;
    private TextBox? outcomeMergePreview;
    private readonly Dictionary<string, CheckBox> outcomeAcceptBoxes = new();
    private DispatcherTimer? outcomeAutoSaveTimer;
    private string outcomeRound2Id = "";
    private string outcomeMessage = "";
    private bool outcomeBusy;
    private bool outcomeAiPending;
    private bool outcomeLessonTaskStarting;
    private readonly HashSet<string> outcomeLessonTaskIds = new();
    private int outcomeAiToken;
    private int outcomeLoadToken;
    // Epoch bumped on every overlay open/close/project reset; late async results compare it.
    private int outcomeSession;
    // Owner token for outcomeBusy: only the operation that acquired the flag may release it.
    private int outcomeBusyOwner;
    private int outcomeBusySeq;
    // Draft saving is independent of the UI-locking outcomeBusy flag: one serialized writer queue,
    // snapshotted text/baseRevision per request, and a retry/conflict state that survives failures.
    private readonly SemaphoreSlim outcomeDraftGate = new(1, 1);
    private int outcomeDraftSaveLoopOwner;
    private int outcomeDraftSaveLoopSeq;
    private int outcomeDraftSaveActive;
    private bool outcomeDraftConflict;
    private bool outcomeDraftSaveFailed;
    private string outcomeDraftError = "";
    private int outcomeDraftEditSeq;
    private bool outcomeSettingDraft;
    private string outcomeDraftText = "";
    private string outcomeSavedContent = "";
    private string outcomeEditsText = "";
    private string outcomeAiRequest = "";
    private TextBox? outcomeAiRequestBox;
    private Button? outcomeReplaceSelectionButton;
    private Button? outcomeInsertSelectionButton;
    private TextBlock? outcomeSelectionStatus;
    private int outcomeSelectionIndex = -1;
    private string outcomeSelectionParagraph = "";
    private JsonElement[] outcomeVersions = Array.Empty<JsonElement>();
    private JsonElement? outcomeAdoptions = null;
    private JsonElement? outcomeDraft = null;
    private JsonElement? outcomeProposal = null;
    private JsonElement? outcomeStages = null;

    private static readonly SolidColorBrush OutcomeWarnBrush = new(Color.FromRgb(0xB4, 0x3C, 0x3C));
    private static readonly SolidColorBrush OutcomeAddBrush = new(Color.FromRgb(0x1E, 0x6B, 0x52));
    private static readonly SolidColorBrush OutcomeDelBrush = new(Color.FromRgb(0xA5, 0x3A, 0x3A));
    private static readonly SolidColorBrush OutcomeRowBrush = new(Color.FromArgb(0xFF, 0xF4, 0xF8, 0xF8));

    // ---------------------------------------------------------------- overlay

    private void InitializeOutcomeUi()
    {
        if (Content is not DockPanel dock) return;
        var host = dock.Children.OfType<Grid>().LastOrDefault();
        if (host == null) return;
        outcomeHost = host;
        var panel = new DockPanel { Margin = new Thickness(4) };
        panel.SetValue(Panel.ZIndexProperty, 61);

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(4, 2, 4, 10) };
        var close = OutcomeButton("返回课题", "TeachingOutcomeClose", () => CloseOutcome(), primary: true, whileBusy: true);
        close.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var ask = OutcomeButton("带回聊天追问", "TeachingOutcomeAskChat", () => AskOutcomeChatClick());
        ask.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(ask, Dock.Right);
        header.Children.Add(ask);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "成果版本与修改审阅", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ink });
        titles.Children.Add(new TextBlock
        {
            Text = "成果版本与采用 · 草稿自动保存与手动确认 · 局部/整篇修改的差异预览、接受与撤销（均保存于本地服务，不覆盖已采用版本）",
            FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titles);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(2, 0, 2, 2) };
        outcomeBody = new StackPanel();
        scroll.Content = outcomeBody;
        panel.Children.Add(scroll);

        var overlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0xFB, 0xFD, 0xFD)),
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 14, 18, 12),
            Child = panel,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(overlay, "TeachingOutcomeOverlay");
        AutomationProperties.SetName(overlay, "成果版本与修改审阅");
        outcomeHost.Children.Add(overlay);
        outcomeOverlay = overlay;
    }

    private void OutcomeButtonClick(object sender, RoutedEventArgs e)
    {
        if (current == null || IsStandalone) return;
        if (outcomeOverlay == null) InitializeOutcomeUi();
        if (outcomeOverlay == null) return;
        // 打开是幂等的：浮层已可见（加载中/处理中/编辑中）时不清空状态、不重复发请求。
        if (outcomeOverlay.Visibility == Visibility.Visible) return;
        // 与「教学背景与进度」互斥：同一时间只允许一个浮层可见。
        if (ContextVisible) CloseContext();
        ResetOutcomeStateForOpen();
        outcomeOverlay.Visibility = Visibility.Visible;
        _ = OpenOutcomeAsync();
    }

    private void ResetOutcomeStateForOpen()
    {
        outcomeAutoSaveTimer?.Stop();
        outcomeSession++;
        outcomeLoadToken++;
        outcomeAiToken++;
        // Invalidate any owner token so a late operation from a previous epoch can never clear
        // busy owned by a newer operation (or leave this page permanently busy).
        outcomeBusyOwner = 0;
        outcomeBusy = false;
        outcomeBusySeq++;
        outcomeDraftSaveLoopOwner = 0;
        outcomeDraftSaveLoopSeq++;
        outcomeAiPending = false;
        outcomeLessonTaskStarting = false;
        outcomeDraftConflict = false;
        outcomeDraftSaveFailed = false;
        outcomeDraftError = "";
        outcomeRound2Id = "";
        outcomeMessage = "";
        outcomeProposal = null;
        outcomeEditsText = "";
        outcomeAiRequest = "";
        outcomeVersions = Array.Empty<JsonElement>();
        outcomeAdoptions = null;
        outcomeDraft = null;
        outcomeDraftText = "";
        outcomeSavedContent = "";
        outcomeDraftBox = null;
        outcomeEditsBox = null;
        outcomeAiRequestBox = null;
        outcomeMergePreview = null;
        outcomeDraftStatus = null;
        outcomeMessageText = null;
        outcomeReplaceSelectionButton = null;
        outcomeInsertSelectionButton = null;
        outcomeSelectionStatus = null;
        outcomeSelectionIndex = -1;
        outcomeSelectionParagraph = "";
        outcomeStages = null;
        outcomeAcceptBoxes.Clear();
        outcomeLessonTaskIds.Clear();
        outcomeBody?.Children.Clear();
        ResetReuseState();
        NotifyOutcomeChanged();
    }

    /// <summary>Project switch/reset: close both overlays, clear fields/body and invalidate every old async result.</summary>
    private void ResetOutcomeForProjectChange()
    {
        ResetOutcomeStateForOpen();
        if (outcomeOverlay != null) outcomeOverlay.Visibility = Visibility.Collapsed;
    }

    private bool TryCloseOutcomeForContext()
    {
        if (outcomeOverlay?.Visibility != Visibility.Visible) return true;
        if (HasPendingOutcomeDraft)
        {
            outcomeMessage = "成果草稿仍有未保存的修改，当前浮层保持打开；请先保存成功后再切换。";
            RenderOutcome();
            NotifyOutcomeChanged();
            return false;
        }
        CloseOutcomeNow();
        return true;
    }

    private void CloseOutcome()
    {
        outcomeAutoSaveTimer?.Stop();
        // 仍有未落盘的手改：先异步保存成功再关闭；失败/冲突时保持浮层打开、编辑内容不丢，
        // 并在界面上留下重试/重新载入的入口。绝不阻塞 UI 线程等待网络。
        if (HasUnsavedOutcomeDraft)
        {
            _ = SaveDraftThenCloseOutcomeAsync();
            return;
        }
        CloseOutcomeNow();
    }

    private async Task SaveDraftThenCloseOutcomeAsync()
    {
        var session = outcomeSession;
        if (outcomeDraftConflict)
        {
            outcomeMessage = "草稿保存冲突尚未处理：本地编辑仍保留；请复制需要的内容后点「重新载入服务器草稿」，再关闭。";
            if (session == outcomeSession) RenderOutcome();
            return;
        }
        if (outcomeRound2Id.Length == 0)
        {
            CloseOutcomeNow();
            return;
        }
        var result = await SaveDraftNowAsync(autoSaved: false);
        if (session != outcomeSession) return;
        if (result is DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo && !HasUnsavedOutcomeDraft)
        {
            CloseOutcomeNow();
            return;
        }
        // Save failed or conflicted: overlay stays open with the edits and a visible retry/reload entry.
        RenderOutcome();
    }

    /// <summary>Hide the overlay and invalidate all in-flight work; late responses are ignored. Never blocks.</summary>
    private void CloseOutcomeNow()
    {
        outcomeAutoSaveTimer?.Stop();
        outcomeSession++;
        outcomeLoadToken++;
        outcomeAiToken++;
        outcomeBusyOwner = 0;
        outcomeBusy = false;
        outcomeBusySeq++;
        outcomeDraftSaveLoopOwner = 0;
        outcomeDraftSaveLoopSeq++;
        outcomeAiPending = false;
        outcomeLessonTaskStarting = false;
        if (outcomeOverlay != null) outcomeOverlay.Visibility = Visibility.Collapsed;
        outcomeMessage = "";
        outcomeDraftConflict = false;
        outcomeDraftSaveFailed = false;
        outcomeDraftError = "";
        outcomeRound2Id = "";
        outcomeProposal = null;
        outcomeEditsText = "";
        outcomeAiRequest = "";
        outcomeVersions = Array.Empty<JsonElement>();
        outcomeAdoptions = null;
        outcomeDraft = null;
        outcomeDraftText = "";
        outcomeSavedContent = "";
        outcomeDraftBox = null;
        outcomeEditsBox = null;
        outcomeAiRequestBox = null;
        outcomeMergePreview = null;
        outcomeDraftStatus = null;
        outcomeMessageText = null;
        outcomeReplaceSelectionButton = null;
        outcomeInsertSelectionButton = null;
        outcomeSelectionStatus = null;
        outcomeSelectionIndex = -1;
        outcomeSelectionParagraph = "";
        outcomeStages = null;
        outcomeAcceptBoxes.Clear();
        outcomeLessonTaskIds.Clear();
        outcomeBody?.Children.Clear();
        ResetReuseState();
        NotifyOutcomeChanged();
    }

    private void CloseOutcomeClick(object sender, RoutedEventArgs e) => CloseOutcome();

    // 6B：从成果审阅直接带回学习教练追问。先把未落盘的手改草稿异步保存，再冻结当前来源快照，
    // 由 MainWindow 在关闭浮层后把该来源显示为“本次提问将引用”；不会自动发送任何问题。
    private void AskOutcomeChatClick()
    {
        if (outcomeBusy || outcomeAiPending) return;
        if (outcomeDraftBox != null) outcomeDraftText = outcomeDraftBox.Text ?? outcomeDraftText;
        if (HasUnsavedOutcomeDraft)
        {
            _ = SaveDraftThenAskOutcomeChatAsync();
            return;
        }
        ContinueAskOutcomeChat();
    }

    private async Task SaveDraftThenAskOutcomeChatAsync()
    {
        var session = outcomeSession;
        if (outcomeDraftConflict || outcomeRound2Id.Length == 0)
        {
            outcomeMessage = outcomeDraftConflict
                ? "草稿保存冲突尚未处理：请先重新载入服务器草稿或重试保存，再带回聊天追问。"
                : "尚未形成可引用的草稿或版本：请先写一点内容并保存，再带回聊天追问。";
            RenderOutcome();
            return;
        }
        var result = await SaveDraftNowAsync(autoSaved: false);
        if (session != outcomeSession) return;
        if (result is DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo && !HasUnsavedOutcomeDraft)
            ContinueAskOutcomeChat();
        else
            RenderOutcome();
    }

    private void ContinueAskOutcomeChat()
    {
        if (outcomeDraftBox != null) outcomeDraftText = outcomeDraftBox.Text ?? outcomeDraftText;
        var snapshot = BuildOutcomeReferenceSnapshot();
        if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.DraftText) && snapshot.Versions.Count == 0)
        {
            outcomeMessage = "尚未形成可引用的草稿或版本：请先写一点内容并保存，再带回聊天追问。";
            UpdateOutcomeTransientTexts();
            return;
        }
        OutcomeChatRequested?.Invoke(snapshot);
    }

    // ---------------------------------------------------------------- HTTP

    private async Task<JsonElement> Outcome2(HttpMethod method, string path, IDictionary<string, object?>? body, CancellationToken ct)
    {
        var service = backend ?? throw new ServiceError("本地服务尚未连接。");
        return await service.Round2Request(method, "round2/outcomes" + path, body, ct);
    }

    // ---------------------------------------------------------------- busy ownership / session guards

    private bool TryBeginOutcomeBusy(out int owner)
    {
        owner = 0;
        if (outcomeBusy) return false;
        owner = ++outcomeBusySeq;
        outcomeBusyOwner = owner;
        outcomeBusy = true;
        return true;
    }

    private bool IsOutcomeBusyOwner(int owner) => owner != 0 && outcomeBusyOwner == owner;

    private void EndOutcomeBusy(int owner)
    {
        if (!IsOutcomeBusyOwner(owner)) return;
        outcomeBusyOwner = 0;
        outcomeBusy = false;
    }

    private bool IsOutcomeSessionCurrent(int session, TeachingProject p, int loadToken) =>
        session == outcomeSession && loadToken == outcomeLoadToken && ReferenceEquals(current, p)
        && outcomeOverlay?.Visibility == Visibility.Visible;

    private string LiveOutcomeDraftText() => outcomeDraftBox?.Text ?? outcomeDraftText;

    private async Task OpenOutcomeAsync()
    {
        var p = current;
        if (p == null || outcomeOverlay?.Visibility != Visibility.Visible) return;
        if (!TryBeginOutcomeBusy(out var owner)) return;
        var session = outcomeSession;
        outcomeMessage = "正在读取成果版本与草稿…";
        RenderOutcome();
        var token = ++outcomeLoadToken;
        try
        {
            var ct = CancellationToken.None;
            var pid = await EnsureBoundProjectAsync(p, ct);
            if (!IsOutcomeSessionCurrent(session, p, token) || pid.Length == 0) return;
            outcomeRound2Id = pid;
            await LoadOutcomeCoreAsync(pid, ct);
            if (IsOutcomeSessionCurrent(session, p, token)) outcomeMessage = "";
        }
        catch (Exception ex)
        {
            if (IsOutcomeSessionCurrent(session, p, token)) outcomeMessage = "读取失败：" + ex.Message;
        }
        finally
        {
            if (outcomeBusyOwner == owner)
            {
                outcomeBusyOwner = 0;
                outcomeBusy = false;
                if (session == outcomeSession) RenderOutcome();
            }
        }
    }

    // discardLocalDraft=true is only used for the explicit 「设为草稿底稿」/「重新载入服务器草稿」 choice.
    // Otherwise any local edit that is newer than the last confirmed server content is kept and the
    // old draft revision is kept, so a reload can never overwrite newer typing or lose the base.
    private async Task LoadOutcomeCoreAsync(string pid, CancellationToken ct, bool discardLocalDraft = false)
    {
        var session = outcomeSession;
        var proj = current;
        var revisionAtStart = DraftRevision();
        var savedAtStart = outcomeSavedContent;
        bool Current() => session == outcomeSession && pid == outcomeRound2Id && ReferenceEquals(proj, current)
                          && outcomeOverlay?.Visibility == Visibility.Visible;

        var versions = await Outcome2(HttpMethod.Get, $"/projects/{pid}/versions", null, ct);
        if (!Current()) return;
        var adoptions = await Outcome2(HttpMethod.Get, $"/projects/{pid}/adoptions", null, ct);
        if (!Current()) return;
        var draft = await Outcome2(HttpMethod.Get, $"/projects/{pid}/draft", null, ct);
        if (!Current()) return;
        var stages = await Outcome2(HttpMethod.Get, $"/projects/{pid}/stages", null, ct);
        if (!Current()) return;
        var proposal = outcomeProposal;
        if (proposal is { } prop)
        {
            var propId = Str(prop, "id");
            if (propId.Length > 0)
            {
                var got = await Outcome2(HttpMethod.Get, $"/proposals/{Uri.EscapeDataString(propId)}", null, ct);
                if (!Current()) return;
                proposal = Obj(got, "proposal") ?? proposal;
            }
        }
        outcomeVersions = Items(versions);
        outcomeAdoptions = adoptions;
        outcomeStages = stages;
        if (proposal is { } loadedProposal) outcomeProposal = loadedProposal;
        await LoadReuseCoreAsync(pid, ct);
        if (!Current()) return;

        var serverDraft = Obj(draft, "draft");
        var liveNow = LiveOutcomeDraftText();
        var locallyDirty = liveNow != outcomeSavedContent;
        var draftAdvancedMeanwhile = DraftRevision() != revisionAtStart || outcomeSavedContent != savedAtStart;
        if (discardLocalDraft || (!locallyDirty && !draftAdvancedMeanwhile))
        {
            outcomeDraft = serverDraft;
            outcomeDraftText = serverDraft is { } d ? Str(d, "content") : "";
            outcomeSavedContent = outcomeDraftText;
            outcomeDraftConflict = false;
            outcomeDraftSaveFailed = false;
            outcomeDraftError = "";
        }
        NotifyOutcomeChanged();
    }

    /// <summary>6B: freeze the outcome/draft/versions visible to the coach at this moment.</summary>
    internal OutcomeReferenceSnapshot? BuildOutcomeReferenceSnapshot()
    {
        if (current == null || outcomeRound2Id.Length == 0) return null;
        var draftText = outcomeDraftBox != null ? (outcomeDraftBox.Text ?? outcomeDraftText) : outcomeDraftText;
        var selectedDraftText = "";
        var selectedDraftParagraph = 0;
        if (outcomeDraftBox is { SelectionLength: > 0 } selectionBox)
        {
            var start = Math.Clamp(selectionBox.SelectionStart, 0, draftText.Length);
            var length = Math.Min(selectionBox.SelectionLength, draftText.Length - start);
            var chunk = draftText.Substring(start, length);
            if (chunk.Trim().Length > 0)
            {
                selectedDraftText = chunk.Trim();
                for (var i = 0; i < start; i++) if (draftText[i] == '\n') selectedDraftParagraph++;
            }
        }
        var draft = outcomeDraft;
        var baseId = draft is { } dv ? Str(dv, "baseVersionId") : "";
        var baseNumber = draft is { } dn && int.TryParse(Str(dn, "basedOnVersionNumber"), out var bn) ? bn : 0;
        var versions = new List<OutcomeReferenceVersion>();
        foreach (var v in outcomeVersions)
        {
            var kind = Str(v, "kind");
            if (kind.Length > 0 && kind != "lesson") continue;
            var id = Str(v, "id");
            if (id.Length == 0) continue;
            versions.Add(new OutcomeReferenceVersion
            {
                Id = id,
                Number = int.TryParse(Str(v, "number"), out var number) ? number : 0,
                Kind = kind.Length > 0 ? kind : "lesson",
                Content = Str(v, "content"),
                Adopted = v.TryGetProperty("adopted", out var adopted) && adopted.ValueKind == JsonValueKind.True,
            });
        }
        if (baseNumber == 0 && baseId.Length > 0)
        {
            var matched = versions.FirstOrDefault(v => v.Id == baseId);
            if (matched != null) baseNumber = matched.Number;
        }
        return new OutcomeReferenceSnapshot
        {
            Round2Id = outcomeRound2Id,
            DesktopProjectId = current.Id,
            ProjectTitle = OutcomeTitle(),
            DraftText = draftText,
            DraftExists = outcomeDraft != null || draftText.Length > 0,
            DraftRevision = DraftRevision(),
            DraftBaseVersionId = baseId,
            DraftBaseVersionNumber = baseNumber,
            SelectedDraftText = selectedDraftText,
            SelectedDraftParagraph = selectedDraftParagraph,
            Versions = versions,
            CapturedAt = DateTime.UtcNow,
        };
    }

    // ---------------------------------------------------------------- actions

    private async Task OutcomeActionAsync(Func<CancellationToken, Task> action)
    {
        if (!TryBeginOutcomeBusy(out var owner)) return;
        var session = outcomeSession;
        outcomeAutoSaveTimer?.Stop();
        RenderOutcome();
        var ct = CancellationToken.None;
        try
        {
            if (outcomeDraftConflict)
            {
                outcomeMessage = "草稿保存冲突尚未处理：请先重新载入服务器草稿或复制本地文本后，再进行此操作；本地编辑仍保留。";
                return;
            }
            // 先把尚未落盘的本地草稿修改保存成功，避免动作与自动保存同抢一个 revision。
            if (HasUnsavedOutcomeDraft)
            {
                var saveResult = await SaveDraftNowAsync(autoSaved: false);
                if (saveResult is not (DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo)) return;
            }
            await action(ct);
        }
        catch (Exception ex)
        {
            if (session == outcomeSession)
                outcomeMessage = ex is ServiceError or HttpRequestException ? "操作未完成：" + ex.Message : "操作失败：" + ex.Message;
        }
        finally
        {
            if (IsOutcomeBusyOwner(owner))
            {
                outcomeBusyOwner = 0;
                outcomeBusy = false;
                if (session == outcomeSession)
                {
                    RenderOutcome();
                    if (HasUnsavedOutcomeDraft && !outcomeDraftConflict && !outcomeDraftSaveFailed) ScheduleAutoSave();
                }
            }
        }
    }

    private void NotifyOutcomeChanged() => OutcomeChanged?.Invoke();

    private int DraftRevision() => outcomeDraft is { } d && int.TryParse(Str(d, "revision"), out var r) ? r : 0;

    private string OutcomeTitle()
    {
        var t = current?.DisplayTitle ?? "";
        return t.Length > 0 ? t : "教学成果";
    }

    private enum DraftSaveOutcome { Saved, NothingToDo, Failed, Conflict, Cancelled }

    // Single writer for draft PUTs: the semaphore serializes autosave, manual save, close-save and
    // action/lesson-generation snapshots so one request's baseRevision can never race another.
    private async Task<DraftSaveOutcome> SaveDraftNowAsync(bool autoSaved, bool force = false)
    {
        var session = outcomeSession;
        var pid = outcomeRound2Id;
        if (pid.Length == 0 || outcomeOverlay?.Visibility != Visibility.Visible) return DraftSaveOutcome.Cancelled;
        if (outcomeDraftConflict) return DraftSaveOutcome.Conflict;
        outcomeDraftSaveActive++;
        try
        {
            await outcomeDraftGate.WaitAsync();
            try
            {
                if (session != outcomeSession || pid != outcomeRound2Id || outcomeOverlay?.Visibility != Visibility.Visible)
                    return DraftSaveOutcome.Cancelled;
                if (outcomeDraftConflict) return DraftSaveOutcome.Conflict;
                var live = LiveOutcomeDraftText();
                if (outcomeDraftBox != null) outcomeDraftText = live;
                if (!force && live == outcomeSavedContent && (outcomeDraft != null || live.Length == 0))
                    return DraftSaveOutcome.NothingToDo;
                var body = new Dictionary<string, object?>
                {
                    ["content"] = live, ["baseRevision"] = DraftRevision(), ["autoSaved"] = autoSaved,
                };
                if (outcomeDraft is { } cur && Str(cur, "baseVersionId").Length > 0) body["baseVersionId"] = Str(cur, "baseVersionId");
                JsonElement? saved;
                try
                {
                    var resp = await Outcome2(HttpMethod.Put, $"/projects/{pid}/draft", body, CancellationToken.None);
                    saved = Obj(resp, "draft");
                }
                catch (ServiceError ex) when (ex.StatusCode == 409)
                {
                    if (session == outcomeSession && pid == outcomeRound2Id)
                    {
                        outcomeDraftConflict = true;
                        outcomeDraftSaveFailed = true;
                        outcomeDraftError = ex.Message;
                        outcomeMessage = "草稿保存冲突：" + ex.Message + "本次保存未覆盖服务器上的较新草稿；你的编辑内容仍保留在编辑框中。请复制需要的文字后点「重新载入服务器草稿」获取最新内容，再修改保存。";
                        if (!outcomeBusy) RenderOutcome(); else UpdateOutcomeTransientTexts();
                    }
                    return DraftSaveOutcome.Conflict;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (session == outcomeSession && pid == outcomeRound2Id)
                    {
                        outcomeDraftSaveFailed = true;
                        outcomeDraftError = ex.Message;
                        outcomeMessage = (autoSaved ? "自动保存失败：" : "保存草稿失败：") + ex.Message + "；手改内容仍在编辑框中，可点「保存草稿」重试。";
                        // 失败后立即重绘，让编辑框旁出现可见的「重试保存」入口；编辑框文本取自内存缓冲，不丢字。
                        if (!outcomeBusy) RenderOutcome(); else UpdateOutcomeTransientTexts();
                    }
                    return DraftSaveOutcome.Failed;
                }
                if (session != outcomeSession || pid != outcomeRound2Id) return DraftSaveOutcome.Cancelled;
                if (saved is { } doc) outcomeDraft = doc;
                // outcomeDraftText is the live buffer and may hold newer keystrokes; never overwrite it
                // from a save response. Only the last confirmed snapshot advances.
                outcomeSavedContent = live;
                outcomeDraftSaveFailed = false;
                outcomeDraftConflict = false;
                outcomeDraftError = "";
                outcomeMessage = autoSaved ? "草稿已自动保存（未形成新版）。" : "草稿已保存（未形成新版）。";
                UpdateOutcomeTransientTexts();
                NotifyOutcomeChanged();
                return DraftSaveOutcome.Saved;
            }
            finally { outcomeDraftGate.Release(); }
        }
        finally { outcomeDraftSaveActive--; }
    }

    private void OnDraftTextChanged()
    {
        if (outcomeSettingDraft || outcomeDraftBox == null) return;
        outcomeDraftText = outcomeDraftBox.Text ?? "";
        outcomeDraftEditSeq++;
        if (!outcomeDraftConflict) ScheduleAutoSave();
    }

    private void ScheduleAutoSave()
    {
        outcomeAutoSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        outcomeAutoSaveTimer.Stop();
        outcomeAutoSaveTimer.Tick -= OutcomeAutoSaveTick;
        outcomeAutoSaveTimer.Tick += OutcomeAutoSaveTick;
        outcomeAutoSaveTimer.Start();
    }

    private void OutcomeAutoSaveTick(object? sender, EventArgs e)
    {
        outcomeAutoSaveTimer?.Stop();
        if (outcomeOverlay?.Visibility != Visibility.Visible) return;
        if (outcomeDraftConflict) return;
        if (outcomeBusy) { ScheduleAutoSave(); return; }
        _ = RunAutoSaveLoopAsync();
    }

    private async Task RunAutoSaveLoopAsync()
    {
        if (outcomeDraftSaveLoopOwner != 0) return;
        var loopOwner = ++outcomeDraftSaveLoopSeq;
        outcomeDraftSaveLoopOwner = loopOwner;
        var session = outcomeSession;
        try
        {
            while (session == outcomeSession && outcomeOverlay?.Visibility == Visibility.Visible && !outcomeDraftConflict)
            {
                if (outcomeBusy) break;
                if (outcomeDraftBox != null) outcomeDraftText = outcomeDraftBox.Text ?? outcomeDraftText;
                if (!HasUnsavedOutcomeDraft) break;
                var result = await SaveDraftNowAsync(autoSaved: true);
                if (result != DraftSaveOutcome.Saved) break;
                // Saved snapshot == live buffer? If the teacher typed again during the round-trip
                // the loop continues and saves the newest buffer on top of the fresh revision.
            }
        }
        finally
        {
            if (outcomeDraftSaveLoopOwner == loopOwner) outcomeDraftSaveLoopOwner = 0;
            if (session == outcomeSession && outcomeOverlay?.Visibility == Visibility.Visible
                && !outcomeBusy && !outcomeDraftConflict && !outcomeDraftSaveFailed && HasUnsavedOutcomeDraft)
                ScheduleAutoSave();
        }
    }

    private void SaveDraftClick()
    {
        if (outcomeBusy) return;
        outcomeDraftText = outcomeDraftBox?.Text ?? outcomeDraftText;
        outcomeAutoSaveTimer?.Stop();
        if (outcomeDraftConflict)
        {
            outcomeMessage = "草稿保存冲突尚未处理：本次保存未覆盖服务器上的较新草稿；本地编辑仍保留。请复制需要的文字后点「重新载入服务器草稿」获取最新内容，再修改保存。";
            RenderOutcome();
            return;
        }
        _ = SaveDraftManualAsync();
    }

    private async Task SaveDraftManualAsync()
    {
        var session = outcomeSession;
        var result = await SaveDraftNowAsync(autoSaved: false);
        if (session != outcomeSession) return;
        if (result == DraftSaveOutcome.NothingToDo)
        {
            outcomeMessage = "草稿已保存（未形成新版）。";
            UpdateOutcomeTransientTexts();
        }
        else if (result == DraftSaveOutcome.Conflict && !outcomeBusy)
        {
            RenderOutcome();
        }
    }

    // Explicit teacher choice after a conflict: discard the local buffer and take the server draft.
    private void ReloadServerDraftClick()
    {
        if (outcomeBusy || OutcomeBusy || outcomeRound2Id.Length == 0) return;
        _ = ReloadServerDraftAsync();
    }

    private async Task ReloadServerDraftAsync()
    {
        if (!TryBeginOutcomeBusy(out var owner)) return;
        var session = outcomeSession;
        outcomeAutoSaveTimer?.Stop();
        var pid = outcomeRound2Id;
        RenderOutcome();
        try
        {
            await LoadOutcomeCoreAsync(pid, CancellationToken.None, discardLocalDraft: true);
            if (session == outcomeSession)
                outcomeMessage = "已重新载入服务器最新草稿；冲突期间的本地未保存修改已放弃，服务器内容未被覆盖。";
            NotifyOutcomeChanged();
        }
        catch (Exception ex)
        {
            if (session == outcomeSession) outcomeMessage = "重新载入失败：" + ex.Message + "；本地编辑仍保留在编辑框中。";
        }
        finally
        {
            if (IsOutcomeBusyOwner(owner))
            {
                outcomeBusyOwner = 0;
                outcomeBusy = false;
                if (session == outcomeSession) RenderOutcome();
            }
        }
    }

    private void ConfirmDraftClick()
    {
        if (outcomeBusy) return;
        outcomeDraftText = outcomeDraftBox?.Text ?? outcomeDraftText;
        outcomeAutoSaveTimer?.Stop();
        var text = outcomeDraftText;
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            if (text != outcomeSavedContent || outcomeDraft == null)
            {
                var saved = await SaveDraftNowAsync(autoSaved: false, force: outcomeDraft == null);
                if (saved is not (DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo)) return;
            }
            var body = new Dictionary<string, object?> { ["kind"] = "lesson", ["title"] = OutcomeTitle(), ["adopt"] = false };
            var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/draft/confirm", body, ct);
            var version = Obj(resp, "version");
            var created = Str(resp, "created") == "true";
            var already = Str(resp, "alreadyConfirmed") == "true";
            outcomeProposal = null;
            await LoadOutcomeCoreAsync(pid, ct);
            outcomeMessage = created
                ? $"已手动确认，形成第{Str(version ?? default, "number")}版（候选，未改变已采用版本；原版保留）。"
                : already ? "草稿内容与上次确认一致，未重复生成版本。" : "已确认。";
            NotifyOutcomeChanged();
        });
    }

    private void AdoptVersionClick(string vid, string number)
    {
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            await Outcome2(HttpMethod.Post, $"/projects/{pid}/adopt", new Dictionary<string, object?> { ["versionId"] = vid }, ct);
            await LoadOutcomeCoreAsync(pid, ct);
            outcomeMessage = $"已采用第{number}版；此前其他版本的采用标记已取消，版本内容不变。";
            NotifyOutcomeChanged();
        });
    }

    private void RevertDraftClick(string vid, string number)
    {
        outcomeAutoSaveTimer?.Stop();
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            await Outcome2(HttpMethod.Post, $"/projects/{pid}/draft/revert", new Dictionary<string, object?> { ["versionId"] = vid }, ct);
            outcomeProposal = null;
            await LoadOutcomeCoreAsync(pid, ct, discardLocalDraft: true);
            outcomeMessage = $"草稿已切回第{number}版内容（版本与采用标记不变，确认后才会形成新版）。";
            NotifyOutcomeChanged();
        });
    }

    // 6A：教师显式选择练习/复测所依据的教案（已采用原版或等待指定序号）。
    // 绑定一经就绪保持稳定；只有教师再次点选才显式改绑，新生成的后续版本不会自动抢走。
    private void SetStageDependencyClick(string stage, string mode, int expected, string taskId = "")
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            var body = new Dictionary<string, object?> { ["mode"] = mode, ["rebind"] = true };
            // 2C：等待锁定的是当时选中的在途生成任务（原 /jobs 任务 id），不是版本序号。
            if (mode == "version") { body["expectedNumber"] = expected; body["taskId"] = taskId; }
            var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/stages/{stage}/binding", body, ct);
            await LoadOutcomeCoreAsync(pid, ct);
            var binding = Obj(resp, "binding");
            var status = Str(binding ?? default, "status");
            var label = Str(binding ?? default, "label");
            if (label.Length == 0) label = stage == "exercise" ? "练习" : "复测";
            if (status == "ready")
                outcomeMessage = $"{label}已绑定教案第{Str(binding ?? default, "boundVersionNumber")}版（稳定依据；之后的新版本不会自动替换，需再次点选才改绑）。";
            else if (status == "waiting")
                outcomeMessage = $"{label}已锁定等待在途教案任务（目标第{expected}版教案，尚未生成，暂不能确认）；只有被选任务自己产出自己的版本才就绪，其它任务或同号版本不会替代。";
            else outcomeMessage = "已更新阶段依据。";
        });
    }

    // 2C：教师主动取消等待（或清空阶段依据）。之后才产出的版本不会被误绑回这个阶段。
    private void CancelStageWaitClick(string stage)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            await Outcome2(HttpMethod.Delete, $"/projects/{pid}/stages/{stage}/binding", null, ct);
            await LoadOutcomeCoreAsync(pid, ct);
            var label = stage == "exercise" ? "练习" : "复测";
            outcomeMessage = $"已取消{label}的阶段依据与等待；之后才产出的任何版本都不会被自动绑定。";
        });
    }

    // 阶段确认独立于教案采用清单和授课进度；取消确认也不改已绑定依据。
    private void ConfirmStageClick(string stage, bool confirmed)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/stages/{stage}/confirm",
                new Dictionary<string, object?> { ["confirmed"] = confirmed }, ct);
            outcomeStages = resp;
            var st = Arr(resp, "stages").FirstOrDefault(x => Str(x, "stage") == stage);
            var label = Str(st, "label");
            if (label.Length == 0) label = stage == "exercise" ? "练习" : "复测";
            var num = Str(st, "boundVersionNumber");
            outcomeMessage = confirmed
                ? $"{label}阶段已确认（依据教案第{num}版）；只记录本阶段确认，不改变教案/练习的采用标记，也不会自动写入授课进度。"
                : $"{label}阶段已取消确认；依据仍为教案第{num}版，版本与采用标记未改变。";
        });
    }

    // 6A：阶段成果必须走原有 AI 任务链路，并且只把教师绑定版本的教案作为依据。
    // 生成失败、等待中或未选依据时不形成版本；生成不改变课堂采用、教案版本或阶段确认状态。
    private void GenerateStageVersionClick(string stage)
    {
        if (outcomeBusy) return;
        outcomeDraftText = outcomeDraftBox?.Text ?? outcomeDraftText;
        outcomeAutoSaveTimer?.Stop();
        var text = outcomeDraftText;
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            var p = current;
            var service = backend;
            var label = stage == "exercise" ? "练习" : "复测";
            var stageRow = outcomeStages is { } doc ? Arr(doc, "stages").FirstOrDefault(x => Str(x, "stage") == stage) : default;
            if (strStatus(stageRow) != "ready")
            {
                outcomeMessage = $"{label}的教案依据尚未就绪，不能生成{label}版；请先选定已采用原版或等待指定版本生成。";
                return;
            }
            if (p == null || service == null || !HasModel)
            {
                outcomeMessage = $"尚未连接模型，不能生成{label}版；请先在原工作台选择模型并连接本地服务。";
                return;
            }
            if (stage == "review" && p.StudentWork.Trim().Length == 0 && reviewFiles.Count == 0)
            {
                outcomeMessage = "请先在原工作台填写学生作答（或上传作业），再生成复测版；当前未发送 AI 请求，也未形成版本。";
                return;
            }
            var boundId = Str(stageRow, "boundVersionId");
            var boundNumber = Str(stageRow, "boundVersionNumber");
            if (boundNumber.Length == 0) boundNumber = "0";
            var basis = outcomeVersions.FirstOrDefault(v => Str(v, "id") == boundId);
            var boundContent = basis.ValueKind == JsonValueKind.Object ? Str(basis, "content") : "";
            if (boundContent.Trim().Length == 0)
            {
                outcomeMessage = $"未能读取{label}所依据的教案第{boundNumber}版原文，未发送 AI 请求；请重新选择依据或刷新后重试。";
                return;
            }
            // 不丢掉老师在草稿框里的未落盘手改；生成期间界面忙碌，结束后仍可继续编辑。
            if (text != outcomeSavedContent || outcomeDraft == null)
            {
                if (text.Trim().Length > 0 || outcomeDraft != null)
                {
                    var saved = await SaveDraftNowAsync(autoSaved: false, force: outcomeDraft == null);
                    if (saved is not (DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo)) return;
                }
            }
            var contextBlock = !IsStandalone ? await BuildContextPromptAsync(p, ct) : "";
            var budget = contextBlock.Length > 0 ? Math.Max(1500, 7800 - contextBlock.Length - 2) : 7800;
            var prompt = stage == "exercise"
                ? p.BuildExercisePrompt(false, boundContent, IsStandalone ? null : contextEffectiveBackground, budget)
                : p.BuildReviewPrompt(false, false);
            var basisBlock = boundContent.Length > 2400 ? boundContent[..2400] + "\n…（仅截取本版开头的 2400 字）" : boundContent;
            prompt = $"【阶段成果生成｜{label}｜依据教案第{boundNumber}版】\n" + prompt
                + (contextBlock.Length > 0 ? "\n\n" + contextBlock : "")
                + $"\n\n【{label}唯一依据的教案（第{boundNumber}版）】\n" + basisBlock
                + $"\n请仅依据以上第{boundNumber}版教案生成完整{label}成果，不得引用其它教案版本或声称依据未提供的版本。";
            outcomeMessage = $"AI 正在依据教案第{boundNumber}版生成{label}版；生成完成前不形成版本…";
            UpdateOutcomeTransientTexts();
            var job = await service.Submit(ModeCodeForStage(stage), prompt, ModelId, Effort, ct);
            var answer = "";
            var state = "";
            for (var i = 0; i < 400; i++)
            {
                await Task.Delay(300, ct);
                var snap = await service.Poll(job.Id, ct);
                state = snap.State;
                if (state == "completed") { answer = snap.Answer ?? ""; break; }
                if (state is "failed" or "cancelled") break;
            }
            if (state != "completed" || string.IsNullOrWhiteSpace(answer))
                throw new InvalidOperationException($"AI 未能完成{label}版生成（{state}）；未形成版本，草稿、采用与阶段确认均未改变。");
            var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/versions", new Dictionary<string, object?>
            {
                ["kind"] = stage, ["title"] = OutcomeTitle() + " · " + label + "（AI生成）", ["content"] = answer.Trim(),
                ["source"] = "generated", ["adopt"] = false, ["generatedByTaskId"] = job.Id,
            }, ct);
            var created = Obj(resp, "version");
            outcomeProposal = null;
            await LoadOutcomeCoreAsync(pid, ct);
            outcomeMessage = $"AI 已生成{label}第{Str(created ?? default, "number")}版，依据教案第{boundNumber}版；不改变课堂采用、教案版本或阶段确认。";
            NotifyOutcomeChanged();
        });
    }

    private static string strStatus(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object ? Str(row, "status") : "";

    // 2C/6A：发起一个在途的教案新版生成任务（原 /jobs），登记到成果服务后可在练习/复测阶段选择等待它。
    // 等待绑定的是这个任务本身（taskId），不是版本序号；生成期间界面仍可操作，选择等待不会占用运行槽。
    private void GenerateLessonVersionClick()
    {
        if (outcomeBusy || outcomeLessonTaskStarting) return;
        outcomeDraftText = outcomeDraftBox?.Text ?? outcomeDraftText;
        outcomeAutoSaveTimer?.Stop();
        _ = StartLessonGenerationAsync(outcomeDraftText);
    }

    private async Task StartLessonGenerationAsync(string text)
    {
        var p = current;
        var service = backend;
        var pid = outcomeRound2Id;
        if (pid.Length == 0 || p == null) return;
        var title = p.DisplayTitle ?? "";
        var username = service?.Username ?? "";
        var session = outcomeSession;
        bool AccountSame() => service != null && ReferenceEquals(backend, service) && service.Username == username;
        bool ViewingSame() => AccountSame() && session == outcomeSession && ReferenceEquals(current, p) && outcomeRound2Id == pid && outcomeOverlay?.Visibility == Visibility.Visible;
        if (service == null || !HasModel)
        {
            outcomeMessage = "尚未连接模型，不能生成新版教案；请先在原工作台选择模型并连接本地服务。";
            RenderOutcome();
            return;
        }
        if (text.Trim().Length == 0)
        {
            outcomeMessage = "草稿为空，不能生成新版教案；请先写入教案草稿。";
            RenderOutcome();
            return;
        }
        if (!TryBeginOutcomeBusy(out var owner)) return;
        outcomeLessonTaskStarting = true;
        RenderOutcome();
        JobInfo? job = null;
        var ct = CancellationToken.None;
        try
        {
            if (text != outcomeSavedContent || outcomeDraft == null)
            {
                var saved = await SaveDraftNowAsync(autoSaved: false, force: outcomeDraft == null);
                if (saved is not (DraftSaveOutcome.Saved or DraftSaveOutcome.NothingToDo))
                {
                    // 草稿保存失败/冲突时不发起 AI 请求；失败提示与重试入口由 SaveDraftNowAsync 给出。
                    return;
                }
            }
            var instruction = (outcomeAiRequest ?? "").Trim();
            var prompt = "【教案新版生成】\n请依据下面这份当前教案草稿，生成一版新的完整教案正文（只输出教案正文，不要解释思考过程）。\n"
                + (instruction.Length > 0 ? $"教师本次修改要求：{instruction}\n" : "")
                + $"\n【当前教案草稿】\n{text}\n";
            job = await service.Submit("lesson", prompt, ModelId, Effort, ct);
            if (AccountSame())
            {
                var reg = await service.Round2Request(HttpMethod.Post, "round2/outcomes" + $"/projects/{pid}/gen-tasks",
                    new Dictionary<string, object?> { ["taskId"] = job.Id, ["kind"] = "lesson" }, ct);
                var taskDoc = Obj(reg, "task");
                outcomeLessonTaskIds.Add(job.Id);
                if (session == outcomeSession)
                    outcomeMessage = $"AI 正在生成第{Str(taskDoc ?? default, "targetNumber")}版教案（在途任务）；可在下方练习/复测阶段选择等待它。";
            }
        }
        catch (Exception ex)
        {
            if (AccountSame() && session == outcomeSession)
                outcomeMessage = ex is ServiceError or HttpRequestException ? "操作未完成：" + ex.Message : "操作失败：" + ex.Message;
            job = null;
        }
        finally
        {
            if (session == outcomeSession) outcomeLessonTaskStarting = false;
            EndOutcomeBusy(owner);
        }
        if (job == null) { if (ViewingSame()) RenderOutcome(); return; }
        if (ViewingSame())
        {
            try { await LoadOutcomeCoreAsync(pid, CancellationToken.None); } catch { }
            RenderOutcome();
            NotifyOutcomeChanged();
        }

        var answer = "";
        var state = "";
        var accountLost = false;
        for (var i = 0; i < 400; i++)
        {
            await Task.Delay(300, CancellationToken.None);
            if (!AccountSame()) { accountLost = true; break; }
            try
            {
                var snap = await service.Poll(job.Id, CancellationToken.None);
                state = snap.State;
                if (state == "completed") { answer = snap.Answer ?? ""; break; }
                if (state is "failed" or "cancelled") break;
            }
            catch (Exception ex)
            {
                if (ViewingSame()) outcomeMessage = "查询新版教案生成进度失败：" + ex.Message;
                state = "failed"; answer = ""; break;
            }
        }
        if (accountLost || !AccountSame()) return;   // 旧账户的晚到结果：不写新账户、不刷新当前界面
        outcomeLessonTaskIds.Remove(job.Id);
        try
        {
            if (state != "completed" || string.IsNullOrWhiteSpace(answer))
            {
                var endState = state == "cancelled" ? "cancelled" : "failed";
                await service.Round2Request(HttpMethod.Post, "round2/outcomes" + $"/projects/{pid}/gen-tasks/{Uri.EscapeDataString(job.Id)}/finish",
                    new Dictionary<string, object?> { ["state"] = endState, ["reason"] = state }, CancellationToken.None);
                if (ViewingSame())
                {
                    await LoadOutcomeCoreAsync(pid, CancellationToken.None);
                    if (ViewingSame())
                        outcomeMessage = $"AI 未能完成新版教案生成（{state}）；未形成版本，等待该任务的阶段已暂停，不会自动发起下游请求。";
                }
            }
            else
            {
                // 任务完成前老师可能继续手改草稿：先经单写者队列尝试落盘；保存失败时编辑框文本
                // 仍保留（LoadOutcomeCoreAsync 不会用手改覆盖本地更新文本），并提示重试。
                var saveFailed = "";
                if (ViewingSame())
                {
                    var saveResult = await SaveDraftNowAsync(autoSaved: true);
                    if (saveResult is DraftSaveOutcome.Failed or DraftSaveOutcome.Conflict)
                        saveFailed = outcomeDraftError.Length > 0 ? outcomeDraftError : "草稿未能确认保存";
                }
                var resp = await service.Round2Request(HttpMethod.Post, "round2/outcomes" + $"/projects/{pid}/versions", new Dictionary<string, object?>
                {
                    ["kind"] = "lesson", ["title"] = title + " · 教案（AI生成）", ["content"] = answer.Trim(),
                    ["source"] = "generated", ["adopt"] = false, ["generatedByTaskId"] = job.Id,
                }, CancellationToken.None);
                var created = Obj(resp, "version");
                if (ViewingSame())
                {
                    outcomeProposal = null;
                    await LoadOutcomeCoreAsync(pid, CancellationToken.None);
                    if (ViewingSame())
                    {
                        if (saveFailed.Length > 0 || outcomeDraftConflict)
                        {
                            outcomeMessage = $"AI 已生成教案第{Str(created ?? default, "number")}版（候选）；但自动保存失败：{saveFailed}。手改内容仍保留在编辑框中，请点「保存草稿」重试。";
                        }
                        else if (HasUnsavedOutcomeDraft)
                        {
                            outcomeMessage = $"AI 已生成教案第{Str(created ?? default, "number")}版（候选，不改变课堂采用）；草稿有更新后的手改尚未保存，仍保留在编辑框中，请点「保存草稿」保存。";
                        }
                        else
                        {
                            outcomeMessage = $"AI 已生成教案第{Str(created ?? default, "number")}版（候选，不改变课堂采用）；等待该任务的阶段按任务身份更新。";
                        }
                        RenderOutcome();
                        NotifyOutcomeChanged();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (ViewingSame()) outcomeMessage = ex is ServiceError or HttpRequestException ? "操作未完成：" + ex.Message : "操作失败：" + ex.Message;
        }
        if (ViewingSame()) RenderOutcome();
    }

    private static bool TryParseOutcomeEdits(string text, out List<Dictionary<string, object?>> edits, out string error, out string label)
    {
        edits = new List<Dictionary<string, object?>>();
        error = "";
        label = "";
        var lineNo = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            var parts = line.Split('|', 5);
            var op = parts[0].Trim().ToLowerInvariant();
            if (op != "replace" && op != "insert" && op != "delete")
            {
                error = $"修改建议第 {lineNo} 行格式有误：操作只能是 replace / insert / delete。";
                edits.Clear();
                return false;
            }
            if (parts.Length < 2 || !int.TryParse(parts[1].Trim(), out var index))
            {
                error = $"修改建议第 {lineNo} 行格式有误：需要段落下标（整数）。";
                edits.Clear();
                return false;
            }
            var find = parts.Length >= 3 ? parts[2] : "";
            var newText = parts.Length >= 4 ? parts[3] : "";
            var occurrence = 0;
            if (parts.Length >= 5 && parts[4].Trim().Length > 0)
            {
                if (!int.TryParse(parts[4].Trim(), out occurrence) || occurrence < 1)
                {
                    error = $"修改建议第 {lineNo} 行格式有误：同文第 N 处必须是大于等于 1 的整数（普通修改留空）。";
                    edits.Clear();
                    return false;
                }
                if (op == "insert")
                {
                    error = $"修改建议第 {lineNo} 行格式有误：insert 按段落下标插入，不支持同文第 N 处。";
                    edits.Clear();
                    return false;
                }
                if (find.Trim().Length == 0)
                {
                    error = $"修改建议第 {lineNo} 行格式有误：指定同文第 N 处时必须填写原段落文字。";
                    edits.Clear();
                    return false;
                }
            }
            else if (op != "insert" && index < 0)
            {
                error = $"修改建议第 {lineNo} 行格式有误：段落下标需 ≥ 0；若改同文靠后的一处，请用「replace|下标|原文|新文|第N处」并把下标写成 -1。";
                edits.Clear();
                return false;
            }
            if (index < -1)
            {
                error = $"修改建议第 {lineNo} 行格式有误：段落下标不能小于 -1。";
                edits.Clear();
                return false;
            }
            edits.Add(new Dictionary<string, object?>
            {
                ["id"] = "e" + (edits.Count + 1), ["op"] = op, ["index"] = index, ["find"] = find,
                ["text"] = newText, ["occurrence"] = occurrence,
            });
        }
        return true;
    }

    private void CreateProposalClick()
    {
        if (outcomeBusy) return;
        outcomeEditsText = outcomeEditsBox?.Text ?? outcomeEditsText;
        var parsed = TryParseOutcomeEdits(outcomeEditsText, out var edits, out var error, out _);
        if (!parsed)
        {
            outcomeMessage = error;
            UpdateOutcomeTransientTexts();
            return;
        }
        if (edits.Count == 0)
        {
            outcomeMessage = "请至少填写一条修改建议（replace|下标|原文|新文 等）。";
            UpdateOutcomeTransientTexts();
            return;
        }
        _ = OutcomeActionAsync(async ct =>
        {
            var pid = outcomeRound2Id;
            var body = new Dictionary<string, object?> { ["baseRevision"] = DraftRevision(), ["edits"] = edits };
            var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/proposals", body, ct);
            outcomeProposal = Obj(resp, "proposal");
            outcomeEditsText = "";
            outcomeMessage = "已生成差异预览：草稿尚未改变，请逐项确认接受或忽略。";
        });
    }

    private void ApplySelectedClick()
    {
        if (outcomeBusy) return;
        var prop = outcomeProposal;
        if (prop is null) return;
        var accept = new List<string>();
        var ignore = new List<string>();
        foreach (var ed in Arr(prop.Value, "edits"))
        {
            var id = Str(ed, "id");
            var box = outcomeAcceptBoxes.TryGetValue(id, out var b) ? b : null;
            if (box?.IsChecked == true) accept.Add(id); else ignore.Add(id);
        }
        // 全部不勾选等于全部忽略：由服务端记录忽略决定并保持草稿原文不变。
        if (accept.Count == 0)
        {
            _ = DecideProposalAsync(Arr(prop.Value, "edits").Select(ed => new Dictionary<string, object?>
            {
                ["id"] = Str(ed, "id"), ["decision"] = "ignore",
            }).ToList());
            return;
        }
        _ = ApplyProposalAsync(new Dictionary<string, object?> { ["accept"] = accept, ["ignore"] = ignore });
    }

    private void IgnoreAllClick()
    {
        if (outcomeBusy) return;
        var prop = outcomeProposal;
        if (prop is null) return;
        _ = DecideProposalAsync(Arr(prop.Value, "edits").Select(ed => new Dictionary<string, object?>
        {
            ["id"] = Str(ed, "id"), ["decision"] = "ignore",
        }).ToList());
    }

    private void AcceptAllClick()
    {
        if (outcomeBusy) return;
        _ = ApplyProposalAsync(new Dictionary<string, object?> { ["accept"] = "all", ["ignore"] = new List<string>() });
    }

    private async Task DecideProposalAsync(List<Dictionary<string, object?>> decisions)
    {
        var prop = outcomeProposal;
        if (prop is null) return;
        var propId = Str(prop.Value, "id");
        await OutcomeActionAsync(async ct =>
        {
            var resp = await Outcome2(HttpMethod.Post, $"/proposals/{Uri.EscapeDataString(propId)}/decide",
                new Dictionary<string, object?> { ["decisions"] = decisions }, ct);
            outcomeProposal = Obj(resp, "proposal") ?? outcomeProposal;
            if (Str(resp, "ignoredAll") == "true")
            {
                await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
                outcomeMessage = "已忽略全部建议，草稿原文保持不变；未形成新版。";
                NotifyOutcomeChanged();
            }
            else if (Str(resp, "applied") == "true")
            {
                var appliedIds = Arr(resp, "appliedIds");
                var ignoredIds = Arr(resp, "ignoredIds");
                await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
                outcomeMessage = $"已应用 {appliedIds.Length} 项修改，忽略 {ignoredIds.Length} 项（原文保留）；草稿已更新但尚未形成新版，可撤销或手动确认。";
                NotifyOutcomeChanged();
            }
            else
            {
                outcomeMessage = "已记录部分选择，仍有未决定的修改；草稿尚未改变。";
            }
        });
    }

    private async Task ApplyProposalAsync(Dictionary<string, object?> body)
    {
        var prop = outcomeProposal;
        if (prop is null) return;
        var propId = Str(prop.Value, "id");
        await OutcomeActionAsync(async ct =>
        {
            var resp = await Outcome2(HttpMethod.Post, $"/proposals/{Uri.EscapeDataString(propId)}/apply", body, ct);
            outcomeProposal = Obj(resp, "proposal") ?? outcomeProposal;
            var applied = Str(resp, "applied") == "true";
            var already = Str(resp, "alreadyApplied") == "true";
            if (applied)
            {
                var appliedIds = Arr(resp, "appliedIds");
                var ignoredIds = Arr(resp, "ignoredIds");
                var ignoredNote = ignoredIds.Length > 0 ? $"忽略 {ignoredIds.Length} 项（原文保留）" : "无忽略项";
                await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
                outcomeMessage = $"已应用 {appliedIds.Length} 项修改，{ignoredNote}；草稿已更新但尚未形成新版，可撤销或手动确认。";
                NotifyOutcomeChanged();
            }
            else if (already)
            {
                await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
                outcomeMessage = "该修改已应用过，未重复应用。";
            }
        });
    }

    private void UndoProposalClick()
    {
        if (outcomeBusy) return;
        var prop = outcomeProposal;
        if (prop is null) return;
        var propId = Str(prop.Value, "id");
        _ = OutcomeActionAsync(async ct =>
        {
            var resp = await Outcome2(HttpMethod.Post, $"/proposals/{Uri.EscapeDataString(propId)}/undo", new Dictionary<string, object?>(), ct);
            outcomeProposal = Obj(resp, "proposal") ?? outcomeProposal;
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
            outcomeMessage = "已整批撤销本次应用，草稿恢复为应用前的内容；此前手改与已采用版本未受影响。";
            NotifyOutcomeChanged();
        });
    }

    private void CancelProposalClick()
    {
        if (outcomeBusy) return;
        var prop = outcomeProposal;
        if (prop is null) return;
        var propId = Str(prop.Value, "id");
        _ = OutcomeActionAsync(async ct =>
        {
            var resp = await Outcome2(HttpMethod.Post, $"/proposals/{Uri.EscapeDataString(propId)}/cancel", new Dictionary<string, object?>(), ct);
            outcomeProposal = Obj(resp, "proposal") ?? outcomeProposal;
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
            outcomeMessage = "已取消预览，草稿未改变。";
        });
    }

    private void DismissProposalClick()
    {
        if (outcomeBusy) return;
        outcomeProposal = null;
        outcomeEditsText = "";
        outcomeMessage = "";
        RenderOutcome();
    }

    // ---------------------------------------------------------------- render

    private string DraftStatusText()
    {
        var unsavedNote = outcomeDraftConflict ? " · 本地手改与服务器较新草稿冲突，尚未保存（仍保留在编辑框）"
            : (HasUnsavedOutcomeDraft ? " · 有尚未保存成功的手改（仍保留在编辑框）" : "");
        if (outcomeDraft is not { } d) return "尚无草稿：在下方输入后自动保存；只有点「确认形成新版」才新增正式版本。" + unsavedNote;
        var rev = Str(d, "revision");
        var auto = Str(d, "autoSaved") == "true";
        var baseId = Str(d, "baseVersionId");
        var baseNote = "";
        if (baseId.Length > 0)
        {
            var bv = outcomeVersions.FirstOrDefault(v => Str(v, "id") == baseId);
            if (bv.ValueKind == JsonValueKind.Object) baseNote = $" · 底稿为第{Str(bv, "number")}版";
        }
        var last = Str(d, "lastConfirmedVersionId");
        var confirmNote = "";
        if (last.Length > 0)
        {
            var lv = outcomeVersions.FirstOrDefault(v => Str(v, "id") == last);
            if (lv.ValueKind == JsonValueKind.Object) confirmNote = $" · 最近确认为第{Str(lv, "number")}版";
        }
        return $"草稿修订 r{rev} · {(auto ? "自动保存" : "已保存")}{baseNote}{confirmNote} · 当前正式版本数 {outcomeVersions.Length}" + unsavedNote;
    }

    private void UpdateOutcomeTransientTexts()
    {
        if (outcomeMessageText != null) outcomeMessageText.Text = outcomeMessage;
        if (outcomeDraftStatus != null) outcomeDraftStatus.Text = DraftStatusText();
    }

    private static string OutcomeKindLabel(string kind) => kind switch
    {
        "lesson" => "教案",
        "exercise" => "练习",
        "review" => "复测",
        _ => kind,
    };

    private static string OutcomeSourceLabel(string source) => source switch
    {
        "manual" => "手动创建",
        "edit" => "编辑确认",
        "ai" => "模型生成",
        "generated" => "模型生成",
        "adapt" => "班级适配",
        "reuse" => "跨年复用",
        "import" => "导入",
        _ => source,
    };

    private static string OutcomeOpLabel(string op) => op switch
    {
        "replace" => "替换",
        "insert" => "插入",
        "delete" => "删除",
        _ => op,
    };

    private static bool IsOutcomeProblem(string message) =>
        message.StartsWith("操作未完成", StringComparison.Ordinal) || message.StartsWith("自动保存失败", StringComparison.Ordinal)
        || message.StartsWith("读取失败", StringComparison.Ordinal) || message.StartsWith("修改建议第", StringComparison.Ordinal)
        || message.StartsWith("请至少", StringComparison.Ordinal)
        || message.StartsWith("AI 未能", StringComparison.Ordinal) || message.StartsWith("草稿为空", StringComparison.Ordinal)
        || message.StartsWith("AI 结果返回时", StringComparison.Ordinal) || message.StartsWith("AI 尚未开始", StringComparison.Ordinal)
        || message.StartsWith("请先写一句", StringComparison.Ordinal);

    private void RenderOutcome()
    {
        if (outcomeBody == null) return;
        outcomeBody.Children.Clear();
        outcomeAcceptBoxes.Clear();
        outcomeDraftBox = null;
        outcomeEditsBox = null;
        outcomeAiRequestBox = null;
        outcomeDraftStatus = null;
        outcomeMessageText = null;
        outcomeMergePreview = null;
        outcomeReplaceSelectionButton = null;
        outcomeInsertSelectionButton = null;
        outcomeSelectionStatus = null;
        outcomeSelectionIndex = -1;
        outcomeSelectionParagraph = "";

        outcomeMessageText = NoteText(outcomeMessage, IsOutcomeProblem(outcomeMessage) ? OutcomeWarnBrush : Muted, 12, new Thickness(0, 0, 8, 6));
        AutomationProperties.SetAutomationId(outcomeMessageText, "TeachingOutcomeMessage");
        outcomeBody.Children.Add(outcomeMessageText);
        if (outcomeBusy)
        {
            outcomeBody.Children.Add(NoteText("正在处理，请稍候…", Muted, 13, new Thickness(4, 10, 8, 4)));
            return;
        }

        // ---- 6A：版本与采用清单
        outcomeBody.Children.Add(SectionTitle("成果版本与采用清单"));
        var adoptedLesson = outcomeAdoptions is { } ad ? Obj(ad, "lesson") : null;
        var adoptedExercise = outcomeAdoptions is { } ad2 ? Obj(ad2, "exercise") : null;
        var adoptText = adoptedLesson is { } al
            ? $"采用清单：教案 第{Str(al, "number")}版《{Str(al, "title")}》"
            : "采用清单：尚未采用教案";
        adoptText += adoptedExercise is { } ae ? $" · 练习 第{Str(ae, "number")}版" : " · 尚未采用练习";
        var adoptLine = NoteText(adoptText, Ink, 12.5, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(adoptLine, "TeachingOutcomeAdoptionLine");
        outcomeBody.Children.Add(adoptLine);
        if (outcomeVersions.Length == 0)
        {
            outcomeBody.Children.Add(NoteText("还没有正式版本。在下方草稿输入内容后点「确认形成新版」，才会形成第 1 版。", Muted, 12, new Thickness(0, 2, 8, 4)));
        }
        foreach (var v in outcomeVersions)
        {
            var vid = Str(v, "id");
            var num = Str(v, "number");
            var adopted = Str(v, "adopted") == "true";
            var title = $"第{num}版 · {OutcomeKindLabel(Str(v, "kind"))}《{Str(v, "title")}》 · {(adopted ? "已采用" : "候选")} · 来源：{OutcomeSourceLabel(Str(v, "source"))}";
            var basedOn = Str(v, "basedOnVersionId");
            if (basedOn.Length > 0)
            {
                var bv = outcomeVersions.FirstOrDefault(x => Str(x, "id") == basedOn);
                title += bv.ValueKind == JsonValueKind.Object ? $" · 基于第{Str(bv, "number")}版" : "";
            }
            var sp = new StackPanel();
            sp.Children.Add(NoteText(title, Ink, 12.5, new Thickness(0, 0, 6, 2)));
            sp.Children.Add(NoteText("内容：" + OutcomeShorten(Str(v, "content").Replace("\n", " ⏎ "), 180), Muted, 12, new Thickness(0, 0, 6, 2)));
            var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            if (!adopted) buttons.Children.Add(OutcomeButton("采用此版", "TeachingOutcomeAdopt_" + vid, () => AdoptVersionClick(vid, num), primary: true));
            else buttons.Children.Add(NoteText("✓ 当前采用", Teal, 12, new Thickness(0, 4, 8, 0)));
            buttons.Children.Add(OutcomeButton("设为草稿底稿", "TeachingOutcomeRevert_" + vid, () => RevertDraftClick(vid, num)));
            sp.Children.Add(buttons);
            outcomeBody.Children.Add(new Border
            {
                Background = OutcomeRowBrush, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 6), Child = sp,
            });
        }

        // ---- 6A/2C：练习 / 复测的教师依赖与独立阶段确认
        if (outcomeStages is { } stageDoc)
        {
            outcomeBody.Children.Add(SectionTitle("教学阶段依据与确认（练习 / 复测）"));
            outcomeBody.Children.Add(NoteText("教师可分别让练习、复测使用「已采用的教案原版」或「等待某个在途教案生成任务」。等待锁定的是当时选中的任务（不是版本序号）：只有该任务自己产出的版本才就绪；任务失败/取消会暂停等待，不会自动换人或发起下游请求。阶段确认只针对该阶段，独立于课堂采用与授课进度。", Muted, 12, new Thickness(0, 0, 8, 5)));
            var adoptedNumber = int.TryParse(Str(stageDoc, "adoptedLessonNumber"), out var an) ? an : 0;
            var lessonTasks = Arr(stageDoc, "lessonTasks");
            // 在途任务列表是“这个项目”的：切换课题/重开浮层后以服务端返回的本项目任务为准，
            // 不能把上一个课题（同名课题）仍在本会话里启动的任务算到当前课题头上。
            var runningLessonTaskCount = 0;
            foreach (var lt in lessonTasks) if (Str(lt, "state") == "running") runningLessonTaskCount++;
            var runningLessonTasks = Math.Max(outcomeLessonTaskIds.Count, runningLessonTaskCount);
            var lessonActionRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            lessonActionRow.Children.Add(OutcomeButton(runningLessonTasks > 0 ? $"请 AI 再生成一版教案（{runningLessonTasks} 个在途）" : "请 AI 生成新版教案（建立可等待的在途任务）",
                "TeachingOutcomeGenerateLesson", () => GenerateLessonVersionClick(), primary: false, enabled: !outcomeLessonTaskStarting));
            if (runningLessonTasks > 0)
                lessonActionRow.Children.Add(NoteText($"当前有 {runningLessonTasks} 个在途教案生成任务：可在下面选择等待其中一个；等待不占运行槽，也不会先发下游请求。", Muted, 12, new Thickness(8, 4, 0, 0)));
            else
                lessonActionRow.Children.Add(NoteText("修改要求写在下方「AI 修改要求」里；生成期间界面可继续操作，等待只锁定这一个任务。", Muted, 11.5, new Thickness(8, 4, 0, 0)));
            outcomeBody.Children.Add(lessonActionRow);
            foreach (var st in Arr(stageDoc, "stages"))
            {
                var stage = Str(st, "stage");
                var label = Str(st, "label");
                if (label.Length == 0) label = stage == "exercise" ? "练习" : "复测";
                var mode = Str(st, "mode");
                var status = Str(st, "status");
                var expected = int.TryParse(Str(st, "expectedNumber"), out var en) ? en : 0;
                var boundNumber = int.TryParse(Str(st, "boundVersionNumber"), out var bn) ? bn : 0;
                var confirmed = Str(st, "confirmed") == "true";
                var waitTaskId = Str(st, "waitTaskId");
                var pauseReason = Str(st, "pauseReason");
                var info = status == "ready"
                    ? $"{label} · 当前依据：教案第{boundNumber}版《{Str(st, "boundTitle")}》（{(Str(st, "boundAdopted") == "true" ? "已采用原版" : "候选版，尚未采用")}） · 阶段{(confirmed ? "已确认" : "未确认")}"
                    : status == "waiting"
                        ? $"{label} · 当前依据：锁定等待在途教案任务（目标第{expected}版教案，尚未就绪，暂不能确认） · 阶段未确认"
                        : status == "paused"
                            ? $"{label} · 等待已暂停：{pauseReason} · 阶段未确认"
                            : $"{label} · 尚未选择教案依据 · 阶段未确认";
                var card = new StackPanel();
                var infoLine = NoteText(info, Ink, 12.5, new Thickness(0, 0, 6, 2));
                AutomationProperties.SetAutomationId(infoLine, "TeachingOutcomeStageStatus_" + stage);
                card.Children.Add(infoLine);
                var choose = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                if (adoptedNumber > 0)
                {
                    var current = mode == "adopted" && status == "ready";
                    choose.Children.Add(OutcomeButton(current ? $"已采用第{adoptedNumber}版（保持）" : $"使用已采用第{adoptedNumber}版",
                        "TeachingOutcomeStageUseAdopted_" + stage, () => SetStageDependencyClick(stage, "adopted", 0),
                        primary: !current && mode == "", enabled: !current));
                }
                for (var ti = 0; ti < lessonTasks.Length; ti++)
                {
                    var t = lessonTasks[ti];
                    var taskId = Str(t, "taskId");
                    if (taskId.Length == 0) continue;
                    var target = int.TryParse(Str(t, "targetNumber"), out var tn) ? tn : 0;
                    var tstate = Str(t, "state");
                    var isThis = mode == "version" && waitTaskId == taskId;
                    var alias = $"在途任务{ti + 1}";
                    var text = isThis && status == "ready" ? $"✓ 已绑定{alias}产出的第{boundNumber}版"
                        : isThis && status == "waiting" ? $"等待{alias}（目标第{target}版）…"
                        : isThis && status == "paused" ? $"{alias}的等待已暂停"
                        : $"等待{alias}（目标第{target}版，{(tstate == "completed" ? "已完成" : "在途")}）";
                    choose.Children.Add(OutcomeButton(text, $"TeachingOutcomeStageWaitTask_{stage}_{taskId}",
                        () => SetStageDependencyClick(stage, "version", target, taskId), enabled: !(isThis && status != "unbound")));
                }
                if (lessonTasks.Length == 0)
                    choose.Children.Add(NoteText("当前没有可等待的教案生成任务：先点上方「请 AI 生成新版教案」建立在途任务，再选择等待它（不按版本序号自动等待或顶替）。", Muted, 11.5, new Thickness(4, 4, 0, 0)));
                if (mode.Length > 0)
                    choose.Children.Add(OutcomeButton(confirmed ? "取消阶段确认" : "确认该阶段",
                        confirmed ? "TeachingOutcomeStageUnconfirm_" + stage : "TeachingOutcomeStageConfirm_" + stage,
                        () => ConfirmStageClick(stage, !confirmed), primary: !confirmed && status == "ready", enabled: status == "ready"));
                if (mode.Length > 0)
                    choose.Children.Add(OutcomeButton(status == "ready" ? "取消该阶段依据" : "取消等待",
                        "TeachingOutcomeStageCancelWait_" + stage, () => CancelStageWaitClick(stage)));
                if (mode.Length > 0)
                    choose.Children.Add(OutcomeButton(status == "ready" ? $"生成{label}版（依据第{boundNumber}版）"
                            : status == "paused" ? $"等待已暂停，暂不能生成{label}版" : $"等待任务产出后生成{label}版",
                        "TeachingOutcomeStageGenerate_" + stage, () => GenerateStageVersionClick(stage), primary: false, enabled: status == "ready"));
                card.Children.Add(choose);
                if (status == "waiting")
                    card.Children.Add(NoteText($"等待锁定选中的在途教案任务（目标第{expected}版）；只有这个任务自己产出的教案版本才就绪，同号的其它任务或手工版本不能顶替。之后仍需教师手动确认该阶段。", Muted, 11.5, new Thickness(0, 2, 6, 2)));
                if (status == "paused")
                    card.Children.Add(NoteText($"{pauseReason}（不会自动换任务；可重新选择一个在途任务，或改回已采用版本。）", Muted, 11.5, new Thickness(0, 2, 6, 2)));
                var stageVersions = Arr(st, "versions");
                if (stageVersions.Length > 0)
                {
                    var made = stageVersions.Select(v => $"第{Str(v, "number")}版（依据教案第{Str(v, "basedOnLessonNumber")}版）");
                    var madeLine = NoteText($"已形成的{label}成果：" + string.Join("；", made), Muted, 11.5, new Thickness(0, 2, 6, 2));
                    AutomationProperties.SetAutomationId(madeLine, "TeachingOutcomeStageVersions_" + stage);
                    card.Children.Add(madeLine);
                }
                outcomeBody.Children.Add(new Border
                {
                    Background = OutcomeRowBrush, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 6), Child = card,
                });
            }
        }

        // ---- 6B：草稿编辑
        outcomeBody.Children.Add(SectionTitle("编辑与草稿（自动保存；手动确认才形成新版）"));
        outcomeDraftStatus = NoteText(DraftStatusText(), Muted, 12, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(outcomeDraftStatus, "TeachingOutcomeDraftStatus");
        outcomeBody.Children.Add(outcomeDraftStatus);
        outcomeSettingDraft = true;
        var draftBox = new TextBox
        {
            Text = outcomeDraftText, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150,
            FontSize = 13, Padding = new Thickness(8), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 2, 8, 0),
        };
        AutomationProperties.SetAutomationId(draftBox, "TeachingOutcomeDraftBox");
        AutomationProperties.SetName(draftBox, "成果草稿内容");
        outcomeDraftBox = draftBox;
        outcomeSettingDraft = false;
        draftBox.TextChanged += (_, _) => OnDraftTextChanged();
        draftBox.SelectionChanged += (_, _) => OnOutcomeDraftSelectionChanged();
        draftBox.PreviewMouseDown += (_, _) => ClearOutcomeSelectionState(updateControls: true);
        draftBox.PreviewKeyDown += (_, _) => ClearOutcomeSelectionState(updateControls: true);
        outcomeBody.Children.Add(draftBox);
        var draftButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        draftButtons.Children.Add(OutcomeButton("保存草稿", "TeachingOutcomeSaveDraft", SaveDraftClick));
        draftButtons.Children.Add(OutcomeButton("确认形成新版", "TeachingOutcomeConfirmDraft", ConfirmDraftClick, primary: true));
        outcomeBody.Children.Add(draftButtons);
        if (outcomeDraftSaveFailed || outcomeDraftConflict)
        {
            // 草稿保存失败/冲突：编辑框里的手改仍在内存中，明确提示并给出可见的重试/重载入口；
            // 不会在用户不知情时覆盖服务器较新的修订。
            var warnStack = new StackPanel();
            warnStack.Children.Add(NoteText(outcomeDraftError.Length > 0 ? outcomeDraftError : (outcomeDraftConflict ? "草稿保存冲突：服务器上已有较新的草稿。" : "草稿尚未保存成功。"),
                OutcomeWarnBrush, 12.5, new Thickness(0, 0, 0, 4)));
            var warnButtons = new WrapPanel();
            warnButtons.Children.Add(OutcomeButton("重试保存", "TeachingOutcomeRetrySave", SaveDraftClick, primary: true));
            if (outcomeDraftConflict)
                warnButtons.Children.Add(OutcomeButton("重新载入服务器草稿", "TeachingOutcomeReloadServerDraft", ReloadServerDraftClick));
            warnStack.Children.Add(warnButtons);
            outcomeBody.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF7, 0xE6)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x40)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 6, 8, 4),
                Child = warnStack,
            });
        }
        outcomeBody.Children.Add(NoteText("编辑内容会自动保存到本机服务；只有手动点「确认形成新版」才新增版本并保留原版。要改用某版内容时，用该版行里的「设为草稿底稿」。", Muted, 12, new Thickness(0, 2, 8, 4)));

        // ---- 6C：修改建议（AI 生成为主入口；逐行文本为可编辑的差异建议）
        outcomeBody.Children.Add(SectionTitle("局部与整篇修改（AI 提建议 → 差异预览 → 接受/忽略 → 可撤销）"));
        outcomeBody.Children.Add(NoteText("写下想怎么改，点「请 AI 生成修改建议」：只把当前草稿、你的要求和学科年级交给原有 AI 任务（不发送学情、偏好、模板或授课进度）。AI 只生成差异预览，草稿在逐项确认前不会改变。", Muted, 12, new Thickness(0, 0, 8, 4)));
        var aiBox = new TextBox
        {
            Text = outcomeAiRequest, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, Height = 32,
            FontSize = 12.5, Padding = new Thickness(8, 5, 8, 5), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, Margin = new Thickness(0, 2, 8, 0),
        };
        AutomationProperties.SetAutomationId(aiBox, "TeachingOutcomeAiRequest");
        AutomationProperties.SetName(aiBox, "AI 修改要求");
        outcomeAiRequestBox = aiBox;
        aiBox.TextChanged += (_, _) => { if (!outcomeBusy) outcomeAiRequest = aiBox.Text ?? ""; };
        outcomeBody.Children.Add(aiBox);
        var aiButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        aiButtons.Children.Add(OutcomeButton(outcomeAiPending ? "AI 正在生成修改建议…" : "请 AI 生成修改建议",
            "TeachingOutcomeAiSuggest", AiProposeClick, primary: true, enabled: !outcomeAiPending));
        outcomeBody.Children.Add(aiButtons);
        var selectButtons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        outcomeReplaceSelectionButton = OutcomeButton("替换选中内容（AI）", "TeachingOutcomeReplaceSelection",
            () => RunSelectionAiClick("replace"), primary: false, enabled: false);
        outcomeInsertSelectionButton = OutcomeButton("在选段下方插入（AI）", "TeachingOutcomeInsertAfterSelection",
            () => RunSelectionAiClick("insert"), primary: false, enabled: false);
        selectButtons.Children.Add(outcomeReplaceSelectionButton);
        selectButtons.Children.Add(outcomeInsertSelectionButton);
        outcomeBody.Children.Add(selectButtons);
        outcomeSelectionStatus = NoteText("局部选段：在上方草稿中选中同一段内的文字，再填写上面的要求；AI 只会在该段替换或在选段下方插入，不改其他段或同文其他位置。",
            Muted, 12, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(outcomeSelectionStatus, "TeachingOutcomeSelectionStatus");
        outcomeBody.Children.Add(outcomeSelectionStatus);
        outcomeBody.Children.Add(NoteText("AI 给出的建议会显示在下方（也可直接改写建议行再生成预览）。每条建议一行（下标从 0 开始；insert 插在该段之后，-1 为最前）：replace|下标|原段落文字|新文字　·　insert|下标|(留空)|插入文字　·　delete|下标|原段落文字|(留空)", Muted, 12, new Thickness(0, 8, 8, 4)));
        var editsBox = new TextBox
        {
            Text = outcomeEditsText, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 62,
            FontSize = 12.5, Padding = new Thickness(8), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 2, 8, 0),
        };
        AutomationProperties.SetAutomationId(editsBox, "TeachingOutcomeEditsInput");
        AutomationProperties.SetName(editsBox, "修改建议（每行一条）");
        outcomeEditsBox = editsBox;
        editsBox.TextChanged += (_, _) => { if (!outcomeBusy) outcomeEditsText = editsBox.Text ?? ""; };
        outcomeBody.Children.Add(editsBox);
        var editButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        editButtons.Children.Add(OutcomeButton("按建议行生成差异预览", "TeachingOutcomeCreateProposal", CreateProposalClick));
        outcomeBody.Children.Add(editButtons);
        if (outcomeProposal is { } prop) BuildOutcomeProposalView(prop);

        outcomeBody.Children.Add(NoteText("说明：成果版本与草稿保存于本地 /round2/outcomes；确认或采用不会改动原版工作台草稿、已采用的其它版本，也不会自动写入授课进度。", Muted, 11.5, new Thickness(0, 10, 8, 4)));
        BuildOutcomeReuseSections();
    }

    private void BuildOutcomeProposalView(JsonElement prop)
    {
        if (outcomeBody == null) return;
        var status = Str(prop, "status");
        var mode = Str(prop, "mode");
        var edits = Arr(prop, "edits");
        var applied = Arr(prop, "appliedIds").Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText()).ToHashSet();
        var ignored = Arr(prop, "ignoredIds").Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText()).ToHashSet();
        var statusText = status switch
        {
            "preview" => $"待确认预览（{edits.Length} 项，草稿尚未改变）",
            "applied" => $"已应用（接受 {applied.Count} 项 · 忽略 {ignored.Count} 项）",
            "ignored" => "已全部忽略（原文保留，草稿未改变）",
            "cancelled" => "已取消预览（草稿未改变）",
            "undone" => "已撤销（草稿已恢复为应用前内容）",
            _ => status,
        };
        var headText = $"修改建议 · {(mode == "whole" ? "整篇" : "局部")} · {statusText}";
        var headLine = NoteText(headText, Ink, 13, new Thickness(0, 10, 8, 4));
        AutomationProperties.SetAutomationId(headLine, "TeachingOutcomeProposalHead");
        outcomeBody.Children.Add(headLine);
        foreach (var ed in edits)
        {
            var id = Str(ed, "id");
            var op = Str(ed, "op");
            var idx = Str(ed, "index");
            var find = Str(ed, "find");
            var text = Str(ed, "text");
            var segLabel = $"第{(int.TryParse(idx, out var pi) ? pi + 1 : 0)}段";
            if (int.TryParse(Str(ed, "occurrence"), out var occ) && occ > 0) segLabel += $" · 同文第{occ}处";
            var mark = status switch
            {
                "applied" => applied.Contains(id) ? "✓ 已应用" : "✗ 已忽略（原文保留）",
                "ignored" => "✗ 已忽略（原文保留）",
                "undone" => "已撤销",
                "cancelled" => "已取消",
                _ => "",
            };
            var line = new StackPanel();
            if (status == "preview")
            {
                var cb = new CheckBox
                {
                    Content = $"{OutcomeOpLabel(op)} · {segLabel}（勾选=接受，取消勾选=忽略）", IsChecked = true,
                    Margin = new Thickness(0, 0, 8, 0), Foreground = Ink, FontSize = 12.5,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(cb, "TeachingOutcomeAccept_" + id);
                outcomeAcceptBoxes[id] = cb;
                cb.Checked += (_, _) => UpdateOutcomeMergePreview(prop);
                cb.Unchecked += (_, _) => UpdateOutcomeMergePreview(prop);
                line.Children.Add(cb);
            }
            else
            {
                var l = NoteText($"{OutcomeOpLabel(op)} · {segLabel} · {mark}", Ink, 12.5, new Thickness(0, 0, 8, 0));
                AutomationProperties.SetAutomationId(l, "TeachingOutcomeItemState_" + id);
                line.Children.Add(l);
            }
            if (op == "replace" || op == "delete") line.Children.Add(NoteText("− 原文：" + OutcomeShorten(find, 400), OutcomeDelBrush, 12.5, new Thickness(0, 2, 8, 0)));
            if (op == "replace" || op == "insert") line.Children.Add(NoteText("＋ 新文：" + OutcomeShorten(text, 400), OutcomeAddBrush, 12.5, new Thickness(0, 2, 8, 0)));
            if (op == "delete") line.Children.Add(NoteText("＋ 删除该段（不保留）", OutcomeAddBrush, 12.5, new Thickness(0, 2, 8, 0)));
            if (op == "insert" && int.TryParse(idx, out var insIdx))
                line.Children.Add(NoteText(insIdx < 0 ? "插入位置：最前" : $"插入位置：第{insIdx + 1}段之后", Muted, 11.5, new Thickness(0, 2, 8, 0)));
            outcomeBody.Children.Add(new Border
            {
                Background = OutcomeRowBrush, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 5), Child = line,
            });
        }
        if (status == "preview")
        {
            var merged = ComputeOutcomePreview(Str(outcomeDraft ?? default, "content"), edits,
                outcomeAcceptBoxes.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToHashSet());
            outcomeBody.Children.Add(NoteText("合并预览（随勾选实时更新，仅预览当前接受项；尚未写入草稿）：", Muted, 12, new Thickness(0, 4, 8, 2)));
            var pv = new TextBox
            {
                Text = merged, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110,
                FontSize = 12.5, Padding = new Thickness(8), BorderBrush = Line, BorderThickness = new Thickness(1),
                Background = Brushes.White, Foreground = Ink, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 8, 0),
            };
            AutomationProperties.SetAutomationId(pv, "TeachingOutcomeMergePreview");
            AutomationProperties.SetName(pv, "合并预览（当前勾选接受后的草稿）");
            outcomeMergePreview = pv;
            outcomeBody.Children.Add(pv);
        }
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (status == "preview")
        {
            row.Children.Add(OutcomeButton("应用所选（勾选接受、未勾选忽略）", "TeachingOutcomeApplySelected", ApplySelectedClick, primary: true));
            row.Children.Add(OutcomeButton("全部接受", "TeachingOutcomeAcceptAll", AcceptAllClick));
            row.Children.Add(OutcomeButton("全部忽略", "TeachingOutcomeIgnoreAll", IgnoreAllClick));
            row.Children.Add(OutcomeButton("取消预览", "TeachingOutcomeCancelProposal", CancelProposalClick));
        }
        else if (status == "applied")
        {
            row.Children.Add(OutcomeButton("撤销本次应用", "TeachingOutcomeUndo", UndoProposalClick, primary: true));
            row.Children.Add(OutcomeButton("关闭预览", "TeachingOutcomeDismissProposal", DismissProposalClick));
        }
        else
        {
            row.Children.Add(OutcomeButton("关闭预览", "TeachingOutcomeDismissProposal", DismissProposalClick));
        }
        outcomeBody.Children.Add(row);
    }

    private static string OutcomeShorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // 合并预览只为展示：按段落下标模拟接受全部勾选项后的结果，实际应用由服务端完成并校验锚点与手改冲突。
    private void UpdateOutcomeMergePreview(JsonElement prop)
    {
        if (outcomeMergePreview == null || Str(prop, "status") != "preview") return;
        var accepted = outcomeAcceptBoxes.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToHashSet();
        outcomeMergePreview.Text = ComputeOutcomePreview(Str(outcomeDraft ?? default, "content"), Arr(prop, "edits"), accepted);
    }

    private static string ComputeOutcomePreview(string baseContent, JsonElement[] edits, HashSet<string>? accepted = null)
    {
        var paras = baseContent == "" ? new List<string>() : baseContent.Split('\n').ToList();
        var byIndex = new Dictionary<int, List<JsonElement>>();
        foreach (var e in edits)
        {
            if (accepted != null && !accepted.Contains(Str(e, "id"))) continue;
            if (!int.TryParse(Str(e, "index"), out var idx)) continue;
            if (!byIndex.TryGetValue(idx, out var list)) { list = new List<JsonElement>(); byIndex[idx] = list; }
            list.Add(e);
        }
        var outp = new List<string>();
        for (var i = -1; i < paras.Count; i++)
        {
            if (i >= 0)
            {
                var done = false;
                if (byIndex.TryGetValue(i, out var list))
                {
                    foreach (var e in list)
                    {
                        var op = Str(e, "op");
                        if (op == "replace") { outp.Add(Str(e, "text")); done = true; }
                        else if (op == "delete") done = true;
                    }
                }
                if (!done) outp.Add(paras[i]);
            }
            if (byIndex.TryGetValue(i, out var inserts))
            {
                foreach (var e in inserts)
                {
                    if (Str(e, "op") == "insert") outp.Add(Str(e, "text"));
                }
            }
        }
        return string.Join("\n", outp);
    }

    // ---------------------------------------------------------------- 6C：AI 修改建议
    // 走应用原有 AI 任务链路（POST /jobs → GET /jobs/{id}，与 5C 进度提取同一机制）。
    // 只发送教师要求、当前草稿与学科/年级标签，不发送学情、偏好、模板或授课进度。
    // AI 只能产出差异预览：锚点不符的建议一律丢弃，绝不直接写入草稿或版本；仍需教师逐项接受。
    private void ClearOutcomeSelectionState(bool updateControls)
    {
        outcomeSelectionIndex = -1;
        outcomeSelectionParagraph = "";
        if (updateControls) RefreshOutcomeSelectionControls();
    }

    private void RefreshOutcomeSelectionControls(string? text = null)
    {
        var valid = outcomeSelectionIndex >= 0 && outcomeSelectionParagraph.Length > 0;
        if (outcomeReplaceSelectionButton != null) outcomeReplaceSelectionButton.IsEnabled = valid;
        if (outcomeInsertSelectionButton != null) outcomeInsertSelectionButton.IsEnabled = valid;
        if (outcomeSelectionStatus != null)
            outcomeSelectionStatus.Text = text ?? (valid
                ? $"已选第{outcomeSelectionIndex + 1}段：局部替换会整段改写该段，插入会紧接在该段之后；同文其他位置和其他段保持不动。"
                : "局部选段：在上方草稿中选中同一段内的文字，再填写上面的要求；AI 只会在该段替换或在选段下方插入，不改其他段或同文其他位置。");
    }

    private void OnOutcomeDraftSelectionChanged()
    {
        if (outcomeSettingDraft || outcomeDraftBox == null) return;
        var box = outcomeDraftBox;
        var text = box.Text ?? "";
        var start = box.SelectionStart;
        var length = box.SelectionLength;
        if (length <= 0 || start < 0 || start + length > text.Length) return;
        var selected = text.Substring(start, length);
        if (selected.Contains('\n'))
        {
            ClearOutcomeSelectionState(updateControls: false);
            RefreshOutcomeSelectionControls("局部选段只支持同一段内的文字（整段处理该段）；跨段修改请直接用上面的整篇建议。");
            return;
        }
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', start);
        if (lineEnd < 0) lineEnd = text.Length;
        var index = 0;
        for (var i = 0; i < lineStart; i++) if (text[i] == '\n') index++;
        var paragraph = lineStart <= lineEnd && lineEnd <= text.Length ? text[lineStart..lineEnd] : "";
        if (paragraph.Trim().Length == 0)
        {
            ClearOutcomeSelectionState(updateControls: false);
            RefreshOutcomeSelectionControls("选中的是空段：请先在草稿中给这一段写入内容，再使用局部选段修改。");
            return;
        }
        outcomeSelectionIndex = index;
        outcomeSelectionParagraph = paragraph;
        RefreshOutcomeSelectionControls();
    }

    private void RunSelectionAiClick(string op)
    {
        if (outcomeBusy || outcomeAiPending) return;
        outcomeAiRequest = outcomeAiRequestBox?.Text ?? outcomeAiRequest;
        outcomeEditsText = outcomeEditsBox?.Text ?? outcomeEditsText;
        if (outcomeSelectionIndex < 0 || outcomeSelectionParagraph.Length == 0)
        {
            outcomeMessage = "请先在草稿中选中同一段内的文字，再点「替换选中内容」或「在选段下方插入」。";
            UpdateOutcomeTransientTexts();
            return;
        }
        var request = (outcomeAiRequest ?? "").Trim();
        if (request.Length == 0)
        {
            outcomeMessage = "请先写一句想怎么改（例如：把这段改成更具体的易错提醒），再使用局部选段 AI。";
            UpdateOutcomeTransientTexts();
            return;
        }
        _ = RunAiProposalAsync(request, op, outcomeSelectionIndex, outcomeSelectionParagraph);
    }

    private void AiProposeClick()
    {
        if (outcomeBusy || outcomeAiPending) return;
        outcomeAiRequest = outcomeAiRequestBox?.Text ?? outcomeAiRequest;
        outcomeEditsText = outcomeEditsBox?.Text ?? outcomeEditsText;
        var request = (outcomeAiRequest ?? "").Trim();
        if (request.Length == 0)
        {
            outcomeMessage = "请先写一句想怎么改（例如：把导入环节缩短，并补一条易错提醒），再请 AI 生成修改建议。";
            UpdateOutcomeTransientTexts();
            return;
        }
        _ = RunAiProposalAsync(request);
    }

    // AI 等待期间不锁死编辑框：教师可以继续手改并自动保存；若草稿在等待期间变化，
    // 迟到建议会被丢弃（服务端也会用 baseRevision 拒绝陈旧预览），确保手改内容不被覆盖。
    private async Task RunAiProposalAsync(string request, string? selectionOp = null, int selectionIndex = -1, string selectionText = "")
    {
        if (OutcomeBusy || outcomeAiPending) return;
        var token = ++outcomeAiToken;
        var pid = outcomeRound2Id;
        var p = current;
        var session = outcomeSession;
        bool StillCurrent() => token == outcomeAiToken && session == outcomeSession && pid == outcomeRound2Id && ReferenceEquals(p, current);
        if (pid.Length == 0 || p == null) return;
        outcomeAutoSaveTimer?.Stop();
        outcomeAiPending = true;
        outcomeMessage = "AI 正在生成修改建议…草稿仍可继续编辑；在结果返回前不会改动草稿。";
        RenderOutcome();
        try
        {
            var snapshotText = outcomeDraftBox != null ? (outcomeDraftBox.Text ?? "") : (outcomeDraft is { } dd ? Str(dd, "content") : outcomeDraftText);
            if (snapshotText != outcomeSavedContent || outcomeDraft == null)
            {
                // 先把本次 AI 要依据的草稿经单写者队列落盘（不与自动保存并发），保证 baseRevision 与内容一致。
                var saveResult = await SaveDraftNowAsync(autoSaved: true, force: outcomeDraft == null);
                if (!StillCurrent()) return;
                if (saveResult is DraftSaveOutcome.Failed or DraftSaveOutcome.Conflict)
                {
                    outcomeMessage = (outcomeDraftError.Length > 0 ? outcomeDraftError + " " : "草稿未能保存。") + "本次未发送 AI 请求；草稿仍在编辑框中，可先重试保存。";
                    return;
                }
                if (saveResult == DraftSaveOutcome.Cancelled) return;
            }
            if (!StillCurrent()) return;
            var liveAtStart = outcomeDraftBox?.Text ?? outcomeDraftText;
            if (liveAtStart != snapshotText || Str(outcomeDraft ?? default, "content") != snapshotText)
            {
                outcomeMessage = "AI 尚未开始：草稿刚被修改，请再次点「请 AI 生成修改建议」以最新草稿为准。";
                return;
            }
            var paras = SplitOutcomeParagraphs(snapshotText);
            if (paras.Count == 0)
            {
                outcomeMessage = "草稿为空：请先在上方写好成果内容并保存，再请 AI 提出修改建议。";
                return;
            }
            if (selectionOp != null && (selectionIndex < 0 || selectionIndex >= paras.Count || paras[selectionIndex] != selectionText))
            {
                outcomeMessage = "选中的草稿段落已变化，请重新在草稿中选中同一段后再试；本次未发送 AI 请求。";
                return;
            }
            var baseRevision = DraftRevision();
            outcomeMessage = "AI 正在生成修改建议…（草稿可继续编辑；若期间手改，迟到结果会被丢弃且不会写入草稿）";
            UpdateOutcomeTransientTexts();
            var edits = await SuggestOutcomeEditsWithAiAsync(p, snapshotText, request, CancellationToken.None,
                selectionOp, selectionIndex, selectionText);
            if (!StillCurrent()) return;
            // 若此刻另有保存/确认在进行，等它收尾后再用 revision+内容双重判断；任何手改都会导致迟到结果被丢弃。
            for (var i = 0; i < 80 && OutcomeBusy; i++)
            {
                await Task.Delay(50);
                if (!StillCurrent()) return;
            }
            var liveNow = outcomeDraftBox?.Text ?? outcomeDraftText;
            if (OutcomeBusy || liveNow != snapshotText || Str(outcomeDraft ?? default, "content") != snapshotText || DraftRevision() != baseRevision)
            {
                outcomeMessage = "AI 结果返回时草稿已被修改或仍在保存；为避免覆盖手改，本次未生成预览，请以最新草稿重新生成。";
                return;
            }
            if (edits.Count == 0)
            {
                outcomeMessage = "AI 未能给出可用的修改建议（不猜测、不写入任何内容）：请换个说法重试，或在下方直接填写建议行。";
                return;
            }
            if (selectionOp != null)
            {
                edits = edits.Where(e =>
                {
                    var op = e.TryGetValue("op", out var ov) ? ov as string : null;
                    var idx = e.TryGetValue("index", out var iv) && iv is int ii ? ii : -2;
                    if (op != selectionOp || idx != selectionIndex) return false;
                    return selectionOp == "insert" || (e.TryGetValue("find", out var fv) && (fv as string) == selectionText);
                }).Take(1).ToList();
                if (edits.Count == 0)
                {
                    outcomeMessage = $"AI 未能给出针对第{selectionIndex + 1}段的可用局部建议（不猜测、不写入任何内容）：请换个说法重试。";
                    return;
                }
            }
            // 预览登记是独立的异步动作：只拥有自己取得的忙碌权，结束时只在仍是自己 owner 且 token/session 未变时释放，
            // 不清除其它动作（如手动保存/AI 生成新版）持有的 outcomeBusy。
            if (!TryBeginOutcomeBusy(out var owner)) return;
            try
            {
                var body = new Dictionary<string, object?> { ["baseRevision"] = baseRevision, ["edits"] = edits };
                var resp = await Outcome2(HttpMethod.Post, $"/projects/{pid}/proposals", body, CancellationToken.None);
                if (!StillCurrent()) return;
                outcomeProposal = Obj(resp, "proposal");
                var lines = new List<string>();
                foreach (var e in edits)
                {
                    var occ = e.TryGetValue("occurrence", out var ov) && ov is int oi && oi > 0 ? "|" + oi : "";
                    lines.Add((string?)e["op"] + "|" + e["index"] + "|" + ((string?)e["find"] ?? "") + "|" + ((string?)e["text"] ?? "") + occ);
                }
                outcomeEditsText = string.Join("\n", lines);
                outcomeMessage = selectionOp != null
                    ? $"AI 已针对第{selectionIndex + 1}段提出 1 条{(selectionOp == "insert" ? "插入" : "替换")}建议（差异预览，草稿尚未改变）：请确认接受或忽略。"
                    : $"AI 已提出 {edits.Count} 条修改建议（差异预览，草稿尚未改变）：请逐项确认接受或忽略。";
            }
            finally
            {
                EndOutcomeBusy(owner);
            }
        }
        catch (Exception ex)
        {
            if (StillCurrent())
                outcomeMessage = ex is ServiceError or HttpRequestException ? "操作未完成：" + ex.Message : "操作失败：" + ex.Message;
        }
        finally
        {
            if (token == outcomeAiToken && session == outcomeSession)
            {
                outcomeAiPending = false;
                RenderOutcome();
            }
        }
    }

    private async Task<List<Dictionary<string, object?>>> SuggestOutcomeEditsWithAiAsync(TeachingProject? p, string draftText, string request, CancellationToken ct,
        string? selectionOp = null, int selectionIndex = -1, string selectionText = "")
    {
        var result = new List<Dictionary<string, object?>>();
        var service = backend;
        if (service == null || !HasModel) return result;
        var paras = SplitOutcomeParagraphs(draftText);
        var prompt = selectionOp != null
            ? BuildOutcomeSelectionPrompt(p?.Subject ?? "", p?.Grade ?? "", draftText, request, selectionOp, selectionIndex, selectionText)
            : BuildOutcomeEditPrompt(p?.Subject ?? "", p?.Grade ?? "", draftText, request);
        try
        {
            var job = await service.Submit("lesson", prompt, ModelId, Effort, ct);
            var answer = "";
            for (var i = 0; i < 300; i++)
            {
                await Task.Delay(300, ct);
                var snap = await service.Poll(job.Id, ct);
                if (snap.State == "completed") { answer = snap.Answer ?? ""; break; }
                if (snap.State is "failed" or "cancelled") break;
            }
            result = NormalizeOutcomeAiEdits(answer, paras);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { result.Clear(); }
        return result;
    }

    private static List<string> SplitOutcomeParagraphs(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(x => x.TrimEnd()).ToList();

    private static string BuildOutcomeEditPrompt(string subject, string grade, string draftText, string request)
    {
        var paras = SplitOutcomeParagraphs(draftText);
        var sb = new StringBuilder();
        sb.Append("【成果修改建议】请根据教师的要求，对下面的成果草稿逐段提出修改建议。\n");
        sb.Append("规则：\n");
        sb.Append("1. 只依据教师的要求修改；未涉及的段落保持不动，不要整篇重写。\n");
        sb.Append("2. 段落编号从 0 开始（按换行分段）；只对教师要求涉及的段提出建议。\n");
        sb.Append("3. op 只能是 replace（替换整段）、insert（在该段之后插入新段；index=-1 表示插在最前）、delete（删除该段）。\n");
        sb.Append("4. replace/delete 的 find 必须逐字等于该段原文；insert 的 find 留空。\n");
        sb.Append("5. 同一段原文在草稿中出现多次时：index 写实际段落下标；只改第 2 处等同文靠后位置时，必须同时写 occurrence（从 1 开始，表示同文第几处）。不改重复段时 occurrence 可省略或写 0；insert 不使用 occurrence。不允许含糊地猜第一处。\n");
        sb.Append("6. insert 插在指定段之后；可在替换/删除同一段的同时，再给它一条 insert（index 相同）在其后新增一段；但同一段最多一条 replace/delete，同一位置最多一条 insert。\n");
        sb.Append("7. 只输出 JSON，不要 Markdown、不要解释；text 里只放修改后的原文，不夹带说明。格式：{\"edits\":[{\"op\":\"replace\",\"index\":5,\"find\":\"同一句\",\"text\":\"新句\",\"occurrence\":2},{\"op\":\"insert\",\"index\":3,\"find\":\"\",\"text\":\"插入的新段\"}]}\n");
        sb.Append("学科：").Append(subject.Length > 0 ? subject : "未指定").Append("；年级：").Append(grade.Length > 0 ? grade : "未指定").Append('\n');
        sb.Append("教师要求：").Append(request).Append('\n');
        sb.Append("当前草稿（共 ").Append(paras.Count).Append(" 段）：\n");
        for (var i = 0; i < paras.Count; i++) sb.Append('[').Append(i).Append("] ").Append(paras[i]).Append('\n');
        return sb.ToString();
    }

    private static string BuildOutcomeSelectionPrompt(string subject, string grade, string draftText, string request, string op, int index, string selectedParagraph)
    {
        var paras = SplitOutcomeParagraphs(draftText);
        var sb = new StringBuilder();
        sb.Append("【局部选段修改｜").Append(op).Append("】请只针对教师选中的这一段提出恰好 1 条修改建议。\n");
        sb.Append("目标段落下标：").Append(index).Append('\n');
        sb.Append("选中原文（整段）：").Append(selectedParagraph).Append('\n');
        sb.Append("规则：\n");
        sb.Append("1. 只输出一条建议，绝不改动其他段落或同文的其他位置；只输出 JSON，不要 Markdown、不要解释。\n");
        if (op == "insert")
            sb.Append("2. op 必须是 insert；index 必须是上面的目标下标（紧接该段之后插入一段）；find 为空字符串；text 只放新段落的原文，不夹带“AI解释”或修改说明。\n");
        else
            sb.Append("2. op 必须是 replace；index 必须是上面的目标下标；find 必须逐字等于上面的“选中原文（整段）”；text 只放按教师要求改写后的完整段落，不夹带解释。\n");
        sb.Append("3. 格式：{\"edits\":[{\"op\":\"").Append(op).Append("\",\"index\":").Append(index).Append("\",\"find\":\"")
            .Append(op == "insert" ? "" : "原整段文字").Append("\",\"text\":\"修改后的原文\"}]}\n");
        sb.Append("学科：").Append(subject.Length > 0 ? subject : "未指定").Append("；年级：").Append(grade.Length > 0 ? grade : "未指定").Append('\n');
        sb.Append("教师要求：").Append(request).Append('\n');
        sb.Append("当前草稿（共 ").Append(paras.Count).Append(" 段）：\n");
        for (var i = 0; i < paras.Count; i++) sb.Append('[').Append(i).Append("] ").Append(paras[i]).Append('\n');
        return sb.ToString();
    }

    private static List<Dictionary<string, object?>> NormalizeOutcomeAiEdits(string raw, List<string> paras)
    {
        var result = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        var text = raw.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        JsonDocument doc;
        try
        {
            if (start >= 0 && end > start) doc = JsonDocument.Parse(text[start..(end + 1)]);
            else if (text.StartsWith("[", StringComparison.Ordinal)) doc = JsonDocument.Parse(text);
            else return result;
        }
        catch (JsonException) { return result; }
        using (doc)
        {
            var root = doc.RootElement;
            var arr = default(JsonElement);
            if (root.ValueKind == JsonValueKind.Array) arr = root;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("edits", out var list) && list.ValueKind == JsonValueKind.Array) arr = list;
            if (arr.ValueKind != JsonValueKind.Array) return result;
            var used = new HashSet<string>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object || result.Count >= 12) continue;
                var op = (ReadAiStr(el, "op") ?? "").Trim().ToLowerInvariant();
                if (op != "replace" && op != "insert" && op != "delete") continue;
                if (!TryReadAiInt(el, "index", out var index)) continue;
                var find = ReadAiStr(el, "find") ?? "";
                var newText = ReadAiStr(el, "text") ?? "";
                var occurrence = 0;
                if (el.TryGetProperty("occurrence", out _) && (!TryReadAiInt(el, "occurrence", out occurrence) || occurrence < 0)) continue;
                if (op == "insert")
                {
                    if (index < -1 || index >= paras.Count || newText.Trim().Length == 0) continue;
                    newText = newText.Trim();
                    find = "";
                    occurrence = 0;
                }
                else
                {
                    if (find.Length > 0)
                    {
                        // 只接受逐字匹配的锚点；同文出现多处时必须由 occurrence/下标明确指定，绝不猜第一处。
                        var hits = new List<int>();
                        for (var i = 0; i < paras.Count; i++) if (paras[i] == find) hits.Add(i);
                        if (hits.Count == 0) continue;
                        if (occurrence > 0)
                        {
                            if (occurrence > hits.Count) continue;
                            var target = hits[occurrence - 1];
                            if (index >= 0 && index != target) continue;
                            index = target;
                        }
                        else if (index >= 0 && index < paras.Count && paras[index] == find)
                        {
                            if (hits.Count > 1) occurrence = hits.IndexOf(index) + 1;
                        }
                        else if (hits.Count == 1)
                        {
                            index = hits[0];
                        }
                        else continue;
                        if (index < 0 || index >= paras.Count || paras[index] != find) continue;
                    }
                    else
                    {
                        if (occurrence > 0 || index < 0 || index >= paras.Count) continue;
                    }
                    if (index < 0 || index >= paras.Count) continue;
                    find = paras[index];
                    if (op == "replace")
                    {
                        newText = newText.Trim();
                        if (newText.Length == 0 || newText == find) continue;
                    }
                    else newText = "";
                }
                // insert 紧跟指定段之后，与同一段的 replace/delete 不重叠；但同类操作同一位置只能有一条，避免服务端拒绝整批或静默丢项。
                if (!used.Add((op == "insert" ? "insert:" : "modify:") + index)) continue;
                result.Add(new Dictionary<string, object?>
                {
                    ["id"] = "e" + (result.Count + 1), ["op"] = op, ["index"] = index, ["find"] = find,
                    ["text"] = newText, ["occurrence"] = occurrence,
                });
            }
        }
        return result;
    }

    private static string? ReadAiStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool TryReadAiInt(JsonElement el, string name, out int value)
    {
        value = 0;
        if (!el.TryGetProperty(name, out var v)) return false;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out value)) return true;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out value)) return true;
        return false;
    }

    private Button OutcomeButton(string text, string id, Action click, bool primary = false, bool enabled = true, bool whileBusy = false)
    {
        var b = new Button
        {
            Content = text, FontSize = 12, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4),
            Cursor = System.Windows.Input.Cursors.Hand, IsEnabled = enabled,
            Foreground = primary ? Brushes.White : Teal,
            Background = primary ? Teal : PaleTeal,
            BorderBrush = primary ? Teal : Line,
            BorderThickness = new Thickness(1),
        };
        b.Click += (_, _) => { if (whileBusy || !outcomeBusy) click(); };
        AutomationProperties.SetAutomationId(b, id);
        AutomationProperties.SetName(b, text);
        return b;
    }
}
