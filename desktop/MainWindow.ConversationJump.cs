using System.Net.Http;

namespace FinEduApp;

public partial class MainWindow
{
    private sealed record ConversationJump(Entry? Entry, ChatMessage? Answer, string Error);

    /// <summary>
    /// Resolve an exact session/turn from any entry point without creating a turn or falling back
    /// to a same-titled conversation. Older hydrated history is fetched on demand.
    /// </summary>
    private async Task<ConversationJump> ResolveConversationJumpAsync(string sessionId, string turnId)
    {
        if (!AccountCurrent || service.Offline || string.IsNullOrWhiteSpace(sessionId))
            return new ConversationJump(null, null, "当前无法读取原会话；书签或摘录仍保留，请稍后重试。");
        var key = activeAccount!;
        var epoch = chatHistoryEpoch;
        var ct = lifetime.Token;
        try
        {
            if (chatHistoryLoadedKey != key) await ChatEnsureHistoryLoadedAsync();
            for (var i = 0; i < 200 && (chatHistoryLoading || taskSidebarLoadingMore); i++)
            {
                await Task.Delay(50, ct);
                if (!AccountCurrent || key != activeAccount || epoch != chatHistoryEpoch) return CancelledJump();
            }
            if (!AccountCurrent || key != activeAccount || epoch != chatHistoryEpoch) return CancelledJump();
            Entry? entry = entries.FirstOrDefault(x => x.Owner == key && !x.Dropped &&
                chatEntryLinks.TryGetValue(x, out var link) && link.SessionId == sessionId);
            if (entry == null)
            {
                var detail = await ChatStudio.GetSessionAsync(sessionId, ct);
                if (!AccountCurrent || key != activeAccount || epoch != chatHistoryEpoch) return CancelledJump();
                entry = entries.FirstOrDefault(x => x.Owner == key && !x.Dropped &&
                    chatEntryLinks.TryGetValue(x, out var existing) && existing.SessionId == sessionId);
                if (entry == null)
                {
                    if (detail?.Session is not { } summary || string.IsNullOrWhiteSpace(summary.Id))
                        return new ConversationJump(null, null, "未能读取原会话；请稍后重试，不会打开其他会话。");
                    var allTurns = new List<StudioTurn>();
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    for (var page = 1; page <= ChatMaxPages; page++)
                    {
                        var turns = await ChatStudio.GetTurnsAsync(sessionId, page, 50, ct);
                        if (!AccountCurrent || key != activeAccount || epoch != chatHistoryEpoch) return CancelledJump();
                        if (turns?.Items is not { Count: > 0 }) break;
                        foreach (var turn in turns.Items)
                            if (turn != null && !string.IsNullOrWhiteSpace(turn.Id) && ids.Add(turn.Id)) allTurns.Add(turn);
                        if (!turns.HasMore) break;
                    }
                    if (allTurns.Count == 0)
                        return new ConversationJump(null, null, "原会话中暂无可读取的轮次内容；未打开其他会话。");
                    allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                    entry = ChatHydrateEntry(summary, allTurns, key);
                    if (entry == null)
                        return new ConversationJump(null, null, "原会话内容无法恢复；未打开其他会话。");
                    taskSidebarPendingSessions.RemoveAll(x => x.Id == sessionId);
                    if (taskSidebarFailedSessions.Remove(sessionId)) taskSidebarLoadMoreNotice = "";
                    entries.Add(entry);
                    TaskSidebarPopulateFilters();
                    TaskSidebarUpdateLoadMoreUi();
                    Render();
                }
            }
            if (string.IsNullOrWhiteSpace(turnId)) return new ConversationJump(entry, null, "");
            var answer = entry.Messages.FirstOrDefault(m => m.Role == "assistant" && m.TurnId == turnId);
            return answer == null
                ? new ConversationJump(null, null, "原会话中未找到指定轮次的回答，未跳转到其他回答；书签或摘录仍保留。")
                : new ConversationJump(entry, answer, "");
        }
        catch (ServiceError ex) when (ex.StatusCode is 404 or 410)
        {
            return new ConversationJump(null, null, "原会话或指定轮次已不存在；书签或摘录仍保留，未打开其他会话。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ConversationJump(null, null, "操作已取消，未打开其他会话。");
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new ConversationJump(null, null, "暂时无法读取原会话，请稍后重试：" + UiFailureText(ex));
        }
    }

    private static ConversationJump CancelledJump() =>
        new(null, null, "登录状态或账号已变化，已取消定位，未打开其他会话。");
}
