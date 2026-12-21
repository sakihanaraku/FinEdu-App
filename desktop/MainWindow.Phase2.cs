using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FinEduApp;

// Phase 2A keeps everything in memory: actions, labels and targets are turn metadata on the
// existing conversation timeline. StudioApi persistence/context selection belongs to Phase 2B.
public partial class MainWindow
{
    private ChatMessage? followTarget;

    private string CurrentActionCode => mode.ActionCode(activeAccount);
    private string CurrentActionLabel => mode.ActionLabel(activeAccount);

    /// <summary>
    /// Entry.Mode is only a stable role/permission anchor (teacher: 备课讨论, student: 学习教练).
    /// The action a conversation was opened with and every later turn live on its messages.
    /// </summary>
    private Mode ConversationAnchor(string? owner) => Options[owner == "teacher" ? 0 : 1];

    /// <summary>Resolve a completed/last turn's action for highlighting its mode radio.</summary>
    private Mode Phase2ActionFor(Entry entry)
    {
        var code = entry.Messages.LastOrDefault(message =>
            message.Role == "assistant" && message.ActionCode.Length > 0)?.ActionCode
            ?? entry.ActionCode;
        return Options.FirstOrDefault(option => option.ActionCode(entry.Owner) == code)
            ?? Options.FirstOrDefault(option => option.ActionCode(activeAccount) == code)
            ?? ConversationAnchor(entry.Owner);
    }

    /// <summary>Only the selected conversation's completed assistant result can be a target.</summary>
    private ChatMessage? SelectedFollowTarget =>
        Selected is { } entry && followTarget is { } target &&
        entry.Messages.Contains(target) && target.CanFollowUp
            ? target
            : null;

    private readonly record struct Phase2ActionCopy(string Hint, string Welcome, string Caption);

    private Phase2ActionCopy ActionCopy()
    {
        bool following = Following;
        bool isTeacher = activeAccount == "teacher";
        return mode.Code switch
        {
            "coach" => new(
                following ? "继续追问…" : "直接提问、粘贴作答，或说说你的学习目标…",
                "",
                following ? "继续追问…" : "从一个问题开始，讲清思路，再一起安排练习和复习。"),
            "tutor" => new(
                isTeacher
                    ? following ? "继续讨论这节课…" : "输入年级、课题或想讨论的教学问题…"
                    : following ? "继续追问…" : "输入你的问题…",
                "",
                ""),
            "lesson" => new(
                following ? "继续说明教学目标、学情或活动…" : "描述课题、学段、学情、课时目标与希望的活动形式…",
                "说出课题、学情与目标，把想法整理成一节可实施的课。",
                "学习目标、课堂活动与评价"),
            "quiz" => new(
                following
                    ? "继续说明练习范围、题型或希望调整的地方…"
                    : isTeacher
                        ? "说明练习范围、学段/年级、题型、数量、难度与需要覆盖的易错点…"
                        : "说明想练习的知识点、题型、数量或难度；也可以指定“仿照刚才的错题”…",
                isTeacher
                    ? "说明范围、学情、题型与易错点，生成可交付的练习文档。"
                    : "说明知识点、题型、数量和难度，也可以说“仿照刚才的错题”。",
                "练习题与交付文档"),
            "review" => new(
                following
                    ? "继续说明想追问的错因、评分点或改进建议…"
                    : isTeacher
                        ? "粘贴学生作业或说明批改要求、评分重点与希望给出的反馈方式…"
                        : "贴上作业内容或作答，说明老师的要求与你不确定的地方…",
                isTeacher
                    ? "粘贴学生作业，说明批改要求与评分重点，逐处给出可执行的反馈。"
                    : "贴入原题与作答，一起看清错因和下一步练习。",
                "逐处点评与改进建议"),
            _ => new("输入你的问题…", "", "输入问题，或从示例开始")
        };
    }

    private void FollowUpMessageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatMessage message } || Selected is not { } entry ||
            !entry.Messages.Contains(message) || message.Role != "assistant" || !message.CanFollowUp) return;
        if (ReferenceEquals(followTarget, message))
        {
            ClearPhase2FollowTarget(focusInput: true, cancelPending: true);
            return;
        }
        SetPhase2FollowTarget(message);
    }

    private void SetPhase2FollowTarget(ChatMessage target)
    {
        if (Selected is not { } entry || !entry.Messages.Contains(target) || !target.CanFollowUp) return;
        if (followTarget != null) followTarget.IsTarget = false;
        followTarget = target;
        target.IsTarget = true;
        // An old permission question, if any, was for a different request target.
        CancelSend();
        UpdatePhase2FollowTargetUi();
        UpdateComposer();
        RefreshInput();
        Prompt.Focus();
    }

    private void ClearFollowTargetClick(object sender, RoutedEventArgs e) =>
        ClearPhase2FollowTarget(focusInput: true, cancelPending: true);

    private void ClearPhase2FollowTarget(bool focusInput = false, bool cancelPending = false)
    {
        if (followTarget != null) followTarget.IsTarget = false;
        followTarget = null;
        if (cancelPending) CancelSend();
        UpdatePhase2FollowTargetUi();
        UpdateComposer();
        RefreshInput();
        if (focusInput && Prompt.IsEnabled) Prompt.Focus();
    }

    /// <summary>Selection/new-account changes invalidate a target from another timeline.</summary>
    private void EnsurePhase2TargetBelongsTo(Entry? entry)
    {
        if (followTarget != null &&
            (entry == null || !entry.Messages.Contains(followTarget) || !followTarget.CanFollowUp))
            ClearPhase2FollowTarget();
        else
            UpdatePhase2FollowTargetUi();
    }

    private void UpdatePhase2FollowTargetUi()
    {
        var target = SelectedFollowTarget;
        FollowTargetBar.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        if (target is null)
        {
            FollowTargetText.Text = "";
            AutomationProperties.SetName(FollowTargetText, "");
            return;
        }
        var source = target.SourcePrompt.Length > 0 ? target.SourcePrompt : target.Text;
        var preview = Shorten(source.ReplaceLineEndings(" "), 44);
        FollowTargetText.Text = $"定向追问 · {target.ActionLabel}结果：{preview}";
        AutomationProperties.SetName(FollowTargetText, $"正在针对{target.ActionLabel}结果定向追问：{preview}");
        AutomationProperties.SetHelpText(FollowTargetText, "发送后仅标记来源为这条历史结果；本轮仍可在追问或取消目标。");
    }

    private static bool IsPhase2QuizAnswer(ChatMessage message) =>
        message.Role == "assistant" && message.ActionCode is "practice" or "exercise";

    private static bool CanExportPhase2Quiz(ChatMessage message) =>
        IsPhase2QuizAnswer(message) && message.CanFollowUp && message.Text.Length > 0 && message.JobId.Length > 0;

    /// <summary>The latest completed practice result owns the delivery panel in its timeline.</summary>
    private ChatMessage? Phase2DeliveryMessage(Entry? entry) =>
        entry?.Messages.LastOrDefault(message => IsPhase2QuizAnswer(message) && message.CanFollowUp);

    private void EnsurePhase2Delivery(Entry entry, ChatMessage answer)
    {
        if (!Owns(entry) || entry.Dropped || !CanExportPhase2Quiz(answer) ||
            answer.Exporting || answer.Delivery != null) return;
        answer.Exporting = true;
        _ = ExportPhase2DeliveryAsync(entry, answer);
    }

    private async Task ExportPhase2DeliveryAsync(Entry entry, ChatMessage answer)
    {
        var token = lifetime.Token;
        try
        {
            answer.Delivery = await DeliveryBuilder.BuildAsync(answer.SourcePrompt, answer.Text, answer.JobId,
                service.AccountRoot, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            answer.Delivery = new DeliveryPackage { Error = "文件交付生成失败：" + ex.Message };
        }
        finally { answer.Exporting = false; }
        if (!token.IsCancellationRequested && !entry.Dropped && ReferenceEquals(Selected, entry) && Owns(entry))
            Render();
    }

    // Phase 2B's persistence/routing hooks live in MainWindow.Phase2History.cs, so this
    // file remains limited to the original window's action switching and timeline behavior.
}
