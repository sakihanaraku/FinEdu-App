using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace FinEduApp;

// Phase 2B keeps the existing unified chat UI and uses Studio only as its persisted history
// and turn store. Entry is still one conversation; every turn keeps its own action and target.
public partial class MainWindow
{
    private sealed class Phase2EntryLink
    {
        public string SessionId = "";
        public bool StudioBacked;
        public bool Deleted;
        public int Epoch;
    }

    private sealed class Phase2TurnRoute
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

    private StudioApi? phase2StudioApi;
    private readonly ConditionalWeakTable<Entry, Phase2EntryLink> phase2EntryLinks = new();
    private readonly ConditionalWeakTable<ChatMessage, Phase2TurnRoute> phase2Turns = new();
    private int phase2HistoryEpoch;
    private int phase2HistoryLoadVersion;
    private string? phase2HistoryLoadedKey;
    private bool phase2HistoryLoading;
    private const int Phase2MaxPages = 1000;

    private StudioApi Phase2Studio => phase2StudioApi ??= new StudioApi(service);
    private static bool Phase2JobTerminal(string state) => state is "completed" or "failed" or "cancelled" or "skipped";

    private Phase2EntryLink Phase2LinkFor(Entry entry) => phase2EntryLinks.GetValue(entry,
        static _ => new Phase2EntryLink());

    private bool Phase2RouteIsCurrent(Phase2TurnRoute route) =>
        route.Epoch == phase2HistoryEpoch && AccountCurrent && !route.Entry.Dropped &&
        route.Entry.Owner == activeAccount;

    private void Phase2RequireCurrent(Phase2TurnRoute route, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !Phase2RouteIsCurrent(route))
            throw new OperationCanceledException(ct);
    }

    private Phase2TurnRoute? Phase2ActiveRoute(Entry entry) =>
        entry.Pending is { } pending && phase2Turns.TryGetValue(pending, out var route) ? route : null;

    private Phase2TurnRoute Phase2TurnStarted(Entry entry, ChatMessage user, ChatMessage answer,
        ChatMessage? target, List<StudioAttachmentRef> attachments, string[] attachmentIds, string model, string effort)
    {
        var link = Phase2LinkFor(entry);
        var route = new Phase2TurnRoute
        {
            Entry = entry, User = user, Answer = answer, Target = target, Epoch = phase2HistoryEpoch,
            UsesStudioJob = !service.Offline && !entry.AutoDelegate,
            SessionId = link.SessionId, Prompt = user.SourcePrompt, Action = user.ActionCode,
            Quote = user.Quote,
            Model = model, Effort = effort, TargetId = target?.TurnId ?? "",
            Attachments = attachments, AttachmentIds = attachmentIds
        };
        link.Epoch = route.Epoch;
        if (route.UsesStudioJob) link.StudioBacked = true;
        phase2Turns.Add(answer, route);
        return route;
    }

    private void Phase2TurnAccepted(Entry entry, ChatMessage answer, JobInfo job) { }

    private void Phase2TurnFinished(Entry entry, ChatMessage user, ChatMessage answer)
    {
        if (entry.Dropped || answer.State != "normal" || answer.Failed || answer.Text.Length == 0) return;
        if (!phase2Turns.TryGetValue(answer, out var route) || route.UsesStudioJob || route.Imported ||
            route.ImportTask != null) return;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        route.ImportTask = completion.Task;
        _ = Phase2ImportLegacyAsync(route, completion);
    }

    // The original offline/delegated path stays responsible for the model request; only its
    // completed turn is imported once, into the bound Studio session or a newly created one.
    private async Task Phase2ImportLegacyAsync(Phase2TurnRoute route, TaskCompletionSource<bool> completion)
    {
        var imported = false;
        try
        {
            if (!Phase2RouteIsCurrent(route) || route.Entry.Pending != null) return;
            var link = Phase2LinkFor(route.Entry);
            if (link.Deleted) return;
            var suggestion = SuggestionText.Normalize(route.Entry.Info.Suggestion);
            var ids = route.AttachmentIds.Length > 0 ? route.AttachmentIds : null;
            var refs = route.Attachments.Count > 0 ? route.Attachments : null;
            StudioTurnEnvelope? env;
            if (!string.IsNullOrWhiteSpace(link.SessionId) && !link.Deleted)
                env = await Phase2Studio.ImportTurnAsync(link.SessionId, route.Action, route.Prompt,
                    route.Answer.Text, suggestion, ids, refs, route.Quote, lifetime.Token);
            else
                env = await Phase2Studio.ImportAnyAsync(route.Action, route.Prompt, route.Answer.Text,
                    suggestion, refs, route.Quote, lifetime.Token);
            if (!Phase2RouteIsCurrent(route) || link.Deleted) return;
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
            if (ReferenceEquals(Selected, route.Entry)) UpdatePhase2FollowTargetUi();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { }
        finally { completion.TrySetResult(imported); }
    }

    /// <summary>The target must already have a real Studio turn id before it can be sent.</summary>
    private async Task<bool> Phase2WaitForTargetAsync(ChatMessage? target, CancellationToken ct)
    {
        if (target == null) return true;
        if (!phase2Turns.TryGetValue(target, out var route) || route.UsesStudioJob)
            return !string.IsNullOrWhiteSpace(target.TurnId);
        if (route.ImportTask != null)
        {
            try { await route.ImportTask.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        }
        return route.Imported && route.PendingTurnId.Length > 0 && target.TurnId == route.PendingTurnId;
    }

    private async Task<List<StudioContextItem>> Phase2ContextForAsync(Phase2TurnRoute route, CancellationToken ct)
    {
        var context = new List<StudioContextItem>();
        var api = Phase2Studio;
        if (!api.IsStudent || route.Action is not ("coach" or "practice")) return context;
        StudioContextItem? item = null;
        try
        {
            if (route.Action == "coach")
            {
                var archive = await api.StudyArchiveAsync(ct);
                var summary = Phase2SummarizeProfile(archive?.Profile, route.Prompt);
                if (summary.Length > 0)
                    item = new StudioContextItem { Kind = "profile", Label = "学习画像摘要", Excerpt = summary };
            }
            else
            {
                var memories = await api.MemoriesAsync(ct);
                item = Phase2MemoryContext(memories?.Entries, route.Prompt);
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

    private static readonly Regex Phase2ProfileMetaLine = new(
        @"^(上次更新|更新时间|生成时间|导出时间|数据来源|完整档案|原始档案|证据|依据)\s*[：:]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] Phase2ProfileKeywords =
    [
        "目标", "薄弱", "偏好", "掌握", "错", "计划", "卡", "困难", "注意", "习惯", "基础", "方法", "建议", "需要"
    ];

    // Bounded on-demand summaries identical in scope to StudioWindow: never the full archive.
    private static string Phase2SummarizeProfile(string? profile, string prompt)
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
            if (line.Length == 0 || line is "学习者画像" or "学习画像" || Phase2ProfileMetaLine.IsMatch(line)) continue;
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
        var terms = Phase2PromptTerms(prompt);
        var relevant = candidates.Where(line => terms.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)));
        var key = relevant.Concat(candidates.Where(line => Phase2ProfileKeywords.Any(line.Contains))).Distinct().ToList();
        return Compose(key.Count > 0 ? key : candidates, 900);
    }

    private static readonly Regex Phase2AsciiWord = new(@"[A-Za-z][A-Za-z0-9_+#.-]{1,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Phase2CjkRun = new(@"[\u4e00-\u9fff]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static List<string> Phase2PromptTerms(string? prompt)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = prompt ?? "";
        foreach (Match match in Phase2AsciiWord.Matches(text))
            if (match.Value.Length >= 2) terms.Add(match.Value);
        foreach (Match match in Phase2CjkRun.Matches(text))
        {
            var run = match.Value;
            for (var i = 0; i + 1 < run.Length && terms.Count < 80; i++) terms.Add(run.Substring(i, 2));
        }
        return terms.Take(80).ToList();
    }

    private static StudioContextItem? Phase2MemoryContext(IEnumerable<MemoryEntry>? source, string prompt)
    {
        var entries = (source ?? []).Where(e => e != null && !string.IsNullOrWhiteSpace(e.Content)).ToList();
        if (entries.Count == 0) return null;
        var terms = Phase2PromptTerms(prompt);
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
    private async Task<StudioTurn> Phase2BeginStudioTurnAsync(Phase2TurnRoute route, CancellationToken ct)
    {
        var link = Phase2LinkFor(route.Entry);
        Phase2RequireCurrent(route, ct);
        if (route.TargetId.Length > 0)
        {
            if (!await Phase2WaitForTargetAsync(route.Target, ct))
                throw new ServiceError("被追问的历史结果尚未成功保存，请稍后重试。");
            Phase2RequireCurrent(route, ct);
            if (route.Target != null && !string.IsNullOrWhiteSpace(route.Target.TurnId))
                route.TargetId = route.Target.TurnId;
        }
        var context = await Phase2ContextForAsync(route, ct);
        Phase2RequireCurrent(route, ct);
        if (link.Deleted) throw new OperationCanceledException(ct);
        var sessionId = !string.IsNullOrWhiteSpace(link.SessionId) ? link.SessionId : route.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var created = await Phase2Studio.CreateSessionAsync(null, null, null, null, ct);
            if (created?.Session is not { } session || string.IsNullOrWhiteSpace(session.Id))
                throw new ServiceError("服务端未返回有效会话，请稍后重试。");
            Phase2RequireCurrent(route, ct);
            if (link.Deleted) throw new OperationCanceledException(ct);
            sessionId = session.Id;
            link.SessionId = sessionId;
            link.StudioBacked = true;
            route.SessionId = sessionId;
            FinalApplySessionSummary(route.Entry, session);
        }
        var env = await Phase2Studio.BeginTurnAsync(sessionId, route.Action, route.Prompt,
            route.Quote.Length > 0 ? route.Quote : null,
            context.Count > 0 ? context : null, followUp: route.TargetId.Length > 0,
            targetTurnId: route.TargetId.Length > 0 ? route.TargetId : null,
            attachmentIds: route.AttachmentIds.Length > 0 ? route.AttachmentIds : null, ct: ct);
        if (env?.Turn is not { } turn || string.IsNullOrWhiteSpace(turn.Id))
            throw new ServiceError("服务端未返回有效轮次，请稍后重试。");
        Phase2RequireCurrent(route, ct);
        if (link.Deleted) throw new OperationCanceledException(ct);
        FinalApplySessionSummary(route.Entry, env?.Session);
        var boundSession = string.IsNullOrWhiteSpace(turn.SessionId) ? sessionId : turn.SessionId;
        link.SessionId = boundSession;
        route.SessionId = boundSession;
        route.PendingTurnId = turn.Id;
        route.User.TurnId = turn.Id;
        route.Answer.TurnId = turn.Id;
        return turn;
    }

    private async Task<JobInfo> Phase2SubmitStudioJobAsync(Phase2TurnRoute route, StudioTurn turn, CancellationToken ct)
    {
        Phase2RequireCurrent(route, ct);
        var job = await Phase2Studio.SubmitStudioJobAsync(turn, route.Model, route.Effort,
            route.AttachmentIds.Length > 0 ? route.AttachmentIds : null, ct);
        if (job == null || string.IsNullOrWhiteSpace(job.Id))
            throw new ServiceError("服务端未返回有效任务，请稍后重试。");
        Phase2RequireCurrent(route, ct);
        return job;
    }

    private async Task<JobInfo> Phase2PollStudioJobAsync(Phase2TurnRoute route, string jobId, CancellationToken ct)
    {
        var job = await Phase2Studio.PollJobAsync(jobId, ct);
        Phase2RequireCurrent(route, ct);
        return job;
    }

    private async Task<JobInfo> Phase2CancelJobAsync(Entry entry, string jobId, CancellationToken ct)
    {
        var route = Phase2ActiveRoute(entry);
        if (route is not { UsesStudioJob: true }) return await service.Cancel(jobId, ct);
        var result = await Phase2Studio.CancelJobAsync(jobId, ct);
        if (result.State is "completed" or "cancelled" or "failed" or "skipped")
            result = await Phase2ReconcileStudioTerminalAsync(route, result, ct);
        return result;
    }

    // Never overwrite a turn that already reached a server terminal state. On local failures the
    // caller explicitly marks a pending turn failed/cancelled once; successful jobs are reconciled
    // from the saved Studio turn before the unified timeline is finalized.
    private async Task<JobInfo> Phase2ReconcileStudioTerminalAsync(Phase2TurnRoute route, JobInfo job, CancellationToken ct)
    {
        if (!Phase2JobTerminal(job.State)) return job;
        route.Finalized = true;
        if (job.State == "completed")
        {
            var saveFailed = job.Studio is { Saved: false };
            StudioTurn? saved = null;
            StudioSessionSummary? refreshedSession = null;
            try
            {
                var env = await Phase2Studio.GetTurnAsync(route.PendingTurnId, ct);
                Phase2RequireCurrent(route, ct);
                saved = env?.Turn;
                refreshedSession = env?.Session;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ServiceError) { }
            catch (Exception) { }
            if (refreshedSession != null && AccountCurrent && route.Epoch == phase2HistoryEpoch &&
                route.Entry.Owner == activeAccount && !route.Entry.Dropped)
                FinalApplySessionSummary(route.Entry, refreshedSession);
            if (saved != null)
            {
                if (saved.State == "completed" && saved.AssistantMessage is { } stored &&
                    !string.IsNullOrWhiteSpace(stored.Content))
                    return job with { Answer = stored.Content, Suggestion = stored.Suggestion ?? job.Suggestion, Error = "" };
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

    private async Task Phase2AbortStudioTurnAsync(Phase2TurnRoute? route, string state, string error)
    {
        if (route is not { UsesStudioJob: true, Finalized: false } || string.IsNullOrWhiteSpace(route.PendingTurnId)) return;
        if (!AccountCurrent || route.Epoch != phase2HistoryEpoch || route.Entry.Owner != activeAccount) return;
        route.Finalized = true;
        try
        {
            await Phase2Studio.FailTurnAsync(route.PendingTurnId,
                string.IsNullOrWhiteSpace(error) ? "生成失败，请稍后重试。" : error,
                state == "cancelled" ? "cancelled" : "failed", CancellationToken.None);
        }
        catch (Exception) { }
    }

    private void ResetPhase2HistoryView()
    {
        phase2HistoryEpoch++;
        phase2HistoryLoadVersion++;
        FinalResetSidebar();
        foreach (var entry in entries) entry.Dropped = true;
        entries.Clear();
        History.SelectedItem = null;
        phase2HistoryLoadedKey = null;
        phase2HistoryLoading = false;
    }

    private static Mode Phase2ModeFor(string? action, string owner)
    {
        var known = Options.FirstOrDefault(m => m.ActionCode(owner) == action || m.Code == action);
        if (known != null) return known;
        return owner == "student" ? Options.First(m => m.Code == "coach") : Options.First(m => m.Code == "tutor");
    }

    private static string Phase2SavedActionLabel(string? action, string owner, string? serverLabel = null)
    {
        action = action?.Trim();
        serverLabel = serverLabel?.Trim();
        var mode = Options.FirstOrDefault(m => m.ActionCode(owner) == action || m.Code == action);
        if (mode != null) return mode.ActionLabel(owner);
        // 旧版教师对话使用「教学顾问」旧称；当前产品统一称「备课讨论」。
        if (owner == "teacher" && (serverLabel == "教学顾问" || action is "advisor" or "teaching" or "teaching_advisor")) return "备课讨论";
        return !string.IsNullOrWhiteSpace(serverLabel) ? serverLabel! : action ?? "";
    }

    private static string Phase2SavedTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
            ? when.ToLocalTime().ToString("HH:mm") : "";
    }

    private static string Phase2SavedSize(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";

    private static string Phase2SavedAttachments(List<StudioAttachmentRef>? attachments)
    {
        if (attachments is not { Count: > 0 }) return "";
        return string.Join("，", attachments.Where(a => a != null).Select(a =>
            $"{a.Name}（{StudioAttachmentInfo.KindLabel(a.Kind)} · {Phase2SavedSize(a.Size)}）"));
    }

    // History is read from Studio's existing paginated endpoints, never from local user data.
    // All existing items are detached first so an in-flight poll can never mutate a reloaded Entry.
    private async Task Phase2EnsureHistoryLoadedAsync()
    {
        if (!AccountCurrent || activeAccount is not ("student" or "teacher") || service.Offline) return;
        var key = activeAccount;
        if (phase2HistoryLoadedKey == key || phase2HistoryLoading) return;
        phase2HistoryLoading = true;
        var epoch = phase2HistoryEpoch;
        var version = ++phase2HistoryLoadVersion;
        var ct = lifetime.Token;
        finalPendingSessions.Clear();
        finalPendingOwner = "";
        FinalUpdateLoadMoreUi();
        try
        {
            var sessions = new List<StudioSessionSummary>();
            for (var page = 1; page <= Phase2MaxPages; page++)
            {
                var result = await Phase2Studio.ListSessionsAsync(page, 50, null, ct);
                if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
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
                if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
                if (!seenSessions.Add(summary.Id) || string.IsNullOrWhiteSpace(summary.Id)) continue;
                if (hydrated >= MaxEntries)
                {
                    remaining.Add(summary);
                    continue;
                }
                var alreadyBound = entries.Any(e => e.Owner == key && !e.Dropped &&
                    phase2EntryLinks.TryGetValue(e, out var existing) &&
                    existing.SessionId.Length > 0 && existing.SessionId == summary.Id);
                if (alreadyBound) continue;

                var allTurns = new List<StudioTurn>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 1; page <= Phase2MaxPages; page++)
                {
                    var result = await Phase2Studio.GetTurnsAsync(summary.Id, page, 50, ct);
                    if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
                    if (result?.Items is not { Count: > 0 }) break;
                    foreach (var turn in result.Items)
                        if (turn != null && !string.IsNullOrWhiteSpace(turn.Id) && ids.Add(turn.Id)) allTurns.Add(turn);
                    if (!result.HasMore) break;
                }
                if (allTurns.Count == 0) continue;
                allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                var entry = Phase2HydrateEntry(summary, allTurns, key);
                if (entry == null) continue;
                entries.Add(entry);
                hydrated++;
            }
            if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
            phase2HistoryLoadedKey = key;
            finalPendingSessions.Clear();
            finalPendingSessions.AddRange(remaining);
            finalPendingOwner = key;
            FinalPopulateFilters();
            FinalUpdateLoadMoreUi();
            Render();
            if (History.SelectedItem == null && entries.Count > 0) History.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ServiceError) { }
        catch (Exception) { }
        finally
        {
            if (version == phase2HistoryLoadVersion) phase2HistoryLoading = false;
        }
    }

    private Entry? Phase2HydrateEntry(StudioSessionSummary summary, List<StudioTurn> turns, string owner)
    {
        var modelTurns = turns.Where(t => t.UserMessage != null && !string.IsNullOrWhiteSpace(t.UserMessage.Content))
            .ToList();
        if (modelTurns.Count == 0) return null;
        var first = modelTurns[0];
        var prompt = first.UserMessage!.Content;
        var anchor = Phase2ModeFor(first.Action?.Trim(), owner);
        var labels = turns.Where(t => !string.IsNullOrWhiteSpace(t.Id)).GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => Phase2SavedActionLabel(g.First().Action?.Trim(), owner,
                g.First().ActionLabel), StringComparer.Ordinal);
        var epoch = phase2HistoryEpoch;
        var entry = new Entry(anchor, prompt, owner, first.Action?.Trim(), Phase2SavedActionLabel(first.Action?.Trim(), owner,
            first.ActionLabel)) { Local = false, AutoDelegate = false };
        entry.SetSidebarMeta(summary.Subject, summary.Stage, summary.Topic);
        if (!string.IsNullOrWhiteSpace(summary.Title)) entry.Rename(summary.Title);
        var captionTime = Phase2SavedTime(summary.UpdatedAt);
        if (captionTime.Length == 0) captionTime = Phase2SavedTime(first.CreatedAt);
        if (captionTime.Length > 0) entry.Caption = $"{Phase2SavedActionLabel(first.Action?.Trim(), owner, first.ActionLabel)} · {captionTime}";
        var link = Phase2LinkFor(entry);
        link.SessionId = summary.Id;
        link.StudioBacked = true;
        link.Epoch = epoch;

        ChatMessage? lastAnswer = null;
        StudioTurn? lastServerTurn = null;
        var quizAnswers = new List<ChatMessage>();
        foreach (var turn in modelTurns)
        {
            var userText = turn.UserMessage?.Content ?? "";
            var action = turn.Action?.Trim() ?? "";
            var actionLabel = Phase2SavedActionLabel(action, owner, turn.ActionLabel);
            var follow = turn.IsFollowUp || !string.IsNullOrWhiteSpace(turn.TargetTurnId);
            var targetId = turn.TargetTurnId?.Trim() ?? "";
            var targetLabel = targetId.Length > 0 && labels.TryGetValue(targetId, out var found) ? found : "历史结果";
            var user = new ChatMessage("user", userText, "normal",
                Phase2SavedAttachments(turn.UserMessage?.Attachments))
            {
                TurnId = turn.Id, ActionCode = action, ActionLabel = actionLabel,
                FollowMark = follow ? "定向追问" : "", ReplyToTurnId = targetId,
                ReplyToActionLabel = follow ? targetLabel : "", SourcePrompt = userText,
                Quote = turn.UserMessage?.Quote ?? turn.Quote ?? ""
            };
            var createdTime = Phase2SavedTime(turn.UserMessage?.CreatedAt);
            if (createdTime.Length == 0) createdTime = Phase2SavedTime(turn.CreatedAt);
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
            var answeredTime = Phase2SavedTime(turn.CompletedAt);
            if (answeredTime.Length == 0) answeredTime = Phase2SavedTime(turn.AssistantMessage?.CreatedAt);
            if (answeredTime.Length == 0) answeredTime = createdTime;
            answer.MarkSaved(answeredTime);
            entry.Messages.Add(answer);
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
        foreach (var quizAnswer in quizAnswers) EnsurePhase2Delivery(entry, quizAnswer);
        entry.RefreshSidebarActions();
        return entry;
    }

    private async Task<bool> Phase2DeleteRemoteAsync(Entry entry)
    {
        if (!AccountCurrent || entry.Owner != activeAccount) return false;
        var ct = lifetime.Token;
        if (entry.Active && !string.IsNullOrWhiteSpace(entry.Info.Id) && Phase2ActiveRoute(entry) is { UsesStudioJob: true })
        {
            try { await Phase2CancelJobAsync(entry, entry.Info.Id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
            catch (Exception) { }
        }
        if (!AccountCurrent || entry.Owner != activeAccount) return false;
        if (!phase2EntryLinks.TryGetValue(entry, out var link)) return true;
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
            await Phase2Studio.DeleteSessionAsync(id, ct);
            link.SessionId = "";
            link.Deleted = true;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (AccountCurrent) MessageBox.Show(this, "未能删除这段对话：" + ex.Message, "FinEdu",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool Phase2DeleteAlreadyCancelledStudio(Entry entry) =>
        Phase2ActiveRoute(entry) is { UsesStudioJob: true } &&
        phase2EntryLinks.TryGetValue(entry, out var link) && link.Deleted;

    private async Task<bool> Phase2RenameRemoteAsync(Entry entry, string title)
    {
        if (!phase2EntryLinks.TryGetValue(entry, out var link) || string.IsNullOrWhiteSpace(link.SessionId)) return true;
        try
        {
            await Phase2Studio.PatchSessionAsync(link.SessionId,
                new Dictionary<string, object?> { ["title"] = title.Trim() }, lifetime.Token);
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
