using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace FinEduApp;

public partial class MainWindow
{
    private CoachAccess newChatAccess;
    private CoachAccess Access => CoachEntry?.Access ?? newChatAccess;

    private void TogglePermissions(object sender, RoutedEventArgs e)
    {
        if (PermissionMenu.IsVisible) { ClosePermissions(); return; }
        if (mode.Code == "coach" && ActiveStudent) PermissionMenu.Open(Access);
    }

    private void ClosePermissions() => PermissionMenu.Visibility = Visibility.Collapsed;

    private void ResetPermissions()
    {
        ClosePermissions();
        CancelSend();
        newChatAccess = CoachAccess.Ask;
        foreach (var entry in entries)
        {
            entry.Access = CoachAccess.Ask;
            entry.AutoWriteThisTurn = false;
        }
        RenderPermission();
    }

    private void SetPermissions(CoachAccess access)
    {
        if (!PermissionMenu.IsVisible || mode.Code != "coach" || !ActiveStudent) return;
        ClosePermissions();
        CancelSend();
        if (CoachEntry is { } entry)
        {
            entry.Access = access;
            // A new grant never covers an old draft or a request already in flight.
            entry.AutoWriteThisTurn &= access.HasFlag(CoachAccess.Write);
        }
        else newChatAccess = access;
        RenderPermission();
        Prompt.Focus();
    }

    private void RenderAccess()
    {
        bool available = !service.Offline && mode.Code == "coach" && ActiveStudent;
        PermissionPill.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        var access = Access;
        (PermissionGlyph.Text, PermissionLabel.Text, PermissionPill.ToolTip) = access switch
        {
            CoachAccess.All => ("\uEA18", "完全允许", "本对话自动发送学习资料并写入档案草案"),
            CoachAccess.Send => ("\uE713", "自定义", "本对话自动发送，写入前询问"),
            CoachAccess.Write => ("\uE713", "自定义", "本对话发送前询问，自动写入档案草案"),
            _ => ("\uE7C9", "每次询问", "发送学习资料、写入档案草案前分别询问")
        };
        PermissionPill.Foreground = access == CoachAccess.All ? Brushes.SaddleBrown : (Brush)FindResource("Teal");
        PermissionPill.Background = access == CoachAccess.All ? Brushes.OldLace : Brushes.White;
        AutomationProperties.SetName(PermissionPill, $"学习教练权限：{PermissionLabel.Text}");
    }

    // Consent is single-use and only valid for the exact request displayed in this conversation.
    private sealed record SendRequest(string? Owner, Entry? Conversation, string Prompt, ModelInfo Model, string Effort,
        bool Workflow, int HistoryCount, string Quote);
    private SendRequest? pendingSend;
    private ArchiveDraft[]? displayedDrafts;

    private bool MatchesSend(SendRequest request) =>
        ActiveStudent && request.Owner == activeAccount && mode.Code == "coach" &&
        TaskArea.IsVisible && Selected == request.Conversation && Prompt.Text == request.Prompt &&
        EffectiveQuoteText == request.Quote &&
        selectedModel == request.Model && selectedEffort == request.Effort &&
        ModelSelector.Delegating == request.Workflow;

    private void CancelSend()
    {
        if (pendingSend == null) return;
        pendingSend = null;
        RenderPermission();
        RefreshInput();
    }

    private Entry? CoachEntry => ActiveStudent && mode.Code == "coach" &&
        Selected is { Mode.Code: "coach", Dropped: false } entry && entry.Owner == activeAccount
            ? entry : null;

    private void ResizeDraft(object sender, SizeChangedEventArgs e)
    {
        // Leave space for the last answer and the actions even with a multiline prompt.
        var lines = Math.Clamp(Math.Floor((TaskArea.ActualHeight - Composer.ActualHeight - 510) / 21), 3, 10);
        DraftPreview.MaxHeight = lines * 21;
    }

    private void RenderPermission()
    {
        RenderAccess();
        var entry = CoachEntry;
        var drafts = entry?.Info.Drafts;
        bool deferred = drafts is { Length: > 0 } && entry!.DraftDeferred;
        ApproveArchive.Visibility = deferred ? Visibility.Visible : Visibility.Collapsed;
        if (deferred) ApproveArchive.Content = $"待确认写入 · {drafts!.Length}";

        var preview = deferred || entry?.AutomaticSave == true ? null : drafts;
        if (displayedDrafts != preview)
        {
            displayedDrafts = preview;
            DraftPreview.Text = preview == null ? "" : string.Join("\n\n", preview.Select(d =>
                $"【{(d.Kind == "report" ? d.Week + " 周报" : d.Kind == "profile" ? "学习者画像" : "周计划")}】\n{d.Text}"));
            DraftPreview.ScrollToHome();
        }
        PermissionResult.Text = pendingSend == null ? entry?.DraftResult ?? "" : "";
        PermissionResult.Visibility = PermissionResult.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PermissionResult.Foreground = entry?.DraftError == true ? Brushes.Firebrick : (Brush)FindResource("Teal");

        bool writing = preview is { Length: > 0 };
        PermissionCard.Visibility = pendingSend != null || writing ? Visibility.Visible : Visibility.Collapsed;
        if (PermissionCard.Visibility != Visibility.Visible) return;
        DraftSurface.Visibility = DeferArchive.Visibility = writing ? Visibility.Visible : Visibility.Collapsed;
        PermissionCard.IsEnabled = entry?.DecidingDraft != true;
        if (pendingSend is { } request)
        {
            PermissionTitle.Text = "允许学习教练向 DeepSeek 发送学习资料吗？";
            var history = request.HistoryCount > 0 ? $"、本对话的 {request.HistoryCount} 条历史消息" : "";
            PermissionDetail.Text = $"发送本次问题{history}和学习档案摘要（画像、计划、进度、错题等）。请先移除个人信息。";
            PermissionNote.Text = $"{request.Model.Name}  ·  " +
                (request.Workflow ? "已开启子代理，最多 10 次模型请求" : "1 次模型请求") + "  ·  可能产生费用";
            StudyDecline.Content = "取消发送";
            StudyAccept.Content = "仅本次允许";
        }
        else if (preview is { Length: > 0 })
        {
            PermissionTitle.Text = preview.Length == 1 ? "允许学习教练更新学习档案吗？" : $"允许学习教练更新 {preview.Length} 份学习档案吗？";
            PermissionDetail.Text = "确认后将用以下内容完整替换对应档案。" +
                (preview.Any(d => d.Kind == "report") ? "周报只保留最近 12 周，超出时移除最早一份。" : "");
            PermissionNote.Text = entry!.DecidingDraft ? "正在处理…" : "仅写入本机  ·  拒绝不会更改这些档案";
            StudyDecline.Content = "拒绝写入";
            StudyAccept.Content = "确认写入";
        }
    }

    private void ReviewArchive(object sender, RoutedEventArgs e)
    {
        if (CoachEntry is not { DraftDeferred: true } entry) return;
        entry.DraftDeferred = false;
        RenderPermission();
        DraftPreview.Focus();
    }

    private void DeferReview(object sender, RoutedEventArgs e)
    {
        if (CoachEntry is not { DecidingDraft: false, Info.Drafts.Length: > 0 } entry) return;
        entry.DraftDeferred = true;
        RenderPermission();
        ApproveArchive.Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        if (DismissSelectionForEscape())
        {
            e.Handled = true;
            return;
        }
        if (PermissionMenu.IsVisible)
        {
            ClosePermissions();
            PermissionPill.Focus();
            e.Handled = true;
            return;
        }
        if (!PermissionCard.IsVisible)
        {
            // Esc closes a visible suggestion for this turn; otherwise leave the key alone.
            if (CurrentSuggestionEntry() is not null)
            {
                DismissSuggestion();
                e.Handled = true;
            }
            return;
        }
        e.Handled = true;
        if (pendingSend != null) DeclinePermission(this, e);
        else DeferReview(this, e);
    }

    private void DeclinePermission(object sender, RoutedEventArgs e)
    {
        if (pendingSend == null) { DecideArchive(false); return; }
        CancelSend();
        Prompt.Focus();
    }

    private void AcceptPermission(object sender, RoutedEventArgs e)
    {
        if (pendingSend is not { } request) { DecideArchive(true); return; }
        CancelSend();
        StartSubmission(request);
    }

    private void DecideArchive(bool approve)
    {
        if (!PermissionCard.IsVisible || CoachEntry is not { DecidingDraft: false, DraftDeferred: false,
            Info.Drafts.Length: > 0 } entry || displayedDrafts != entry.Info.Drafts) return;
        SaveDecision(entry, approve, automatic: false);
    }

    private async void SaveDecision(Entry entry, bool approve, bool automatic)
    {
        if (!ActiveStudent || entry.Owner != activeAccount || entry.Dropped || entry.DecidingDraft) return;
        entry.DecidingDraft = true;
        entry.AutomaticSave = automatic;
        entry.DraftResult = automatic ? "正在自动保存学习档案…" : null;
        entry.DraftError = false;
        RenderPermission();
        try
        {
            await service.DecideArchive(entry.Info.Id, approve, lifetime.Token);
            entry.ClearDrafts();
            entry.DraftResult = automatic ? "已按本对话权限自动保存到学习档案。" :
                approve ? "已保存到学习档案。" : "已拒绝写入，草案未保存。";
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            if (ex is ServiceError and not AuthRequired) entry.ClearDrafts();
            entry.DraftError = true;
            entry.DraftResult = ex is ServiceError ? ex.Message : "无法确认保存结果，请检查学习档案。";
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        finally
        {
            entry.DecidingDraft = false;
            entry.AutomaticSave = false;
            if (CoachEntry == entry && !lifetime.IsCancellationRequested)
            {
                RenderPermission();
                RefreshInput();
            }
        }
    }
}
