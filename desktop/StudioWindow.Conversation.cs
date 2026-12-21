using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

// Conversation rendering, three-in-one / four-entry actions, quote, suggestions, follow-up,
// explicit one-request context, generation polling, retry and notebook excerpt hand-off.
public partial class StudioWindow
{
    private readonly Dictionary<string, Border> _turnCards = new();
    private readonly Dictionary<string, Border> _highlightMessageBorders = new();
    private int _contextVersion;
    private bool _excerptBusy;
    private bool _exportBusy;

    private static SolidColorBrush SBrush(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));

    private static bool IsTeacherResultAction(string action) => action is "design" or "exercise" or "feedback";

    // ------------------------------------------------------------------ composer chips & context

    private void UpdateAttachmentUi()
    {
        if (QuoteChip == null) return;

        var hasQuote = !string.IsNullOrWhiteSpace(_quote);
        QuoteChip.Visibility = hasQuote ? Visibility.Visible : Visibility.Collapsed;
        QuoteChipText.Text = hasQuote ? "引用：“" + Excerpt(_quote, 70) + "”" : "";
        QuoteChipText.ToolTip = hasQuote ? _quote : null;

        var follow = _followUpTurnId == null ? null : _turns.FirstOrDefault(t => t.Id == _followUpTurnId);
        if (_followUpTurnId != null && follow == null)
        {
            _followUpTurnId = null;
        }
        FollowUpChip.Visibility = follow != null ? Visibility.Visible : Visibility.Collapsed;
        FollowUpChipText.Text = follow != null
            ? $"针对结果追问：{ActionLabel(follow.Action)} · {Excerpt(follow.UserMessage?.Content ?? "已完成结果", 46)}"
            : "";
        FollowUpChipText.ToolTip = follow != null
            ? "本轮会标明是在追问该结果，并附带服务端整理的该结果必要上下文。"
            : null;

        if (PromptPlaceholder != null)
        {
            PromptPlaceholder.Text = follow != null
                ? "说明想如何调整或继续追问这个结果…"
                : ActionPlaceholder(_currentAction);
            PromptPlaceholder.Visibility = string.IsNullOrEmpty(PromptBox?.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshSecondRoundUi();
        UpdateComposerState();
    }

    private void ClearQuoteClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        _quote = null;
        UpdateAttachmentUi();
        ShowNotice("已移除引用；本轮不会附带引用文字。");
    }

    private void ClearFollowUpClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        _followUpTurnId = null;
        UpdateAttachmentUi();
        ShowNotice("已取消定向追问标记，将作为普通消息发送。");
    }

    private void ClearFollowUpTarget()
    {
        _followUpTurnId = null;
        if (QuoteChip != null) UpdateAttachmentUi();
    }

    private void ResetContextSelection(bool silent = false)
    {
        _contextVersion++;
        _contextItem = null;
        ApplyActionUi();
        UpdateComposerState();
    }

    private async Task<StudioContextItem?> BuildContextItemAsync(string action, string prompt, CancellationToken ct)
    {
        if (action == "coach")
        {
            var archive = await _api.StudyArchiveAsync(ct);
            var summary = SummarizeProfile(archive?.Profile, prompt);
            if (summary.Length == 0) return null;
            return new StudioContextItem { Kind = "profile", Label = "学习画像摘要", Excerpt = summary };
        }
        if (action == "practice")
        {
            var memories = await _api.MemoriesAsync(ct);
            return BuildMemoryContext(memories?.Entries, prompt);
        }
        return null;
    }

    private static readonly Regex ProfileMetaLine = new(
        @"^(上次更新|更新时间|生成时间|导出时间|数据来源|完整档案|原始档案|证据|依据)\s*[：:]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ProfileKeyWords =
    {
        "目标", "薄弱", "偏好", "掌握", "错", "计划", "卡", "困难", "注意", "习惯", "基础", "方法", "建议", "需要"
    };

    /// <summary>Build a bounded profile abstract (not the whole archive): key bullets, max 900 chars.</summary>
    private static string SummarizeProfile(string? profile, string prompt = "")
    {
        if (string.IsNullOrWhiteSpace(profile)) return "";
        var lines = profile.Replace("\r", "").Split('\n');
        var candidates = new List<string>();
        var rawLength = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (!StudioExcerpt.IsSafeVisibleLine(raw)) continue;
            rawLength += line.Length + 1;
            line = line.TrimStart('#').Trim();
            if (line.StartsWith(">")) line = line.TrimStart('>').Trim();
            if (line.StartsWith("- ")) line = "- " + line[2..].Trim();
            if (line.Length == 0) continue;
            if (line is "学习者画像" or "学习画像") continue;
            if (ProfileMetaLine.IsMatch(line)) continue;
            candidates.Add(line);
        }
        if (candidates.Count == 0) return "";

        static string Compose(IEnumerable<string> source, int cap)
        {
            var sb = new StringBuilder();
            foreach (var line in source)
            {
                var sep = sb.Length == 0 ? "" : "\n";
                if (sb.Length + sep.Length + line.Length > cap)
                {
                    var room = cap - sb.Length - sep.Length;
                    if (room >= 24)
                    {
                        sb.Append(sep).Append(line.AsSpan(0, room - 1)).Append('…');
                    }
                    break;
                }
                sb.Append(sep).Append(line);
            }
            return sb.ToString();
        }

        if (rawLength <= 900)
        {
            var whole = Compose(candidates, 900);
            return whole.Length == 0 ? "" : whole;
        }
        var promptTerms = PromptTerms(prompt);
        var relevant = candidates.Where(l => promptTerms.Any(t => l.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
        var key = relevant.Concat(candidates.Where(l => ProfileKeyWords.Any(k => l.Contains(k, StringComparison.Ordinal))))
            .Distinct().ToList();
        var summary = Compose(key.Count > 0 ? key : candidates, 900);
        return summary;
    }

    private static readonly Regex AsciiWord = new(@"[A-Za-z][A-Za-z0-9_+#.-]{1,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CjkRun = new(@"[\u4e00-\u9fff]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static List<string> PromptTerms(string prompt)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AsciiWord.Matches(prompt ?? ""))
        {
            if (m.Value.Length >= 2) terms.Add(m.Value);
        }
        foreach (Match m in CjkRun.Matches(prompt ?? ""))
        {
            var run = m.Value;
            for (var i = 0; i + 1 < run.Length && terms.Count < 80; i++) terms.Add(run.Substring(i, 2));
        }
        return terms.Take(80).ToList();
    }

    /// <summary>Select a few relevant memories for this prompt only (max 4 entries / 1000 chars).</summary>
    private static StudioContextItem? BuildMemoryContext(IEnumerable<MemoryEntry>? source, string prompt)
    {
        var entries = (source ?? Array.Empty<MemoryEntry>()).Where(e => e != null && !string.IsNullOrWhiteSpace(e.Content)).ToList();
        if (entries.Count == 0) return null;
        var terms = PromptTerms(prompt);
        int Score(MemoryEntry e)
        {
            var score = 0;
            if (!string.IsNullOrWhiteSpace(e.Subject) && prompt.Contains(e.Subject, StringComparison.OrdinalIgnoreCase)) score += 8;
            foreach (var tag in e.Tags ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(tag) && prompt.Contains(tag, StringComparison.OrdinalIgnoreCase)) score += 5;
            }
            if (!string.IsNullOrWhiteSpace(e.KindLabel) && prompt.Contains(e.KindLabel, StringComparison.OrdinalIgnoreCase)) score += 2;
            var content = e.Content ?? "";
            foreach (var term in terms)
            {
                if (content.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 1;
            }
            return score;
        }
        var ranked = entries
            .Select(e => new { Entry = e, Score = Score(e) })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Entry.UpdatedAt, StringComparer.Ordinal)
            .ThenByDescending(x => x.Entry.CreatedAt, StringComparer.Ordinal)
            .Select(x => x.Entry)
            .ToList();

        var sb = new StringBuilder();
        var picked = 0;
        foreach (var entry in ranked)
        {
            if (picked >= 4) break;
            var kind = string.IsNullOrWhiteSpace(entry.KindLabel) ? "学习记忆" : entry.KindLabel.Trim();
            var body = Excerpt(entry.Content, 260);
            var line = "- " + kind + "：" + body;
            if (sb.Length + line.Length + 1 > 1000) break;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
            picked++;
        }
        if (picked == 0) return null;
        return new StudioContextItem { Kind = "memory", Label = prompt.Trim().Length > 0 ? "相关学习记忆摘要" : "最近学习记忆摘要", Excerpt = sb.ToString() };
    }

    // ------------------------------------------------------------------ send / poll / stop

    private async void SendClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        await SendAsync();
    }

    private async Task<bool> SendAsync()
    {
        if (_busy || _opening || _closed) return false;
        var text = PromptBox.Text.Trim();
        if (text.Length == 0)
        {
            ShowNotice("请先输入问题。", error: true);
            PromptBox.Focus();
            return false;
        }
        if (text.Length > 8000)
        {
            ShowNotice("问题过长，请精简到 8000 字以内后重试。", error: true);
            PromptBox.Focus();
            return false;
        }
        var model = SelectedModel;
        if (model == null)
        {
            ShowNotice("尚未选择可用模型，请稍后重试。", error: true);
            return false;
        }
        if (_api.IsOffline)
        {
            ShowNotice("离线模式仅支持经典本机问答；AI 学习空间生成需要联网登录。你仍可查看本地历史与整理本。", error: true);
            return false;
        }
        if (!await ConfirmCoachSendAsync(text)) return false;

        var action = _currentAction;
        var quote = string.IsNullOrWhiteSpace(_quote) ? null : _quote.Trim();
        if (quote != null && quote.Length > 2000) quote = quote[..2000];
        var targetTurnId = _followUpTurnId != null && _turns.Any(t => t.Id == _followUpTurnId) ? _followUpTurnId : null;
        if (!_isStudent && targetTurnId == null && IsTeacherResultAction(action))
        {
            // Teacher result actions may be used as a new standalone task; no target required.
        }

        ResetSecondRoundForSend();
        _busy = true;
        _stopRequested = false;
        _activeJobId = "";
        _pendingTurn = null;
        UpdateComposerState();
        ShowNotice("正在准备本轮请求…");
        var accepted = false;

        try
        {
            var context = new List<StudioContextItem>();
            if (_isStudent && (action == "coach" || action == "practice"))
            {
                ContextHint.Text = "正在按本轮问题自动筛选必要摘要…";
                UpdateComposerState();
                StudioContextItem? item = null;
                try
                {
                    item = await BuildContextItemAsync(action, text, _lifetime.Token);
                }
                catch (OperationCanceledException) { throw; }
                catch (ServiceError ex)
                {
                    ShowNotice("自动筛选摘要失败，本轮仅发送当前问题：" + ex.Message);
                }
                catch
                {
                    ShowNotice("自动筛选摘要失败，本轮仅发送当前问题。");
                }
                if (item != null && item.Excerpt.Length > 0)
                {
                    if (item.Excerpt.Length > 1200) item.Excerpt = item.Excerpt[..1199] + "…";
                    context.Add(item);
                    _contextItem = item;
                    ContextHint.Text = $"已按本轮问题自动筛选：{item.Label}（{item.Excerpt.Length} 字）；仅本次请求发送，非全量数据。";
                }
                else
                {
                    _contextItem = null;
                    ContextHint.Text = action == "coach"
                        ? "未匹配到必要画像摘要；本轮仅发送当前问题。"
                        : "未匹配到相关学习记忆；本轮仅发送当前问题。";
                }
            }

            if (_current == null)
            {
                ShowNotice("正在创建新会话…");
                var created = await _api.CreateSessionAsync(null, null, null, null, _lifetime.Token);
                if (_current == null)
                {
                    _current = created.Session;
                    _turns = new List<StudioTurn>();
                    _turnPage = 1;
                    _hasOlderTurns = false;
                    if (!_sessions.Any(s => s.Id == _current.Id)) _sessions.Insert(0, _current);
                    SyncCurrentFromList();
                    UpdateHeaderUi();
                    RenderSessionList();
                }
            }
            var sessionId = _current.Id;
            var env = await _api.BeginTurnAsync(sessionId, action, text, quote, context.Count > 0 ? context : null,
                followUp: targetTurnId != null, targetTurnId: targetTurnId,
                attachmentIds: _pendingAttachments.Select(a => a.Id).ToList(), ct: _lifetime.Token);
            if (env?.Turn == null || string.IsNullOrEmpty(env.Turn.Id))
            {
                ShowNotice("服务端未返回有效轮次，请稍后重试。", error: true);
                return false;
            }
            accepted = true;
            _pendingTurn = env.Turn;
            if (env.Session != null) _current = env.Session;
            _turns.RemoveAll(t => t.Id == env.Turn.Id);
            _turns.Add(env.Turn);
            _turns = _turns.OrderBy(t => t.Ordinal).ToList();
            _highlightTurnId = null;
            _highlightMessageId = null;
            _quote = null;
            _followUpTurnId = null;
            ResetContextSelection(silent: true);
            _visibleSuggestionMessageId = "";
            _visibleSuggestionTurnId = "";
            _sentAttachments = _pendingAttachments.ToList();
            _pendingAttachments.Clear();
            PromptBox.Clear();
            UpdateAttachmentUi();
            UpdateHeaderUi();
            UpdateEmptyState();
            RenderTurns(scrollToBottom: true);

            _ = RefreshSessionsAfterTurnAsync(null);
            ShowNotice("正在生成，请稍候…");

            JobInfo job;
            try
            {
                job = await _api.SubmitStudioJobAsync(env.Turn, model.Id, SelectedEffort(),
                    _sentAttachments?.Select(a => a.Id).ToList(), _lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                if (!_lifetime.IsCancellationRequested)
                {
                    await MarkPendingAsync("cancelled", "已停止本轮生成。");
                    ShowNotice("已停止本轮生成。");
                }
                return false;
            }
            catch (ServiceError ex)
            {
                ShowNotice("提交生成任务失败：" + ex.Message, error: true);
                await MarkPendingAsync("failed", ex.Message);
                return false;
            }
            catch (Exception)
            {
                ShowNotice("提交生成任务失败，请稍后重试。", error: true);
                await MarkPendingAsync("failed", "生成失败，请稍后重试。");
                return false;
            }

            _activeJobId = job?.Id ?? "";
            if (_activeJobId.Length == 0)
            {
                var error = string.IsNullOrWhiteSpace(job?.Error) ? "生成任务未返回编号，请重试。" : job!.Error;
                ShowNotice("提交生成任务失败：" + error, error: true);
                await MarkPendingAsync("failed", error);
                return false;
            }
            if (_stopRequested)
            {
                try { await _api.CancelJobAsync(_activeJobId, _lifetime.Token); } catch { }
            }
            await WaitForJobAsync(job!, env.Turn);
            return accepted;
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) ShowNotice("已停止本轮生成。");
            return false;
        }
        catch (ServiceError ex)
        {
            ShowNotice("发送失败：" + ex.Message, error: true);
            if (_pendingTurn != null) await MarkPendingAsync("failed", ex.Message);
            return false;
        }
        catch (StudioRuleException ex)
        {
            ShowNotice(ex.Message, error: true);
            if (_pendingTurn != null) await MarkPendingAsync("failed", ex.Message);
            return false;
        }
        catch (Exception)
        {
            ShowNotice("发送失败，请稍后重试。", error: true);
            if (_pendingTurn != null) await MarkPendingAsync("failed", "生成失败，请稍后重试。");
            return false;
        }
        finally
        {
            _pendingTurn = null;
            _sentAttachments = null;
            _busy = false;
            _stopRequested = false;
            _activeJobId = "";
            if (!_closed)
            {
                UpdateComposerState();
                UpdateHeaderUi();
                UpdateEmptyState();
                if (_current != null) _ = RefreshSessionsAfterTurnAsync(_expandedSessions.Contains(_current.Id) ? _current.Id : null);
                if (TurnsPanel != null && _turns.Any(t => t.State is "queued" or "running")) RenderTurns(scrollToBottom: false);
            }
        }
    }

    private async void StopClick(object sender, RoutedEventArgs e)
    {
        if (!_busy || _stopRequested) return;
        _stopRequested = true;
        UpdateComposerState();
        ShowNotice("正在停止生成…");
        var jobId = _activeJobId;
        if (jobId.Length == 0) return; // SendAsync cancels as soon as the job id arrives.
        try
        {
            await _api.CancelJobAsync(jobId, _lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex)
        {
            ShowNotice("停止请求未送达，仍在尝试收尾：" + ex.Message, error: true);
        }
        catch
        {
            ShowNotice("停止请求未送达，仍在尝试收尾；请稍候。", error: true);
        }
    }

    private async Task WaitForJobAsync(JobInfo initial, StudioTurn turn)
    {
        var job = initial;
        var jobId = job.Id ?? "";
        var consecutiveErrors = 0;
        var cancelSent = false;

        while (true)
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            if (job.State is "completed" or "failed" or "cancelled" or "skipped") break;
            if (_stopRequested && !cancelSent)
            {
                cancelSent = true;
                try { await _api.CancelJobAsync(jobId, _lifetime.Token); } catch { }
            }
            await Task.Delay(450, _lifetime.Token);
            try
            {
                job = await _api.PollJobAsync(jobId, _lifetime.Token);
                consecutiveErrors = 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (ServiceError)
            {
                consecutiveErrors++;
                if (consecutiveErrors >= 6)
                {
                    ShowNotice("与本地服务的连接暂时中断，本轮可能仍在后台生成；稍后重新打开会话可查看结果。", error: true);
                    await TryRefreshTurnsAsync(turn.SessionId, turn.Id);
                    return;
                }
                job = new JobInfo(jobId, "running", job.Answer ?? "", "");
            }
            catch
            {
                consecutiveErrors++;
                if (consecutiveErrors >= 6)
                {
                    ShowNotice("与本地服务的连接暂时中断，本轮可能仍在后台生成；稍后重新打开会话可查看结果。", error: true);
                    await TryRefreshTurnsAsync(turn.SessionId, turn.Id);
                    return;
                }
                job = new JobInfo(jobId, "running", job.Answer ?? "", "");
            }
        }

        await FinishJobAsync(job, turn);
        await FinishSecondRoundAsync(job, turn);
    }

    private async Task FinishJobAsync(JobInfo job, StudioTurn turn)
    {
        _visibleSuggestionMessageId = "";
        _visibleSuggestionTurnId = "";
        var refreshed = await TryRefreshTurnsAsync(turn.SessionId, turn.Id, scrollToBottom: true);
        var savedTurn = _turns.FirstOrDefault(t => t.Id == turn.Id);
        var studioError = job.StudioError;

        if (job.State == "completed")
        {
            if (!string.IsNullOrWhiteSpace(studioError))
            {
                ShowNotice("回答已生成，但保存或整理时出现异常：" + studioError, error: true);
            }
            else if (job.Studio != null && !job.Studio.Saved)
            {
                ShowNotice("回答已生成，但未能保存到当前会话；请重试。", error: true);
            }
            else if (savedTurn?.State == "failed")
            {
                ShowNotice("回答已生成，但保存失败：" + (savedTurn.Error ?? "请稍后重试。"), error: true);
            }
            else
            {
                ShowNotice(_isStudent
                    ? "回答已生成并保存。建议仅在本会话内有效；可引用选中文字或摘录到整理本。"
                    : "回答已生成并保存。可在当前课题内针对此结果继续追问。");
            }
            if (!refreshed)
            {
                ApplyLocalJobResult(turn, job);
                RenderTurns(scrollToBottom: true);
            }
            return;
        }

        if (job.State == "cancelled")
        {
            ShowNotice("已停止本轮生成。");
            if (!refreshed)
            {
                ApplyLocalJobResult(turn, job);
                RenderTurns(scrollToBottom: true);
            }
            return;
        }

        var error = FirstNonEmpty(job.Error, studioError, job.Studio?.Saved == false ? "保存失败，请稍后重试。" : null, "生成失败，请稍后重试。");
        ShowNotice(error, error: true);
        if (!refreshed)
        {
            ApplyLocalJobResult(turn, job);
            RenderTurns(scrollToBottom: true);
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
        }
        return "";
    }

    // Used only when the final reload failed (transient transport issue): keep the visible result,
    // but never pretend it is saved when the server said it was not.
    private void ApplyLocalJobResult(StudioTurn turn, JobInfo job)
    {
        if (turn != _pendingTurn && _pendingTurn != null) turn = _pendingTurn;
        if (job.State == "completed")
        {
            if (turn.AssistantMessage == null && !string.IsNullOrEmpty(job.Answer))
            {
                turn.AssistantMessage = new StudioMessage
                {
                    Id = "",
                    TurnId = turn.Id,
                    SessionId = turn.SessionId,
                    Role = "assistant",
                    Action = turn.Action,
                    ActionLabel = turn.ActionLabel,
                    Content = StudioExcerpt.PlainText(StudioExcerpt.BlocksFromMarkdown(job.Answer)),
                    Suggestion = CleanSuggestion(job.Suggestion),
                    CreatedAt = DateTimeOffset.Now.ToString("o")
                };
            }
            turn.State = job.Studio != null && !job.Studio.Saved ? "failed" : "completed";
            turn.Error = job.Studio != null && !job.Studio.Saved ? "未能保存到当前会话，请重试。" : null;
        }
        else if (job.State == "cancelled")
        {
            turn.State = "cancelled";
            turn.Error = "已停止本轮生成。";
        }
        else
        {
            turn.State = "failed";
            turn.Error = FirstNonEmpty(job.Error, job.StudioError, "生成失败，请稍后重试。");
        }
        turn.CompletedAt = DateTimeOffset.Now.ToString("o");
    }

    private static string? CleanSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = StudioExcerpt.SingleLine(text, 300);
        return line.Length > 0 && StudioExcerpt.IsSafeVisibleLine(text) ? line : null;
    }

    private async Task MarkPendingAsync(string state, string error)
    {
        var pending = _pendingTurn;
        if (pending == null || _lifetime.IsCancellationRequested) return;
        var message = Excerpt(error, 240);
        if (message.Length == 0) message = state == "cancelled" ? "已停止本轮生成。" : "生成失败，请稍后重试。";
        try
        {
            var env = await _api.FailTurnAsync(pending.Id, message, state, CancellationToken.None);
            if (env?.Turn != null)
            {
                ReplaceLocalTurn(env.Turn);
            }
            else
            {
                pending.State = state;
                pending.Error = message;
            }
        }
        catch
        {
            pending.State = state;
            pending.Error = message;
        }
        if (_current?.Id == pending.SessionId)
        {
            RenderTurns(scrollToBottom: true);
            UpdateHeaderUi();
            UpdateEmptyState();
        }
    }

    private void ReplaceLocalTurn(StudioTurn incoming)
    {
        var index = _turns.FindIndex(t => t.Id == incoming.Id);
        if (index >= 0) _turns[index] = incoming;
        else _turns.Add(incoming);
        _turns = _turns.OrderBy(t => t.Ordinal).ToList();
    }

    private async Task<bool> TryRefreshTurnsAsync(string sessionId, string? focusTurnId = null, bool scrollToBottom = false)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (attempt > 0) await Task.Delay(400 * attempt, _lifetime.Token);
                var detail = await _api.GetSessionAsync(sessionId, _lifetime.Token);
                if (_closed || _current?.Id != sessionId) return false;
                var previousPage = _turnPage;
                var previousOlder = _hasOlderTurns;
                var merged = new Dictionary<string, StudioTurn>();
                foreach (var existing in _turns) merged[existing.Id] = existing;
                foreach (var incoming in detail.Turns) merged[incoming.Id] = incoming;
                _current = detail.Session;
                _turns = merged.Values.OrderBy(t => t.Ordinal).ToList();
                _hasOlderTurns = previousOlder || detail.HasOlder;
                _turnPage = previousPage > 1 ? previousPage : 1;
                if (focusTurnId != null)
                {
                    _highlightTurnId = focusTurnId;
                    _highlightMessageId = null;
                }
                UpdateHeaderUi();
                UpdateEmptyState();
                RenderTurns(scrollToBottom: scrollToBottom, scrollToHighlight: false);
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (ServiceError) { }
            catch { }
        }
        if (_closed || !IsVisible) return false;
        return false;
    }

    // ------------------------------------------------------------------ turn rendering

    private static string TurnStateText(StudioTurn turn) => turn.State switch
    {
        "queued" => "排队中…",
        "running" => "正在生成…",
        "completed" => "已完成",
        "cancelled" => "已停止",
        "failed" => "生成失败",
        _ => turn.State
    };

    private static string FriendlyTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)) return "";
        var local = time.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private void RenderTurns(bool scrollToBottom, bool scrollToHighlight = false)
    {
        if (TurnsPanel == null) return;
        TurnsPanel.Children.Clear();
        _turnViews.Clear();
        _quoteButtons.Clear();
        _saveButtons.Clear();
        _followButtons.Clear();
        _retryButtons.Clear();
        _suggestionButtons.Clear();
        _suggestionPanels.Clear();
        _turnCards.Clear();
        _highlightMessageBorders.Clear();
        _selectedByTurn.Clear();

        if (_visibleSuggestionMessageId.Length > 0 &&
            !_turns.Any(t => t.AssistantMessage != null && t.AssistantMessage.Id == _visibleSuggestionMessageId))
        {
            _visibleSuggestionMessageId = "";
            _visibleSuggestionTurnId = "";
        }
        if (_isStudent && _visibleSuggestionMessageId.Length == 0 && !_turns.Any(t => t.State is "queued" or "running"))
        {
            var candidate = _turns
                .Where(t => t.AssistantMessage != null && !string.IsNullOrWhiteSpace(t.AssistantMessage.Suggestion) &&
                            !_dismissedSuggestions.Contains(t.AssistantMessage.Id))
                .OrderByDescending(t => t.Ordinal)
                .FirstOrDefault();
            if (candidate?.AssistantMessage != null)
            {
                _visibleSuggestionMessageId = candidate.AssistantMessage.Id;
                _visibleSuggestionTurnId = candidate.Id;
            }
        }

        foreach (var turn in _turns.OrderBy(t => t.Ordinal))
        {
            TurnsPanel.Children.Add(BuildTurnCard(turn));
        }

        UpdateEmptyState();
        UpdateComposerState();

        if (scrollToHighlight && _highlightTurnId != null && _turnCards.TryGetValue(_highlightTurnId, out var target))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { target.BringIntoView(); } catch { }
            }), DispatcherPriority.Loaded);
        }
        else if (scrollToBottom)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { ConversationScroll.ScrollToEnd(); } catch { }
            }), DispatcherPriority.Loaded);
        }
    }

    private Border BuildTurnCard(StudioTurn turn)
    {
        var highlightedTurn = _highlightTurnId == turn.Id;
        var card = new Border
        {
            Background = SBrush(highlightedTurn ? "#FFFDF5" : "#FFFFFF"),
            BorderBrush = SBrush(highlightedTurn ? "#DFA94F" : "#DDE9E7"),
            BorderThickness = new Thickness(highlightedTurn ? 2 : 1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(0, 0, 0, 12)
        };
        SetAutomation(card, "StudioTurn_" + turn.Id, $"动作记录：{turn.ActionLabel}");
        _turnCards[turn.Id] = card;

        var outer = new StackPanel();

        // Header: action badge + follow-up marker on the left, state/time on the right.
        var header = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Border
        {
            Background = SBrush(_isStudent ? "#E5F3EF" : "#EEF2FA"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2, 8, 2),
            Child = new TextBlock
            {
                Text = turn.ActionLabel,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = SBrush(_isStudent ? "#27675F" : "#3C517A")
            }
        });
        if (turn.IsFollowUp)
        {
            left.Children.Add(new TextBlock
            {
                Text = "  · 定向追问",
                FontSize = 11.5,
                Foreground = SBrush("#8A6224"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        header.Children.Add(left);
        var stateText = TurnStateText(turn);
        var time = FriendlyTime(turn.CreatedAt);
        var status = new TextBlock
        {
            Text = time.Length > 0 ? stateText + " · " + time : stateText,
            FontSize = 11,
            Foreground = SBrush(turn.State switch
            {
                "failed" => "#AB391F",
                "cancelled" => "#8A6224",
                "completed" => "#5B727B",
                _ => "#4A7A72"
            }),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(status, 1);
        header.Children.Add(status);
        outer.Children.Add(header);

        // Follow-up target label.
        if (turn.IsFollowUp && !string.IsNullOrWhiteSpace(turn.TargetTurnId))
        {
            var target = _turns.FirstOrDefault(t => t.Id == turn.TargetTurnId);
            if (target != null)
            {
                outer.Children.Add(new TextBlock
                {
                    Text = $"针对 {target.ActionLabel} 结果追问：{Excerpt(target.UserMessage?.Content ?? "已完成结果", 60)}",
                    FontSize = 11.5,
                    Foreground = SBrush("#7A5A26"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                });
            }
        }

        // User message.
        var user = turn.UserMessage;
        if (user != null && (!string.IsNullOrWhiteSpace(user.Content) || !string.IsNullOrWhiteSpace(user.Quote)))
        {
            if (!string.IsNullOrWhiteSpace(user.Quote))
            {
                outer.Children.Add(new Border
                {
                    Background = SBrush("#F7FAF9"),
                    BorderBrush = SBrush("#C9DDD9"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(9, 6, 8, 6),
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "引用原文",
                                FontSize = 11,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = SBrush("#5B727B"),
                                Margin = new Thickness(0, 0, 0, 2)
                            },
                            new TextBlock
                            {
                                Text = user.Quote,
                                FontSize = 12,
                                Foreground = SBrush("#3E555C"),
                                TextWrapping = TextWrapping.Wrap,
                                LineHeight = 19
                            }
                        }
                    }
                });
            }
            if (!string.IsNullOrWhiteSpace(user.Content))
            {
                outer.Children.Add(new Border
                {
                    Background = SBrush("#F1F8F6"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(11, 8, 11, 8),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "你",
                                FontSize = 11.5,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = SBrush("#2B6D65"),
                                Margin = new Thickness(0, 0, 0, 3)
                            },
                            new TextBlock
                            {
                                Text = user.Content,
                                FontSize = 13.5,
                                Foreground = SBrush("#1C353C"),
                                TextWrapping = TextWrapping.Wrap,
                                LineHeight = 21
                            }
                        }
                    }
                });
            }
            if (user.Attachments is { Count: > 0 })
            {
                outer.Children.Add(new Border
                {
                    Background = SBrush("#F6F8F8"),
                    BorderBrush = SBrush("#DCE5E6"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(9, 5, 9, 5),
                    Margin = new Thickness(0, 0, 0, 7),
                    Child = new TextBlock
                    {
                        Text = "附件（仅保留名称，不保存原文件）：" + string.Join("；", user.Attachments.Select(AttachmentRefLabel)),
                        FontSize = 11.5,
                        Foreground = SBrush("#4F666D"),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 18
                    }
                });
            }
            if (user.ContextSources is { Count: > 0 })
            {
                var labels = string.Join("、", user.ContextSources.Select(c => c.Label).Where(l => !string.IsNullOrWhiteSpace(l)));
                if (labels.Length > 0)
                {
                    outer.Children.Add(new TextBlock
                    {
                Text = "本次自动筛选并携带：" + labels + "（仅随该次请求发送）",
                        FontSize = 11.5,
                        Foreground = SBrush("#6C858B"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(1, 0, 0, 5)
                    });
                }
            }
        }

        // Assistant message / pending / failure.
        var assistant = turn.AssistantMessage;
        if (assistant != null)
        {
            var view = new MarkdownView
            {
                Text = assistant.Content ?? "",
                Compact = true,
                Selectable = true,
                Margin = new Thickness(0, 2, 0, 0)
            };
            SetAutomation(view, "StudioAnswer_" + turn.Id, "AI 回答");
            var turnId = turn.Id;
            view.SelectedTextChanged += text =>
            {
                _selectedByTurn[turnId] = text ?? "";
                if (_quoteButtons.TryGetValue(turnId, out var quoteButton))
                {
                    quoteButton.IsEnabled = !_busy && !_opening;
                }
            };
            _turnViews[turn.Id] = view;

            var highlightMessage = highlightedTurn && !string.IsNullOrWhiteSpace(_highlightMessageId) &&
                                   string.Equals(_highlightMessageId, assistant.Id, StringComparison.Ordinal);
            if (highlightMessage)
            {
                var wrapper = new Border
                {
                    Background = SBrush("#FFF8E3"),
                    BorderBrush = SBrush("#E6B865"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 5, 8, 5),
                    Child = view
                };
                _highlightMessageBorders[assistant.Id] = wrapper;
                outer.Children.Add(wrapper);
            }
            else
            {
                outer.Children.Add(view);
            }

            var footer = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            var quoteButton = SmallButton("引用选中", "StudioQuote_" + turn.Id, "把当前回答中选中的文字引用到本轮提问", (_, _) => QuoteSelected(turn));
            quoteButton.IsEnabled = true;
            _quoteButtons[turn.Id] = quoteButton;
            footer.Children.Add(quoteButton);
            if (_isStudent)
            {
                var saveButton = SmallButton("摘录到整理本", "StudioSave_" + turn.Id, "把当前回答摘录保存到独立整理本", async (_, _) => await SaveExcerptAsync(turn));
                _saveButtons[turn.Id] = saveButton;
                footer.Children.Add(saveButton);
            }
            else if (IsTeacherResultAction(turn.Action))
            {
                var followButton = SmallButton("针对此结果追问", "StudioFollow_" + turn.Id, "基于这条结果继续定向追问", (_, _) => SetFollowUpTarget(turn));
                _followButtons[turn.Id] = followButton;
                footer.Children.Add(followButton);
            }
            if (turn.State is "failed" or "cancelled")
            {
                var retryButton = SmallButton("重试", "StudioRetry_" + turn.Id, "把本轮问题填回输入框后重试", (_, _) => RetryTurn(turn));
                _retryButtons[turn.Id] = retryButton;
                footer.Children.Add(retryButton);
            }
            if (footer.Children.Count > 0) outer.Children.Add(footer);

            if (_isStudent && !string.IsNullOrWhiteSpace(assistant.Suggestion) &&
                string.Equals(assistant.Id, _visibleSuggestionMessageId, StringComparison.Ordinal) &&
                !_dismissedSuggestions.Contains(assistant.Id))
            {
                var panel = BuildSuggestionPanel(turn, assistant);
                _suggestionPanels[assistant.Id] = panel;
                outer.Children.Add(panel);
            }
        }
        else
        {
            if (turn.State is "queued" or "running")
            {
                outer.Children.Add(new Border
                {
                    Background = SBrush("#F5FAF9"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(11, 9, 11, 9),
                    Margin = new Thickness(0, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = turn.State == "queued" ? "已提交，正在排队生成，请稍候…" : "正在生成回答，请稍候…",
                        FontSize = 13,
                        Foreground = SBrush("#4A7A72"),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }
            else
            {
                var message = !string.IsNullOrWhiteSpace(turn.Error)
                    ? turn.Error
                    : turn.State == "cancelled" ? "已停止本轮生成。" : "本轮生成失败，请稍后重试。";
                var errorPanel = new Border
                {
                    Background = SBrush("#FFF4EF"),
                    BorderBrush = SBrush("#F0C7B8"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(11, 8, 11, 8),
                    Child = new TextBlock
                    {
                        Text = message,
                        FontSize = 12.5,
                        Foreground = SBrush("#8B3A24"),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20
                    }
                };
                outer.Children.Add(errorPanel);
                var footer = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
                var retryButton = SmallButton("重试", "StudioRetry_" + turn.Id, "把本轮问题填回输入框后重试", (_, _) => RetryTurn(turn));
                _retryButtons[turn.Id] = retryButton;
                footer.Children.Add(retryButton);
                outer.Children.Add(footer);
            }
        }

        card.Child = outer;
        return card;
    }

    private Border BuildSuggestionPanel(StudioTurn turn, StudioMessage assistant)
    {
        var panel = new Border
        {
            Background = SBrush("#F0F8F6"),
            BorderBrush = SBrush("#BFE1DA"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 0)
        };
        SetAutomation(panel, "StudioSuggestionPanel_" + assistant.Id, "智能建议");
        var stack = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var dismiss = SmallButton("收起", "StudioDismissSuggestion_" + assistant.Id, "收起当前回答的建议（Esc）", (_, _) => DismissCurrentSuggestion());
        dismiss.Margin = new Thickness(0);
        dismiss.Padding = new Thickness(7, 1, 7, 1);
        dismiss.FontSize = 11;
        DockPanel.SetDock(dismiss, Dock.Right);
        head.Children.Add(dismiss);
        head.Children.Add(new TextBlock
        {
            Text = "下一步建议（仅本会话，点击填入输入框）",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = SBrush("#2B6D65"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(head);

        var suggestion = (assistant.Suggestion ?? "").Trim();
        var button = new Button
        {
            Content = suggestion,
            Style = (Style)FindResource("SSmall"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0),
            Padding = new Thickness(9, 6, 9, 6),
            ToolTip = "点击把这条建议填入输入框，可修改后再发送"
        };
        SetAutomation(button, "StudioUseSuggestion_" + assistant.Id, "采用建议：" + suggestion);
        button.Click += (_, _) => ApplySuggestion(turn, suggestion);
        _suggestionButtons[assistant.Id] = button;
        stack.Children.Add(button);
        panel.Child = stack;
        return panel;
    }

    private void ApplySuggestion(StudioTurn turn, string suggestion)
    {
        if (_busy || _opening) return;
        var text = (suggestion ?? "").Trim();
        if (text.Length == 0) return;
        PromptBox.Text = text;
        PromptBox.CaretIndex = PromptBox.Text.Length;
        PromptBox.Focus();
        ShowNotice("已把建议填入输入框；可修改后发送，或按 Esc 收起这条建议。");
    }

    private void DismissCurrentSuggestion()
    {
        if (_visibleSuggestionMessageId.Length == 0)
        {
            ShowNotice("当前没有可收起的建议。");
            return;
        }
        var id = _visibleSuggestionMessageId;
        _dismissedSuggestions.Add(id);
        if (_suggestionPanels.TryGetValue(id, out var panel)) panel.Visibility = Visibility.Collapsed;
        _visibleSuggestionMessageId = "";
        _visibleSuggestionTurnId = "";
        UpdateComposerState();
        ShowNotice("已收起当前回答的建议，本次回答范围内不再显示。");
    }

    private void QuoteSelected(StudioTurn turn)
    {
        if (_busy || _opening) return;
        var selected = _selectedByTurn.TryGetValue(turn.Id, out var s) ? s : "";
        if (string.IsNullOrWhiteSpace(selected) && _turnViews.TryGetValue(turn.Id, out var view)) selected = view.SelectedText ?? "";
        selected = selected.Trim();
        if (selected.Length == 0)
        {
            ShowNotice("请先在回答中划选要引用的文字，再点击“引用选中”。", error: true);
            return;
        }
        if (selected.Length > 2000)
        {
            selected = selected[..2000];
            ShowNotice("引用内容较长，已保留前 2000 字。");
        }
        _quote = selected;
        UpdateAttachmentUi();
        ShowNotice("已引用选中文字；它会随本轮问题一并发送，切换会话后清空。");
        if (!_isBusyForFocus()) PromptBox.Focus();
    }

    private bool _isBusyForFocus() => _busy || _opening;

    private void SetFollowUpTarget(StudioTurn turn)
    {
        if (_busy || _opening) return;
        _followUpTurnId = turn.IsFollowUp && !string.IsNullOrWhiteSpace(turn.TargetTurnId) ? turn.TargetTurnId : turn.Id;
        UpdateAttachmentUi();
        PromptBox.Focus();
        ShowNotice("正在针对该结果追问：发送时会标明追问来源，并只附带这条结果的必要上下文。");
    }

    private void RetryTurn(StudioTurn turn)
    {
        if (_busy || _opening || _current == null) return;
        var user = turn.UserMessage;
        if (user == null || string.IsNullOrWhiteSpace(user.Content))
        {
            ShowNotice("该记录缺少原始问题，无法重试。", error: true);
            return;
        }
        SelectAction(turn.Action, clearFollowUp: true);
        _quote = string.IsNullOrWhiteSpace(user.Quote) ? null : user.Quote;
        _followUpTurnId = turn.IsFollowUp ? turn.TargetTurnId : null;
        PromptBox.Text = user.Content;
        PromptBox.CaretIndex = PromptBox.Text.Length;
        UpdateAttachmentUi();
        PromptBox.Focus();
            ShowNotice("已恢复上次的问题、动作与引用；重新发送时系统会按当前问题再次自动筛选必要摘要。");
    }

    // ------------------------------------------------------------------ notebook / export entry points

    private NotebookWindow EnsureNotebook()
    {
        if (_notebook != null) return _notebook;
        _notebook = new NotebookWindow(_api, NavigateToSourceAsync) { Owner = this };
        return _notebook;
    }

    private void NotebookClick(object sender, RoutedEventArgs e)
    {
        if (!_isStudent)
        {
            ShowNotice("教师无权访问学生整理本。", error: true);
            return;
        }
        if (_closed || _appClosing) return;
        try
        {
            EnsureNotebook();
            if (!_notebook!.IsVisible) _notebook.Show();
            if (_notebook.WindowState == WindowState.Minimized) _notebook.WindowState = WindowState.Normal;
            _notebook.Activate();
        }
        catch (InvalidOperationException ex) { ShowNotice(ex.Message, error: true); }
        catch { ShowNotice("打开整理本失败，请稍后重试。", error: true); }
    }

    private async Task<bool> NavigateToSourceAsync(string sessionId, string turnId, string? messageId)
    {
        if (_closed || _appClosing) return false;
        if (_busy || _opening)
        {
            ShowNotice("当前有生成任务进行中，请稍后再回到原对话。", error: true);
            return false;
        }
        try
        {
            _notebook?.Hide();
            if (!IsVisible) ShowFromMain(); else Activate();
            var ok = _current?.Id == sessionId
                ? await LocateTurnAsync(sessionId, turnId, messageId)
                : await OpenSessionAsync(sessionId, clearPrompt: true, highlightTurnId: turnId, highlightMessageId: messageId);
            if (ok) ShowNotice("已从整理本回到原对话，并定位到来源记录。");
            return ok;
        }
        catch (OperationCanceledException) { return false; }
        catch (ServiceError ex)
        {
            ShowNotice("回到原对话失败：" + ex.Message, error: true);
            return false;
        }
        catch
        {
            ShowNotice("回到原对话失败，请稍后重试。", error: true);
            return false;
        }
    }

    private async Task SaveExcerptAsync(StudioTurn turn)
    {
        if (!_isStudent || _busy || _excerptBusy || _closed) return;
        var message = turn.AssistantMessage;
        if (message == null || string.IsNullOrWhiteSpace(message.Content))
        {
            ShowNotice("当前回答还没有可摘录的可见正文。", error: true);
            return;
        }
        _excerptBusy = true;
        try
        {
            var blocks = StudioExcerpt.BlocksFromMarkdown(message.Content);
            if (blocks.Count == 0)
            {
                ShowNotice("当前回答没有可摘录的可见正文。", error: true);
                return;
            }
            var notebook = EnsureNotebook();
            var source = new StudioSource
            {
                SessionId = turn.SessionId,
                TurnId = turn.Id,
                MessageId = message.Id ?? "",
                Question = turn.UserMessage?.Content ?? "",
                At = !string.IsNullOrWhiteSpace(message.CreatedAt) ? message.CreatedAt : turn.CreatedAt
            };
            var saved = await notebook.OpenDraftAsync(blocks, source, turn.UserMessage?.Content);
            if (saved) ShowNotice("已摘录到整理本，可继续补充标签、备注或复习状态。");
            else ShowNotice("未保存摘录；回答仍在当前对话中。");
        }
        catch (ServiceError ex)
        {
            ShowNotice("打开整理本失败：" + ex.Message, error: true);
        }
        catch (InvalidOperationException ex)
        {
            ShowNotice(ex.Message, error: true);
        }
        catch
        {
            ShowNotice("打开整理本失败，请稍后重试。", error: true);
        }
        finally
        {
            _excerptBusy = false;
            UpdateComposerState();
        }
    }
}
