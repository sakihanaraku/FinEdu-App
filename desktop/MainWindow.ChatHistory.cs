using System.Globalization;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace FinEduApp;

// The unified chat UI uses Studio as its persisted history and turn store. Entry is still one
// conversation; every turn keeps its own action and target.
public partial class MainWindow
{
    private sealed class ChatEntryLink
    {
        public string SessionId = "";
        public bool StudioBacked;
        public bool Deleted;
        public int Epoch;
        public StudioSessionSummary? Summary;
    }

    private sealed class ChatTurnRoute
    {
        public Entry Entry = null!;
        public ChatMessage User = null!;
        public ChatMessage Answer = null!;
        public ChatMessage? Target;
        public int Epoch;
        public bool UsesStudioJob;
        public string SessionId = "";
        public string PendingTurnId = "";
        public string Prompt = "";
        public string Quote = "";
        public string Action = "";
        public string Model = "";
        public string Effort = "";
        public string TargetId = "";
        public string[] AttachmentIds = [];
        public List<StudioAttachmentRef> Attachments = [];
        public bool Finalized;
        public bool Imported;
        public Task<bool>? ImportTask;
    }

    private StudioApi? chatStudioApi;
    private readonly ConditionalWeakTable<Entry, ChatEntryLink> chatEntryLinks = new();
    private readonly ConditionalWeakTable<ChatMessage, ChatTurnRoute> chatTurns = new();
    private int chatHistoryEpoch;
    private int chatHistoryLoadVersion;
    private string? chatHistoryLoadedKey;
    private bool chatHistoryLoading;
    private const int ChatMaxPages = 1000;

    private StudioApi ChatStudio => chatStudioApi ??= new StudioApi(service);
    private static bool ChatJobTerminal(string state) => state is "completed" or "failed" or "cancelled" or "skipped";

    private ChatEntryLink ChatLinkFor(Entry entry) => chatEntryLinks.GetValue(entry,
        static _ => new ChatEntryLink());

    private bool ChatRouteIsCurrent(ChatTurnRoute route) =>
        route.Epoch == chatHistoryEpoch && AccountCurrent && !route.Entry.Dropped &&
        route.Entry.Owner == activeAccount;

    private void ChatRequireCurrent(ChatTurnRoute route, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !ChatRouteIsCurrent(route))
            throw new OperationCanceledException(ct);
    }

    private ChatTurnRoute? ChatActiveRoute(Entry entry) =>
        entry.Pending is { } pending && chatTurns.TryGetValue(pending, out var route) ? route : null;

    private ChatTurnRoute ChatTurnStarted(Entry entry, ChatMessage user, ChatMessage answer,
        ChatMessage? target, List<StudioAttachmentRef> attachments, string[] attachmentIds, string model, string effort)
    {
        var link = ChatLinkFor(entry);
        var route = new ChatTurnRoute
        {
            Entry = entry, User = user, Answer = answer, Target = target, Epoch = chatHistoryEpoch,
            UsesStudioJob = !service.Offline && !entry.AutoDelegate,
            SessionId = link.SessionId, Prompt = user.SourcePrompt, Action = user.ActionCode,
            Quote = user.Quote,
            Model = model, Effort = effort, TargetId = target?.TurnId ?? "",
            Attachments = attachments, AttachmentIds = attachmentIds
        };
        link.Epoch = route.Epoch;
        if (route.UsesStudioJob) link.StudioBacked = true;
        chatTurns.Add(answer, route);
        return route;
    }

    private void ChatTurnAccepted(Entry entry, ChatMessage answer, JobInfo job) { }

    private void ChatTurnFinished(Entry entry, ChatMessage user, ChatMessage answer)
    {
        if (entry.Dropped || answer.State != "normal" || answer.Failed || answer.Text.Length == 0) return;
        if (!chatTurns.TryGetValue(answer, out var route) || route.UsesStudioJob || route.Imported ||
            route.ImportTask != null) return;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        route.ImportTask = completion.Task;
        _ = ChatImportLegacyAsync(route, completion);
    }

    // The original offline/delegated path stays responsible for the model request; only its
    // completed turn is imported once, into the bound Studio session or a newly created one.
    private async Task ChatImportLegacyAsync(ChatTurnRoute route, TaskCompletionSource<bool> completion)
    {
        var imported = false;
        try
        {
            if (!ChatRouteIsCurrent(route) || route.Entry.Pending != null) return;
            var link = ChatLinkFor(route.Entry);
            if (link.Deleted) return;
            var suggestion = SuggestionText.Normalize(route.Entry.Info.Suggestion);
            var ids = route.AttachmentIds.Length > 0 ? route.AttachmentIds : null;
            var refs = route.Attachments.Count > 0 ? route.Attachments : null;
            StudioTurnEnvelope? env;
            if (!string.IsNullOrWhiteSpace(link.SessionId) && !link.Deleted)
                env = await ChatStudio.ImportTurnAsync(link.SessionId, route.Action, route.Prompt,
                    route.Answer.Text, suggestion, ids, refs, route.Quote, lifetime.Token);
            else
                env = await ChatStudio.ImportAnyAsync(route.Action, route.Prompt, route.Answer.Text,
                    suggestion, refs, route.Quote, lifetime.Token);
            if (!ChatRouteIsCurrent(route) || link.Deleted) return;
            if (env?.Turn is not { } turn || string.IsNullOrWhiteSpace(turn.Id)) return;
            var sessionId = string.IsNullOrWhiteSpace(turn.SessionId) ? env.Session?.Id ?? link.SessionId : turn.SessionId;
            if (string.IsNullOrWhiteSpace(sessionId)) return;
            route.SessionId = sessionId;
            route.PendingTurnId = turn.Id;
            route.Imported = true;
            link.SessionId = sessionId;
            link.StudioBacked = true;
            route.User.TurnId = turn.Id;
            route.Answer.TurnId = turn.Id;
            imported = true;
            NotifySessionCatalogChanged();
            if (ReferenceEquals(Selected, route.Entry)) UpdateChatFollowTargetUi();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { }
        finally { completion.TrySetResult(imported); }
    }

    /// <summary>The target must already have a real Studio turn id before it can be sent.</summary>
    private async Task<bool> ChatWaitForTargetAsync(ChatMessage? target, CancellationToken ct)
    {
        if (target == null) return true;
        if (!chatTurns.TryGetValue(target, out var route) || route.UsesStudioJob)
            return !string.IsNullOrWhiteSpace(target.TurnId);
        if (route.ImportTask != null)
        {
            try { await route.ImportTask.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        }
        return route.Imported && route.PendingTurnId.Length > 0 && target.TurnId == route.PendingTurnId;
    }

    private async Task<List<StudioContextItem>> ChatContextForAsync(ChatTurnRoute route, CancellationToken ct)
    {
        var context = new List<StudioContextItem>();
        var api = ChatStudio;
        if (!api.IsStudent || route.Action is not ("coach" or "practice")) return context;
        StudioContextItem? item = null;
        try
        {
            if (route.Action == "coach")
            {
                var archive = await api.StudyArchiveAsync(ct);
                var summary = ChatSummarizeProfile(archive?.Profile, route.Prompt);
                if (summary.Length > 0)
                    item = new StudioContextItem { Kind = "profile", Label = "学习画像摘要", Excerpt = summary };
            }
            else
            {
                var memories = await api.MemoriesAsync(ct);
                item = ChatMemoryContext(memories?.Entries, route.Prompt);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ServiceError) { return context; }
        catch (Exception) { return context; }
        if (item != null && !string.IsNullOrWhiteSpace(item.Excerpt))
        {
            if (item.Excerpt.Length > 1200) item.Excerpt = item.Excerpt[..1199] + "…";
            context.Add(item);
        }
        return context;
    }

    private static readonly Regex ChatProfileMetaLine = new(
        @"^(上次更新|更新时间|生成时间|导出时间|数据来源|完整档案|原始档案|证据|依据)\s*[：:]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ChatProfileKeywords =
    [
        "目标", "薄弱", "偏好", "掌握", "错", "计划", "卡", "困难", "注意", "习惯", "基础", "方法", "建议", "需要"
    ];

    // Bounded on-demand summaries identical in scope to the original chat summaries: never the full archive.
    private static string ChatSummarizeProfile(string? profile, string prompt)
    {
        if (string.IsNullOrWhiteSpace(profile)) return "";
        var candidates = new List<string>();
        var rawLength = 0;
        foreach (var raw in profile.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !StudioExcerpt.IsSafeVisibleLine(raw)) continue;
            rawLength += line.Length + 1;
            line = line.TrimStart('#').Trim();
            if (line.StartsWith('>')) line = line.TrimStart('>').Trim();
            if (line.StartsWith("- ")) line = "- " + line[2..].Trim();
            if (line.Length == 0 || line is "学习者画像" or "学习画像" || ChatProfileMetaLine.IsMatch(line)) continue;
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
                    if (room >= 24) sb.Append(sep).Append(line.AsSpan(0, room - 1)).Append('…');
                    break;
                }
                sb.Append(sep).Append(line);
            }
            return sb.ToString();
        }

        if (rawLength <= 900) return Compose(candidates, 900);
        var terms = ChatPromptTerms(prompt);
        var relevant = candidates.Where(line => terms.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)));
        var key = relevant.Concat(candidates.Where(line => ChatProfileKeywords.Any(line.Contains))).Distinct().ToList();
        return Compose(key.Count > 0 ? key : candidates, 900);
    }

    private static readonly Regex ChatAsciiWord = new(@"[A-Za-z][A-Za-z0-9_+#.-]{1,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ChatCjkRun = new(@"[\u4e00-\u9fff]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static List<string> ChatPromptTerms(string? prompt)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = prompt ?? "";
        foreach (Match match in ChatAsciiWord.Matches(text))
            if (match.Value.Length >= 2) terms.Add(match.Value);
        foreach (Match match in ChatCjkRun.Matches(text))
        {
            var run = match.Value;
            for (var i = 0; i + 1 < run.Length && terms.Count < 80; i++) terms.Add(run.Substring(i, 2));
        }
        return terms.Take(80).ToList();
    }

    private static StudioContextItem? ChatMemoryContext(IEnumerable<MemoryEntry>? source, string prompt)
    {
        var entries = (source ?? []).Where(e => e != null && !string.IsNullOrWhiteSpace(e.Content)).ToList();
        if (entries.Count == 0) return null;
        var terms = ChatPromptTerms(prompt);
        int Score(MemoryEntry e)
        {
            var score = 0;
            if (!string.IsNullOrWhiteSpace(e.Subject) && prompt.Contains(e.Subject, StringComparison.OrdinalIgnoreCase)) score += 8;
            foreach (var tag in e.Tags ?? [])
                if (!string.IsNullOrWhiteSpace(tag) && prompt.Contains(tag, StringComparison.OrdinalIgnoreCase)) score += 5;
            if (!string.IsNullOrWhiteSpace(e.KindLabel) && prompt.Contains(e.KindLabel, StringComparison.OrdinalIgnoreCase)) score += 2;
            var content = e.Content ?? "";
            foreach (var term in terms)
                if (content.Contains(term, StringComparison.OrdinalIgnoreCase)) score++;
            return score;
        }
        var ranked = entries.Select(e => new { Entry = e, Score = Score(e) })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Entry.UpdatedAt, StringComparer.Ordinal)
            .ThenByDescending(x => x.Entry.CreatedAt, StringComparer.Ordinal)
            .Select(x => x.Entry);
        var sb = new StringBuilder();
        var picked = 0;
        foreach (var entry in ranked)
        {
            if (picked >= 4) break;
            var kind = string.IsNullOrWhiteSpace(entry.KindLabel) ? "学习记忆" : entry.KindLabel.Trim();
            var line = "- " + kind + "：" + StudioExcerpt.SingleLine(entry.Content, 260);
            if (sb.Length + line.Length + 1 > 1000) break;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
            picked++;
        }
        return picked == 0 ? null : new StudioContextItem
        {
            Kind = "memory",
            Label = string.IsNullOrWhiteSpace(prompt) ? "最近学习记忆摘要" : "相关学习记忆摘要",
            Excerpt = sb.ToString()
        };
    }

    // The Studio request is always history-free. Only the explicitly selected target turn is sent.
    private async Task<StudioTurn> ChatBeginStudioTurnAsync(ChatTurnRoute route, CancellationToken ct)
    {
        var link = ChatLinkFor(route.Entry);
        ChatRequireCurrent(route, ct);
        if (route.TargetId.Length > 0)
        {
            if (!await ChatWaitForTargetAsync(route.Target, ct))
                throw new ServiceError("被追问的历史结果尚未成功保存，请稍后重试。");
            ChatRequireCurrent(route, ct);
            if (route.Target != null && !string.IsNullOrWhiteSpace(route.Target.TurnId))
                route.TargetId = route.Target.TurnId;
        }
        var context = await ChatContextForAsync(route, ct);
        ChatRequireCurrent(route, ct);
        if (link.Deleted) throw new OperationCanceledException(ct);
        var sessionId = !string.IsNullOrWhiteSpace(link.SessionId) ? link.SessionId : route.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var created = await ChatStudio.CreateSessionAsync(null, null, null, null, ct);
            if (created?.Session is not { } session || string.IsNullOrWhiteSpace(session.Id))
                throw new ServiceError("服务端未返回有效会话，请稍后重试。");
            ChatRequireCurrent(route, ct);
            if (link.Deleted) throw new OperationCanceledException(ct);
            sessionId = session.Id;
            link.SessionId = sessionId;
            link.StudioBacked = true;
            route.SessionId = sessionId;
            TaskSidebarApplySessionSummary(route.Entry, session);
        }
        var env = await ChatStudio.BeginTurnAsync(sessionId, route.Action, route.Prompt,
            route.Quote.Length > 0 ? route.Quote : null,
            context.Count > 0 ? context : null, followUp: route.TargetId.Length > 0,
            targetTurnId: route.TargetId.Length > 0 ? route.TargetId : null,
            attachmentIds: route.AttachmentIds.Length > 0 ? route.AttachmentIds : null, ct: ct);
        if (env?.Turn is not { } turn || string.IsNullOrWhiteSpace(turn.Id))
            throw new ServiceError("服务端未返回有效轮次，请稍后重试。");
        ChatRequireCurrent(route, ct);
        if (link.Deleted) throw new OperationCanceledException(ct);
        TaskSidebarApplySessionSummary(route.Entry, env?.Session);
        if (env?.Session == null) NotifySessionCatalogChanged();
        var boundSession = string.IsNullOrWhiteSpace(turn.SessionId) ? sessionId : turn.SessionId;
        link.SessionId = boundSession;
        route.SessionId = boundSession;
        route.PendingTurnId = turn.Id;
        route.User.TurnId = turn.Id;
        route.Answer.TurnId = turn.Id;
        return turn;
    }

    private async Task<JobInfo> ChatSubmitStudioJobAsync(ChatTurnRoute route, StudioTurn turn, CancellationToken ct)
    {
        ChatRequireCurrent(route, ct);
        var job = await ChatStudio.SubmitStudioJobAsync(turn, route.Model, route.Effort,
            route.AttachmentIds.Length > 0 ? route.AttachmentIds : null, ct);
        if (job == null || string.IsNullOrWhiteSpace(job.Id))
            throw new ServiceError("服务端未返回有效任务，请稍后重试。");
        ChatRequireCurrent(route, ct);
        return job;
    }

    private async Task<JobInfo> ChatPollStudioJobAsync(ChatTurnRoute route, string jobId, CancellationToken ct)
    {
        var job = await ChatStudio.PollJobAsync(jobId, ct);
        ChatRequireCurrent(route, ct);
        return job;
    }

    private async Task<JobInfo> ChatCancelJobAsync(Entry entry, string jobId, CancellationToken ct)
    {
        var route = ChatActiveRoute(entry);
        if (route is not { UsesStudioJob: true }) return await service.Cancel(jobId, ct);
        var result = await ChatStudio.CancelJobAsync(jobId, ct);
        if (result.State is "completed" or "cancelled" or "failed" or "skipped")
            result = await ChatReconcileStudioTerminalAsync(route, result, ct);
        return result;
    }

    // Never overwrite a turn that already reached a server terminal state. On local failures the
    // caller explicitly marks a pending turn failed/cancelled once; successful jobs are reconciled
            // from the saved Studio turn before the unified timeline is finalized.
    private async Task<JobInfo> ChatReconcileStudioTerminalAsync(ChatTurnRoute route, JobInfo job, CancellationToken ct)
    {
        if (!ChatJobTerminal(job.State)) return job;
        route.Finalized = true;
        if (job.State == "completed")
        {
            var saveFailed = job.Studio is { Saved: false };
            StudioTurn? saved = null;
            StudioSessionSummary? refreshedSession = null;
            try
            {
                var env = await ChatStudio.GetTurnAsync(route.PendingTurnId, ct);
                ChatRequireCurrent(route, ct);
                saved = env?.Turn;
                refreshedSession = env?.Session;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ServiceError) { }
            catch (Exception) { }
            if (refreshedSession != null && AccountCurrent && route.Epoch == chatHistoryEpoch &&
                route.Entry.Owner == activeAccount && !route.Entry.Dropped)
                TaskSidebarApplySessionSummary(route.Entry, refreshedSession);
            if (saved != null)
            {
                if (saved.State == "completed" && saved.AssistantMessage is { } stored &&
                    !string.IsNullOrWhiteSpace(stored.Content))
                    return job with
                    {
                        Answer = stored.Content, Suggestion = stored.Suggestion ?? job.Suggestion,
                        Subagent = stored.Subagent ?? job.Subagent, Error = ""
                    };
                if (saved.State is "failed" or "cancelled" or "skipped")
                    return job with
                    {
                        State = saved.State == "cancelled" ? "cancelled" : "failed",
                        Answer = "", Error = saved.Error ?? job.Error
                    };
            }
            // The job snapshot is authoritative when it confirms persistence; a transient read of
            // the saved turn must not cause a second generation request or a duplicate import.
            if (!saveFailed && job.Studio is { Saved: true } && !string.IsNullOrWhiteSpace(job.Answer))
                return job with { Error = "" };
            if (!string.IsNullOrWhiteSpace(job.StudioError))
                return job with { State = "failed", Answer = "", Error = job.StudioError.Trim() };
            if (saveFailed)
                return job with { State = "failed", Error = "未能保存到当前会话，请重试。" };
            return job with { State = "failed", Error = "未能读取已保存的回答，请稍后重试。" };
        }
        return job;
    }

    private async Task ChatAbortStudioTurnAsync(ChatTurnRoute? route, string state, string error)
    {
        if (route is not { UsesStudioJob: true, Finalized: false } || string.IsNullOrWhiteSpace(route.PendingTurnId)) return;
        if (!AccountCurrent || route.Epoch != chatHistoryEpoch || route.Entry.Owner != activeAccount) return;
        route.Finalized = true;
        try
        {
            await ChatStudio.FailTurnAsync(route.PendingTurnId,
                string.IsNullOrWhiteSpace(error) ? "生成失败，请稍后重试。" : error,
                state == "cancelled" ? "cancelled" : "failed", CancellationToken.None);
        }
        catch (Exception) { }
    }

    private void ResetChatHistoryView()
    {
        chatHistoryEpoch++;
        chatHistoryLoadVersion++;
        TaskSidebarReset();
        foreach (var entry in entries) entry.Dropped = true;
        entries.Clear();
        History.SelectedItem = null;
        chatHistoryLoadedKey = null;
        chatHistoryLoading = false;
    }

    private void OnTrashSessionRestored(string sessionId)
    {
        if (!AccountCurrent || service.Offline || string.IsNullOrWhiteSpace(sessionId)) return;
        Round2HomeInvalidate();
        _ = Round2HomeLoadAsync();
        _ = ChatHistoryRefreshAfterRestoreAsync(sessionId);
    }

    /// <summary>
    /// Merge one restored studio session into the current account's in-memory history without
    /// resetting epochs or replacing live entries (which would interrupt running turns and drafts).
    /// </summary>
    private async Task ChatHistoryRefreshAfterRestoreAsync(string sessionId)
    {
        if (!AccountCurrent || activeAccount is not ("student" or "teacher") || service.Offline || sessionId.Length == 0)
            return;
        var key = activeAccount;
        var epoch = chatHistoryEpoch;
        var ct = lifetime.Token;
        try
        {
            if (chatHistoryLoadedKey != key) await ChatEnsureHistoryLoadedAsync();
            for (var i = 0; i < 200 && (chatHistoryLoading || taskSidebarLoadingMore); i++)
            {
                await Task.Delay(50, ct);
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            }
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            Func<bool> alreadyBound = () => entries.Any(e => e.Owner == key && !e.Dropped &&
                chatEntryLinks.TryGetValue(e, out var bound) && bound.SessionId == sessionId);
            if (alreadyBound()) return;
            var detail = await ChatStudio.GetSessionAsync(sessionId, ct);
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            var summary = detail?.Session;
            if (summary == null || string.IsNullOrWhiteSpace(summary.Id)) return;
            var allTurns = new List<StudioTurn>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 1; page <= ChatMaxPages; page++)
            {
                var result = await ChatStudio.GetTurnsAsync(sessionId, page, 50, ct);
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                if (result?.Items is not { Count: > 0 }) break;
                foreach (var turn in result.Items)
                    if (turn != null && !string.IsNullOrWhiteSpace(turn.Id) && ids.Add(turn.Id)) allTurns.Add(turn);
                if (!result.HasMore) break;
            }
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            if (allTurns.Count == 0 || alreadyBound()) return;
            allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
            var entry = ChatHydrateEntry(summary, allTurns, key);
            if (entry == null) return;
            taskSidebarPendingSessions.RemoveAll(x => x.Id == sessionId);
            if (taskSidebarFailedSessions.Remove(sessionId)) taskSidebarLoadMoreNotice = "";
            entries.Add(entry);
            TaskSidebarPopulateFilters();
            TaskSidebarUpdateLoadMoreUi();
            Render();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException or TaskCanceledException)
        {
            if (epoch == chatHistoryEpoch && AccountCurrent && key == activeAccount)
            {
                taskSidebarLoadMoreNotice = "恢复的会话暂未同步到侧栏，可稍后重试或重新打开回收站：" + UiFailureText(ex);
                TaskSidebarUpdateLoadMoreUi();
            }
        }
    }

    private static Mode ChatModeFor(string? action, string owner)
    {
        var known = Options.FirstOrDefault(m => m.ActionCode(owner) == action || m.Code == action);
        if (known != null) return known;
        return owner == "student" ? Options.First(m => m.Code == "coach") : Options.First(m => m.Code == "tutor");
    }

    private static string ChatSavedActionLabel(string? action, string owner, string? serverLabel = null)
    {
        action = action?.Trim();
        serverLabel = serverLabel?.Trim();
        var mode = Options.FirstOrDefault(m => m.ActionCode(owner) == action || m.Code == action);
        if (mode != null) return mode.ActionLabel(owner);
        // 旧版教师对话使用「教学顾问」旧称；当前产品统一称「备课讨论」。
        if (owner == "teacher" && (serverLabel == "教学顾问" || action is "advisor" or "teaching" or "teaching_advisor")) return "备课讨论";
        return !string.IsNullOrWhiteSpace(serverLabel) ? serverLabel! : action ?? "";
    }

    private static string ChatSavedTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
            ? when.ToLocalTime().ToString("HH:mm") : "";
    }

    private static string ChatSavedSize(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";

    private static string ChatSavedAttachments(List<StudioAttachmentRef>? attachments)
    {
        if (attachments is not { Count: > 0 }) return "";
        return string.Join("，", attachments.Where(a => a != null).Select(a =>
            $"{a.Name}（{StudioAttachmentInfo.KindLabel(a.Kind)} · {ChatSavedSize(a.Size)}）"));
    }

    // History is read from Studio's existing paginated endpoints, never from local user data.
    // All existing items are detached first so an in-flight poll can never mutate a reloaded Entry.
    private async Task ChatEnsureHistoryLoadedAsync()
    {
        if (!AccountCurrent || activeAccount is not ("student" or "teacher") || service.Offline) return;
        var key = activeAccount;
        if (chatHistoryLoadedKey == key || chatHistoryLoading) return;
        chatHistoryLoading = true;
        var epoch = chatHistoryEpoch;
        var version = ++chatHistoryLoadVersion;
        var ct = lifetime.Token;
        taskSidebarPendingSessions.Clear();
        taskSidebarPendingOwner = "";
        TaskSidebarUpdateLoadMoreUi();
        try
        {
            var sessions = new List<StudioSessionSummary>();
            for (var page = 1; page <= ChatMaxPages; page++)
            {
                var result = await ChatStudio.ListSessionsAsync(page, 50, null, ct);
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                if (result?.Items is not { Count: > 0 }) break;
                foreach (var session in result.Items)
                    if (session != null && session.TurnCount > 0 && !string.IsNullOrWhiteSpace(session.Id) &&
                        !sessions.Any(s => s.Id == session.Id)) sessions.Add(session);
                if (!result.HasMore) break;
            }
            var ordered = sessions.OrderByDescending(s => s.UpdatedAt, StringComparer.Ordinal)
                .ThenByDescending(s => s.CreatedAt, StringComparer.Ordinal).ToList();
            var seenSessions = new HashSet<string>(StringComparer.Ordinal);
            var remaining = new List<StudioSessionSummary>();
            var hydrated = 0;
            foreach (var summary in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                if (!seenSessions.Add(summary.Id) || string.IsNullOrWhiteSpace(summary.Id)) continue;
                if (hydrated >= MaxEntries)
                {
                    remaining.Add(summary);
                    continue;
                }
                var alreadyBound = entries.Any(e => e.Owner == key && !e.Dropped &&
                    chatEntryLinks.TryGetValue(e, out var existing) &&
                    existing.SessionId.Length > 0 && existing.SessionId == summary.Id);
                if (alreadyBound) continue;

                var allTurns = new List<StudioTurn>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 1; page <= ChatMaxPages; page++)
                {
                    var result = await ChatStudio.GetTurnsAsync(summary.Id, page, 50, ct);
                    if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                    if (result?.Items is not { Count: > 0 }) break;
                    foreach (var turn in result.Items)
                        if (turn != null && !string.IsNullOrWhiteSpace(turn.Id) && ids.Add(turn.Id)) allTurns.Add(turn);
                    if (!result.HasMore) break;
                }
                if (allTurns.Count == 0) continue;
                allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                var entry = ChatHydrateEntry(summary, allTurns, key);
                if (entry == null) continue;
                entries.Add(entry);
                hydrated++;
            }
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            chatHistoryLoadedKey = key;
            taskSidebarPendingSessions.Clear();
            taskSidebarPendingSessions.AddRange(remaining);
            taskSidebarPendingOwner = key;
            TaskSidebarPopulateFilters();
            TaskSidebarUpdateLoadMoreUi();
            Render();
            if (Selected == null && History.HasItems) History.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ServiceError) { }
        catch (Exception) { }
        finally
        {
            if (version == chatHistoryLoadVersion) chatHistoryLoading = false;
        }
    }

    private Entry? ChatHydrateEntry(StudioSessionSummary summary, List<StudioTurn> turns, string owner)
    {
        var modelTurns = turns.Where(t => t.UserMessage != null && !string.IsNullOrWhiteSpace(t.UserMessage.Content))
            .ToList();
        if (modelTurns.Count == 0) return null;
        var first = modelTurns[0];
        var prompt = first.UserMessage!.Content;
        var anchor = ChatModeFor(first.Action?.Trim(), owner);
        var labels = turns.Where(t => !string.IsNullOrWhiteSpace(t.Id)).GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => ChatSavedActionLabel(g.First().Action?.Trim(), owner,
                g.First().ActionLabel), StringComparer.Ordinal);
        var epoch = chatHistoryEpoch;
        var entry = new Entry(anchor, prompt, owner, first.Action?.Trim(), ChatSavedActionLabel(first.Action?.Trim(), owner,
            first.ActionLabel)) { Local = false, AutoDelegate = false };
        entry.SetSidebarMeta(summary.Subject, summary.Stage, summary.Topic);
        if (!string.IsNullOrWhiteSpace(summary.Title)) entry.Rename(summary.Title);
        var captionTime = ChatSavedTime(summary.UpdatedAt);
        if (captionTime.Length == 0) captionTime = ChatSavedTime(first.CreatedAt);
        if (captionTime.Length > 0) entry.Caption = $"{ChatSavedActionLabel(first.Action?.Trim(), owner, first.ActionLabel)} · {captionTime}";
        var link = ChatLinkFor(entry);
        link.SessionId = summary.Id;
        link.StudioBacked = true;
        link.Epoch = epoch;
        link.Summary = summary;

        ChatMessage? lastAnswer = null;
        StudioTurn? lastServerTurn = null;
        var quizAnswers = new List<ChatMessage>();
        foreach (var turn in modelTurns)
        {
            var userText = turn.UserMessage?.Content ?? "";
            var action = turn.Action?.Trim() ?? "";
            var actionLabel = ChatSavedActionLabel(action, owner, turn.ActionLabel);
            var follow = turn.IsFollowUp || !string.IsNullOrWhiteSpace(turn.TargetTurnId);
            var targetId = turn.TargetTurnId?.Trim() ?? "";
            var targetLabel = targetId.Length > 0 && labels.TryGetValue(targetId, out var found) ? found : "历史结果";
            var user = new ChatMessage("user", userText, "normal",
                ChatSavedAttachments(turn.UserMessage?.Attachments))
            {
                TurnId = turn.Id, ActionCode = action, ActionLabel = actionLabel,
                FollowMark = follow ? "定向追问" : "", ReplyToTurnId = targetId,
                ReplyToActionLabel = follow ? targetLabel : "", SourcePrompt = userText,
                Quote = turn.UserMessage?.Quote ?? turn.Quote ?? ""
            };
            var createdTime = ChatSavedTime(turn.UserMessage?.CreatedAt);
            if (createdTime.Length == 0) createdTime = ChatSavedTime(turn.CreatedAt);
            user.MarkSaved(createdTime);
            entry.Messages.Add(user);

            var assistantText = turn.AssistantMessage?.Content ?? "";
            var completed = turn.State == "completed" && !string.IsNullOrWhiteSpace(assistantText);
            var answer = new ChatMessage("assistant", completed ? assistantText : "",
                completed ? "normal" : "error")
            {
                TurnId = turn.Id, ActionCode = action, ActionLabel = actionLabel,
                FollowMark = follow ? "定向追问" : "", ReplyToTurnId = targetId,
                ReplyToActionLabel = follow ? targetLabel : "", SourcePrompt = userText,
                JobId = turn.Id
            };
            if (!completed)
            {
                answer.Failed = true;
                user.Failed = true;
                answer.Text = turn.State switch
                {
                    "cancelled" => "已取消生成。",
                    "failed" or "skipped" => string.IsNullOrWhiteSpace(turn.Error) ? "生成失败，请重试。" : turn.Error!,
                    _ => "此回复在重新打开时仍未完成；可待原任务结束后重新打开查看。"
                };
            }
            var answeredTime = ChatSavedTime(turn.CompletedAt);
            if (answeredTime.Length == 0) answeredTime = ChatSavedTime(turn.AssistantMessage?.CreatedAt);
            if (answeredTime.Length == 0) answeredTime = createdTime;
            answer.MarkSaved(answeredTime);
            entry.Messages.Add(answer);
            if (completed && owner == "teacher" && action == "discussion" &&
                turn.AssistantMessage?.Subagent is { } restoredSubagent && !string.IsNullOrWhiteSpace(restoredSubagent.Kind))
                RestoreSubagentCard(answer, restoredSubagent, summary.Id);
            if (completed && action is "practice" or "exercise" && answer.CanFollowUp)
                quizAnswers.Add(answer);
            lastAnswer = answer;
            lastServerTurn = turn;
        }
        if (lastAnswer == null || lastServerTurn == null) return null;
        var terminal = lastServerTurn.State == "completed" && lastAnswer.State == "normal" && !lastAnswer.Failed
            ? "completed" : lastServerTurn.State == "cancelled" ? "cancelled" : "failed";
        entry.RestoreInfo(lastServerTurn.Id, terminal, lastAnswer.State == "normal" && !lastAnswer.Failed
            ? lastAnswer.Text : "", lastServerTurn.AssistantMessage?.Suggestion);
        var suggestion = SuggestionText.Normalize(lastServerTurn.AssistantMessage?.Suggestion) ?? "";
        if (suggestion.Length > 0) entry.SetSuggestion(suggestion, lastServerTurn.Id);
        // Every restored practice/exercise result keeps its own local delivery; a later
        // discussion turn must not hide the document panel of an earlier quiz answer.
        foreach (var quizAnswer in quizAnswers) EnsureChatDelivery(entry, quizAnswer);
        entry.RefreshSidebarActions();
        return entry;
    }

    private async Task<bool> ChatDeleteRemoteAsync(Entry entry, bool quiet = false)
    {
        if (!AccountCurrent || entry.Owner != activeAccount) return false;
        var ct = lifetime.Token;
        if (entry.Active && !string.IsNullOrWhiteSpace(entry.Info.Id) && ChatActiveRoute(entry) is { UsesStudioJob: true })
        {
            try { await ChatCancelJobAsync(entry, entry.Info.Id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
            catch (Exception) { }
        }
        if (!AccountCurrent || entry.Owner != activeAccount) return false;
        if (!chatEntryLinks.TryGetValue(entry, out var link)) return true;
        if (string.IsNullOrWhiteSpace(link.SessionId))
        {
            // A deleted entry may still have an import/create in flight. Never let that response
            // bind a new server session back into the removed local conversation.
            link.Deleted = true;
            return true;
        }
        var id = link.SessionId;
        try
        {
            await ChatStudio.DeleteSessionAsync(id, ct);
            link.SessionId = "";
            link.Deleted = true;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (AccountCurrent && !quiet) MessageBox.Show(this, "未能删除这段对话：" + ex.Message, "FinEdu",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool ChatDeleteAlreadyCancelledStudio(Entry entry) =>
        ChatActiveRoute(entry) is { UsesStudioJob: true } &&
        chatEntryLinks.TryGetValue(entry, out var link) && link.Deleted;

    private async Task<bool> ChatRenameRemoteAsync(Entry entry, string title)
    {
        if (!chatEntryLinks.TryGetValue(entry, out var link) || string.IsNullOrWhiteSpace(link.SessionId)) return true;
        try
        {
            await ChatStudio.PatchSessionAsync(link.SessionId,
                new Dictionary<string, object?> { ["title"] = title.Trim() }, lifetime.Token);
            NotifySessionCatalogChanged();
            return true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (AccountCurrent) MessageBox.Show(this, "未能重命名这段对话：" + ex.Message, "FinEdu",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }
}
