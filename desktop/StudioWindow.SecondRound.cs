using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace FinEduApp;

// Second-round Studio UX: explicit coach send confirmation, archive-draft confirmation,
// per-turn attachment names, and local practice delivery. Kept in its own partial so the
// first-round conversation flow remains intact.
public partial class StudioWindow
{
    private const int MaxStudioAttachments = 4;
    private const long MaxStudioAttachmentBytes = 8L * 1024 * 1024;

    internal static string AttachmentRefLabel(StudioAttachmentRef attachment) =>
        $"{attachment.Name}（{StudioAttachmentInfo.KindLabel(attachment.Kind)} · {FormatBytes(attachment.Size)}）";

    private static string FormatBytes(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";

    private void RefreshSecondRoundUi()
    {
        if (StudioAttachmentBar == null || StudioDeliveryPanel == null) return;
        StudioAttachmentList.ItemsSource = null;
        StudioAttachmentList.ItemsSource = _pendingAttachments.ToList();
        StudioAttachmentBar.Visibility = _pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearAttachmentsButton.Visibility = _pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var showDelivery = _deliveryBusy || _deliveryPackage != null;
        StudioDeliveryPanel.Visibility = showDelivery ? Visibility.Visible : Visibility.Collapsed;
        if (showDelivery)
        {
            StudioDeliveryTitle.Text = _deliveryBusy
                ? "正在准备练习交付文件（可在本地做题、打开 Word）…"
                : "练习题交付已生成（本地）";
            StudioDeliveryList.ItemsSource = _deliveryPackage?.Files ?? new List<DeliveryFile>();
            StudioDeliveryError.Text = _deliveryPackage?.Error ?? "";
            StudioDeliveryError.Visibility = string.IsNullOrWhiteSpace(StudioDeliveryError.Text) ? Visibility.Collapsed : Visibility.Visible;
            StudioDeliveryFolderButton.IsEnabled = !_deliveryBusy && !string.IsNullOrWhiteSpace(_deliveryPackage?.Folder);
        }
    }

    // ------------------------------------------------------------------ coach send confirmation

    private Task<bool> ConfirmCoachSendAsync(string text)
    {
        if (!_isStudent || _currentAction != "coach" || _coachAccess.HasFlag(CoachAccess.Send))
            return Task.FromResult(true);
        _pendingPermissionPrompt = text;
        PermissionText.Text = "本轮会把你的问题和系统自动筛选的最小学习画像摘要发送给在线 AI 用于回答；不会发送完整档案或整理本。若 AI 提议更新学习档案，会另行请你确认后才会写入。";
        PermissionPanel.Visibility = Visibility.Visible;
        ShowNotice("发送前请确认：是否仅允许本轮发送？");
        return Task.FromResult(false);
    }

    private async void PermissionAllowClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening || _closed) return;
        _coachAccess |= CoachAccess.Send;
        PermissionPanel.Visibility = Visibility.Collapsed;
        _pendingPermissionPrompt = null;
        ShowNotice("已允许本轮发送，正在准备请求…");
        await SendAsync();
    }

    private void PermissionCancelClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        _pendingPermissionPrompt = null;
        PermissionPanel.Visibility = Visibility.Collapsed;
        ShowNotice("已取消发送；本轮没有发送任何内容。");
    }

    // ------------------------------------------------------------------ attachments (name-only history)

    private async void AttachClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening || _attachBusy || _closed) return;
        if (_api.IsOffline)
        {
            ShowNotice("离线模式不发送附件；可在主界面使用经典离线流程。", error: true);
            return;
        }
        if (_pendingAttachments.Count >= MaxStudioAttachments)
        {
            ShowNotice($"每条消息最多附带 {MaxStudioAttachments} 个附件；请先清空或直接发送。", error: true);
            return;
        }
        var model = SelectedModel;
        if (model == null)
        {
            ShowNotice("尚未选择可用模型，暂时不能添加附件。", error: true);
            return;
        }
        var images = model.Capabilities?.Images == true;
        var files = model.Capabilities?.Files == true;
        if (!images && !files)
        {
            ShowNotice("当前模型不支持图片或文件附件；请切换支持附件的模型，或把内容转写为文字。", error: true);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "选择要随本轮发送的附件（历史只保留名称、类型和大小）",
            Multiselect = true,
            CheckFileExists = true
        };
        var filters = new List<string>();
        if (images) filters.Add("图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp");
        if (files) filters.Add("文档|*.pdf;*.docx;*.doc;*.txt;*.md;*.pptx;*.xlsx;*.csv");
        filters.Add("所有文件|*.*");
        dialog.Filter = string.Join("|", filters);
        if (dialog.ShowDialog(this) != true) return;
        var paths = dialog.FileNames.Take(MaxStudioAttachments - _pendingAttachments.Count).ToList();
        if (paths.Count == 0) return;

        _attachBusy = true;
        UpdateComposerState();
        ShowNotice("正在上传附件，请稍候…");
        var uploaded = new List<StudioAttachmentInfo>();
        var skipped = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                if (info.Length <= 0 || info.Length > MaxStudioAttachmentBytes)
                {
                    skipped.Add(info.Name);
                    continue;
                }
                var bytes = await File.ReadAllBytesAsync(path, _lifetime.Token);
                var up = await _api.UploadAttachmentAsync(info.Name, bytes, _lifetime.Token);
                if (up == null || string.IsNullOrWhiteSpace(up.Id)) throw new StudioRuleException("服务端未返回附件编号。");
                uploaded.Add(new StudioAttachmentInfo
                {
                    Id = up.Id, Name = string.IsNullOrWhiteSpace(up.Name) ? info.Name : up.Name,
                    Kind = up.Kind, Size = up.Size > 0 ? up.Size : info.Length
                });
            }
            _pendingAttachments.AddRange(uploaded);
            if (skipped.Count > 0)
                ShowNotice($"已添加 {uploaded.Count} 个附件；已跳过空文件或超过 8 MB 的文件：{string.Join("、", skipped)}", error: uploaded.Count == 0);
            else if (uploaded.Count > 0)
                ShowNotice($"已添加 {uploaded.Count} 个附件；发送前可继续添加或清空。附件内容只随本轮发送，历史仅保留名称。");
        }
        catch (OperationCanceledException)
        {
            await DiscardQuietlyAsync(uploaded);
            if (!_lifetime.IsCancellationRequested) ShowNotice("已取消添加附件。");
        }
        catch (ServiceError ex)
        {
            await DiscardQuietlyAsync(uploaded);
            ShowNotice("附件上传失败：" + ex.Message, error: true);
        }
        catch (Exception ex)
        {
            await DiscardQuietlyAsync(uploaded);
            ShowNotice(ex is StudioRuleException ? ex.Message : "附件上传失败，请检查文件后重试。", error: true);
        }
        finally
        {
            _attachBusy = false;
            if (!_closed)
            {
                UpdateAttachmentUi();
                UpdateComposerState();
            }
        }
    }

    private async void ClearStudioAttachmentsClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening || _attachBusy) return;
        await ClearPendingAttachmentsAsync("已清空未发送的附件。");
    }

    private async Task ClearPendingAttachmentsAsync(string notice)
    {
        var ids = _pendingAttachments.Select(a => a.Id).ToList();
        _pendingAttachments.Clear();
        if (!_closed)
        {
            UpdateAttachmentUi();
            UpdateComposerState();
        }
        if (ids.Count == 0) return;
        await DiscardQuietlyAsync(ids);
        if (!_closed) ShowNotice(notice);
    }

    private async Task DiscardQuietlyAsync(IEnumerable<StudioAttachmentInfo> attachments) =>
        await DiscardQuietlyAsync(attachments.Select(a => a.Id));

    private async Task DiscardQuietlyAsync(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            try { await _api.DiscardAttachmentAsync(id, CancellationToken.None).ConfigureAwait(false); }
            catch { /* best effort cleanup of an unsent upload */ }
        }
    }

    /// <summary>Called when the window is really closing: release uploads that were never sent.</summary>
    private void CleanupPendingAttachments()
    {
        if (_pendingAttachments.Count == 0) return;
        var ids = _pendingAttachments.Select(a => a.Id).ToList();
        _pendingAttachments.Clear();
        _ = Task.Run(async () =>
        {
            foreach (var id in ids)
            {
                try { await _api.DiscardAttachmentAsync(id, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        });
    }

    // ------------------------------------------------------------------ archive drafts (explicit confirmation)

    private void ShowDraftPanel(JobInfo job)
    {
        var drafts = job.Drafts;
        if (drafts is not { Length: > 0 } || string.IsNullOrWhiteSpace(job.Id)) return;
        _pendingDraftJobId = job.Id;
        _pendingDrafts = drafts.ToList();
        DraftList.Children.Clear();
        foreach (var draft in _pendingDrafts)
        {
            var kind = draft.Kind switch
            {
                "report" => "周报",
                "profile" => "学习者画像",
                "plan" => "周计划",
                _ => "学习档案"
            };
            var week = string.IsNullOrWhiteSpace(draft.Week) ? "" : $" · {draft.Week} 周";
            DraftList.Children.Add(new TextBlock
            {
                Text = $"【{kind}{week}】\n{(draft.Text ?? "").Trim()}",
                FontSize = 12,
                Foreground = SBrush("#24464A"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Margin = new Thickness(0, 2, 0, 5)
            });
        }
        DraftPanel.Visibility = Visibility.Visible;
        UpdateComposerState();
    }

    private void HideDraftPanel()
    {
        _pendingDraftJobId = null;
        _pendingDrafts = new List<ArchiveDraft>();
        DraftPanel.Visibility = Visibility.Collapsed;
        UpdateComposerState();
    }

    private async void DraftApproveClick(object sender, RoutedEventArgs e) => await DecideDraftAsync(true);

    private async void DraftRejectClick(object sender, RoutedEventArgs e) => await DecideDraftAsync(false);

    private async Task DecideDraftAsync(bool approve)
    {
        if (_draftBusy || _pendingDraftJobId == null || _closed) return;
        var jobId = _pendingDraftJobId;
        _draftBusy = true;
        UpdateComposerState();
        ShowNotice(approve ? "正在将草案写入学习档案…" : "正在放弃本次草案…");
        try
        {
            var result = await _api.DecideArchiveAsync(jobId, approve, _lifetime.Token);
            HideDraftPanel();
            if (!approve)
            {
                ShowNotice("未写入档案：这些草稿已被拒绝，你的学习档案保持不变。");
            }
            else if (result != null && result.Drafts is { Length: > 0 })
            {
                // The server may still report the same drafts as pending; show them again rather than claiming success.
                ShowDraftPanel(result);
                ShowNotice("服务端仍返回未确认的档案草案，请稍后重试。", error: true);
            }
            else
            {
                ShowNotice("已确认写入学习档案。");
            }
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex)
        {
            ShowNotice((approve ? "确认写入失败：" : "拒绝草案失败：") + ex.Message + "；草案尚未写入。", error: true);
        }
        catch (Exception)
        {
            ShowNotice((approve ? "确认写入失败：" : "拒绝草案失败：") + "请稍后重试；草案尚未写入。", error: true);
        }
        finally
        {
            _draftBusy = false;
            if (!_closed) UpdateComposerState();
        }
    }

    // ------------------------------------------------------------------ practice / exercise local delivery

    private async Task FinishSecondRoundAsync(JobInfo job, StudioTurn turn)
    {
        if (_closed || _appClosing || job.State != "completed") return;
        ShowDraftPanel(job);

        var isDelivery = _isStudent ? turn.Action == "practice" : turn.Action == "exercise";
        if (!isDelivery) return;
        var saved = _turns.FirstOrDefault(t => t.Id == turn.Id);
        var answer = saved?.AssistantMessage?.Content ?? job.Answer ?? "";
        var savedOk = (job.Studio?.Saved ?? saved?.AssistantMessage != null) && string.IsNullOrWhiteSpace(job.StudioError);
        if (!savedOk || string.IsNullOrWhiteSpace(answer)) return;
        await BuildDeliveryAsync(turn, answer, job.Id);
    }

    private async Task BuildDeliveryAsync(StudioTurn turn, string answer, string jobId)
    {
        _deliveryBusy = true;
        _deliveryPackage = null;
        RefreshSecondRoundUi();
        ShowNotice("回答已生成；正在准备本地练习交付文件（Markdown / Word）…");
        try
        {
            var package = await DeliveryBuilder.BuildAsync(turn.UserMessage?.Content ?? "", answer, jobId,
                _api.AccountRoot, _lifetime.Token);
            if (_closed || _appClosing) return;
            _deliveryPackage = package;
            _deliveryBusy = false;
            RefreshSecondRoundUi();
            if (!string.IsNullOrWhiteSpace(package.Error))
                ShowNotice("练习交付部分生成失败：" + package.Error + "；可在下方打开已生成的文件。", error: true);
            else
                ShowNotice("练习题交付已生成：可打开 Word 查看/编辑、打开 Markdown 或 PNG，文件保存在本地交付文件夹。");
        }
        catch (OperationCanceledException)
        {
            if (!_closed) { _deliveryBusy = false; RefreshSecondRoundUi(); }
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _deliveryBusy = false;
            _deliveryPackage = new DeliveryPackage { Error = "练习交付文件生成失败：" + ex.Message };
            RefreshSecondRoundUi();
            ShowNotice("练习交付文件生成失败；你仍可复制上面的回答。", error: true);
        }
    }

    private void StudioDeliveryOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DeliveryFile file }) return;
        try
        {
            if (file.InApp)
            {
                var window = new DocumentWindow(file.Path) { Owner = this };
                window.ShowDialog();
            }
            else
            {
                DeliveryOpen.External(file.Path);
            }
        }
        catch (Exception ex)
        {
            ShowNotice("无法打开交付文件：" + ex.Message, error: true);
        }
    }

    private void StudioDeliveryFolderClick(object sender, RoutedEventArgs e)
    {
        var folder = _deliveryPackage?.Folder;
        if (string.IsNullOrWhiteSpace(folder)) return;
        try { DeliveryOpen.Reveal(folder); }
        catch (Exception ex) { ShowNotice("无法打开交付文件夹：" + ex.Message, error: true); }
    }

    // ------------------------------------------------------------------ session / send reset hooks

    private void ResetSecondRoundForSend()
    {
        PermissionPanel.Visibility = Visibility.Collapsed;
        _pendingPermissionPrompt = null;
        HideDraftPanel();
        _deliveryPackage = null;
        _deliveryBusy = false;
        RefreshSecondRoundUi();
    }

    private void ResetSecondRoundForSessionChange()
    {
        PermissionPanel.Visibility = Visibility.Collapsed;
        _pendingPermissionPrompt = null;
        HideDraftPanel();
        _deliveryPackage = null;
        _deliveryBusy = false;
        _ = ClearPendingAttachmentsAsync("");
        RefreshSecondRoundUi();
    }
}
