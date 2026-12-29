using System.Net.Http;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>One row of the welcome-area “近期” list (4A): a bookmarked location and/or a recent conversation.</summary>
internal sealed class Round2RecentRow
{
    public string Id { get; init; } = "";
    public string TargetKind { get; init; } = "";
    public string TargetId { get; init; } = "";
    public string TurnId { get; init; } = "";
    public int QuestionNo { get; init; }
    public string Title { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Meta { get; init; } = "";
    public string StateMessage { get; init; } = "";
    public bool Bookmarked { get; init; }
    public bool Stale { get; init; }
    public bool Unverified { get; init; }
    public bool CanRetry { get; init; }
    public Visibility BadgeVisibility => Subject.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OpenVisibility => !Stale && !Unverified && (TargetKind == "conversation" || TargetKind == "practice") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveVisibility => Bookmarked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => Unverified && CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StateVisibility => StateMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

// 4A 原位接入：欢迎区「近期」（永久书签 + 最近会话，服务端合并去重）、逐条可关闭的首次引导，
// 以及回答操作栏的「书签」按钮。全部服务端数据来自 /round2/bookmarks/*；不新建任何独立页面或导航。
public partial class MainWindow
{
    private string? round2HomeOwner;
    private bool round2HomeLoaded;
    private int round2HomeSeq;
    private int round2AllBookmarksSeq;
    private int round2HomeBookmarkTotal;

    private static string R2Text(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static bool R2Flag(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int R2Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static string R2Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private static SolidColorBrush R2HomeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal static string R2LocalTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;
    }

    private static Round2RecentRow Round2RowFromJson(JsonElement it)
    {
        var id = R2Text(it, "id");
        var kind = R2Text(it, "targetKind");
        var targetId = R2Text(it, "targetId");
        var turnId = R2Text(it, "turnId");
        var bookmarked = R2Flag(it, "bookmarked");
        var alsoRecent = R2Flag(it, "alsoRecent");
        var state = R2Text(it, "state");
        var stale = R2Flag(it, "stale") || state == "stale";
        var unverified = state == "unverified";
        var updated = R2Text(it, "updatedAt");
        var when = R2LocalTime(updated);
        var position = R2Text(it, "positionLabel");
        var title = R2Text(it, "title");
        var subject = R2Text(it, "subject");
        var questionNo = R2Num(it, "questionNo");
        var canRestoreStale = R2Flag(it, "canRestoreFromTrash");
        var confirmedGone = kind == "practice" || canRestoreStale;
        var titleText = stale ? (confirmedGone ? "已失效的书签" : "无法定位的书签") : unverified
            ? (title.Length > 0 ? title : "暂时无法验证的书签（保留中）")
            : (title.Length > 0 ? title : "未命名会话");
        var metaParts = new List<string>();
        metaParts.Add(bookmarked ? "书签" : "最近会话");
        if (alsoRecent && bookmarked) metaParts.Add("最近也活跃");
        if (stale) metaParts.Add(kind == "practice" ? "原练习已删除" : canRestoreStale ? "原会话已删除" : "归属校验未通过");
        else if (unverified) metaParts.Add("暂时无法验证");
        else if (position.Length > 0) metaParts.Add(position);
        if (when.Length > 0) metaParts.Add("更新 " + when);
        var stateMessage = "";
        if (stale)
        {
            var msg = R2Text(it, "message");
            stateMessage = msg.Length > 0 ? msg : "暂无法定位到原回答，书签仍保留；可移除书签，或从回收站恢复后再试。";
        }
        else if (unverified)
        {
            var msg = R2Text(it, "message");
            stateMessage = msg.Length > 0 ? msg : "暂时无法验证这条书签，书签内容已保留，请稍后重试。";
        }
        return new Round2RecentRow
        {
            Id = id, TargetKind = kind, TargetId = targetId, TurnId = turnId, QuestionNo = questionNo,
            Title = titleText, Subject = subject, Meta = string.Join(" · ", metaParts), StateMessage = stateMessage,
            Bookmarked = bookmarked, Stale = stale, Unverified = unverified, CanRetry = R2Flag(it, "canRetry") || unverified,
        };
    }

    private void Round2HomeOnWelcome()
    {
        if (!AccountCurrent)
        {
            Round2HomeHide();
            return;
        }
        if (round2HomeLoaded && round2HomeOwner == activeAccount)
        {
            // 从会话返回欢迎区：重新显示上次已渲染的面板（离开时只是隐藏），不重复拉取。
            Round2GuidancePanel.Visibility = Round2GuidancePanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Round2RecentPanel.Visibility = Round2RecentList.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        _ = Round2HomeLoadAsync();
    }

    /// <summary>Session catalog mutations invalidate cached recent rows and reload a visible welcome area once.</summary>
    private void NotifySessionCatalogChanged()
    {
        var reload = AccountCurrent && TaskArea?.IsVisible == true && Selected == null && Empty?.Visibility == Visibility.Visible;
        Round2HomeInvalidate();
        if (reload && activeAccount != null && !service.Offline) _ = Round2HomeLoadAsync();
    }

    private void Round2HomeHide()
    {
        // Leaving the welcome area ends the expanded bookmarks view as well as any in-flight
        // "all bookmarks" response. Otherwise the old panel/button state resurrects on return.
        Interlocked.Increment(ref round2AllBookmarksSeq);
        Round2GuidancePanel.Visibility = Visibility.Collapsed;
        Round2RecentPanel.Visibility = Visibility.Collapsed;
        Round2AllBookmarksPanel.Visibility = Visibility.Collapsed;
        Round2AllBookmarksList.ItemsSource = null;
        Round2RecentList.Visibility = Visibility.Visible;
        Round2AllBookmarksButton.Visibility = round2HomeBookmarkTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
        Round2AllBookmarksButton.Content = round2HomeBookmarkTotal > 0
            ? $"查看全部书签（{round2HomeBookmarkTotal}）"
            : "查看全部书签";
    }

    private void Round2HomeInvalidate()
    {
        // Any overview request already in flight belongs to the previous catalog snapshot.
        Interlocked.Increment(ref round2HomeSeq);
        Interlocked.Increment(ref round2AllBookmarksSeq);
        round2HomeLoaded = false;
        round2HomeOwner = null;
        round2HomeBookmarkTotal = 0;
        Round2HomeHide();
        Round2RecentList.ItemsSource = null;
        if (Round2RecentList != null) Round2RecentList.Visibility = Visibility.Visible;
        if (Round2AllBookmarksPanel != null) Round2AllBookmarksPanel.Visibility = Visibility.Collapsed;
        if (Round2AllBookmarksList != null) Round2AllBookmarksList.ItemsSource = null;
        if (Round2AllBookmarksButton != null)
        {
            Round2AllBookmarksButton.Visibility = Visibility.Collapsed;
            Round2AllBookmarksButton.Content = "查看全部书签";
        }
        Round2GuidancePanel.Children.Clear();
        Round2RecentStatus.Text = "";
        Round2RecentStatus.Visibility = Visibility.Collapsed;
    }

    private async Task Round2HomeLoadAsync()
    {
        var owner = activeAccount;
        if (owner == null || service.Offline)
        {
            Round2HomeHide();
            return;
        }
        var seq = Interlocked.Increment(ref round2HomeSeq);
        try
        {
            var overview = await service.Round2Request(HttpMethod.Get, "round2/bookmarks/overview?limit=4", null, CancellationToken.None);
            var guidance = await service.Round2Request(HttpMethod.Get, "round2/bookmarks/guidance", null, CancellationToken.None);
            if (seq != round2HomeSeq || owner != activeAccount) return;
            round2HomeOwner = owner;
            round2HomeLoaded = true;
            Round2RenderHome(overview, guidance);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (seq != round2HomeSeq || owner != activeAccount) return;
            round2HomeOwner = null;
            round2HomeLoaded = false;
            Round2HomeHide();
        }
    }

    private void Round2RenderHome(JsonElement overview, JsonElement guidance)
    {
        // 首次引导：只显示尚未关闭的条目；全部关闭后面板收起，服务端记住，不再重复出现。
        Round2GuidancePanel.Children.Clear();
        if (guidance.ValueKind == JsonValueKind.Object && guidance.TryGetProperty("hints", out var hints) && hints.ValueKind == JsonValueKind.Array)
        {
            foreach (var hint in hints.EnumerateArray())
            {
                if (R2Flag(hint, "dismissed")) continue;
                var key = R2Text(hint, "key");
                if (key.Length == 0) continue;
                Round2GuidancePanel.Children.Add(Round2GuidanceCard(key, R2Text(hint, "title"), R2Text(hint, "body")));
            }
        }
        Round2GuidancePanel.Visibility = Round2GuidancePanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 近期：书签在前，最近会话在后（同目标已由服务端去重）；失效书签只显示提示，不显示正文。
        Round2RecentStatus.Text = "";
        Round2RecentStatus.Visibility = Visibility.Collapsed;
        var rows = new List<Round2RecentRow>();
        if (overview.ValueKind == JsonValueKind.Object && overview.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in items.EnumerateArray()) rows.Add(Round2RowFromJson(it));
        }
        var total = R2Num(overview, "total");
        var bookmarkTotal = rows.Count(x => x.Bookmarked);
        if (overview.ValueKind == JsonValueKind.Object && overview.TryGetProperty("counts", out var counts) &&
            counts.ValueKind == JsonValueKind.Object) bookmarkTotal = Math.Max(bookmarkTotal, R2Num(counts, "bookmarks"));
        round2HomeBookmarkTotal = bookmarkTotal;
        Round2AllBookmarksButton.Visibility = bookmarkTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
        Round2AllBookmarksButton.Content = bookmarkTotal > 0 ? $"查看全部书签（{bookmarkTotal}）" : "查看全部书签";
        Round2AllBookmarksPanel.Visibility = Visibility.Collapsed;
        Round2RecentList.Visibility = Visibility.Visible;
        var hiddenBookmarks = Math.Max(0, bookmarkTotal - rows.Count(x => x.Bookmarked));
        Round2RecentNote.Text = $"共 {Math.Max(total, rows.Count)} 条 · 今日计划续做与复测草稿在「今日学习」里，这里只放最近会话与永久书签。" +
            (hiddenBookmarks > 0 ? $" 还有 {hiddenBookmarks} 条永久书签未在首页显示，可点「查看全部书签」。" : "");
        Round2RecentList.ItemsSource = rows;
        Round2RecentPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Round2AllBookmarksClick(object sender, RoutedEventArgs e)
    {
        if (Round2AllBookmarksPanel.Visibility == Visibility.Visible)
        {
            Round2AllBookmarksPanel.Visibility = Visibility.Collapsed;
            Round2RecentList.Visibility = Visibility.Visible;
            Round2AllBookmarksButton.Content = $"查看全部书签（{round2HomeBookmarkTotal}）";
            return;
        }
        await Round2LoadAllBookmarksAsync();
    }

    private async Task Round2LoadAllBookmarksAsync()
    {
        var owner = activeAccount;
        if (owner == null || service.Offline) return;
        var seq = Interlocked.Increment(ref round2AllBookmarksSeq);
        try
        {
            var data = await service.Round2Request(HttpMethod.Get, "round2/bookmarks", null, CancellationToken.None);
            if (seq != round2AllBookmarksSeq || owner != activeAccount) return;
            var rows = new List<Round2RecentRow>();
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var it in items.EnumerateArray()) rows.Add(Round2RowFromJson(it));
            Round2AllBookmarksList.ItemsSource = rows;
            Round2AllBookmarksEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Round2AllBookmarksPanel.Visibility = Visibility.Visible;
            Round2RecentList.Visibility = Visibility.Collapsed;
            Round2AllBookmarksButton.Visibility = Visibility.Visible;
            Round2AllBookmarksButton.Content = "返回近期";
            Round2RecentStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException or TaskCanceledException)
        {
            if (seq != round2AllBookmarksSeq || owner != activeAccount) return;
            Round2RecentStatus.Text = "读取全部永久书签失败，近期会话仍保留，请稍后重试：" + UiFailureText(ex);
            Round2RecentStatus.Visibility = Visibility.Visible;
        }
    }

    private async void Round2RetryBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Round2RecentRow row } || !row.CanRetry) return;
        var reopenAll = Round2AllBookmarksPanel.Visibility == Visibility.Visible;
        Round2HomeInvalidate();
        await Round2HomeLoadAsync();
        if (reopenAll && activeAccount != null && Round2RecentPanel.Visibility == Visibility.Visible)
            await Round2LoadAllBookmarksAsync();
    }

    private Border Round2GuidanceCard(string key, string title, string body)
    {
        var stack = new StackPanel();
        var head = new DockPanel { LastChildFill = true };
        var know = new Button
        {
            Content = "知道了",
            Tag = key,
            Style = (Style)FindResource("GhostCompact"),
            FontSize = 11,
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = "关闭这条提示，之后不再出现",
        };
        know.Click += Round2GuidanceDismissClick;
        AutomationProperties.SetAutomationId(know, "Round2GuidanceDismiss_" + key);
        AutomationProperties.SetName(know, "关闭提示：" + title);
        DockPanel.SetDock(know, Dock.Right);
        head.Children.Add(know);
        head.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(head);
        if (body.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = body,
                FontSize = 11.5,
                Foreground = (Brush)FindResource("Muted"),
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return new Border
        {
            Background = R2HomeBrush(255, 248, 232),
            BorderBrush = R2HomeBrush(232, 180, 76),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Child = stack,
        };
    }

    private async void Round2GuidanceDismissClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || key.Length == 0) return;
        var owner = activeAccount;
        if (owner == null) return;
        var reopenAll = Round2AllBookmarksPanel.Visibility == Visibility.Visible;
        try
        {
            await service.Round2Request(HttpMethod.Post, "round2/bookmarks/guidance/" + Uri.EscapeDataString(key) + "/dismiss",
                new Dictionary<string, object?>(), CancellationToken.None);
            if (owner != activeAccount) return;
            Round2HomeInvalidate();
            await Round2HomeLoadAsync();
            if (reopenAll && owner == activeAccount) await Round2LoadAllBookmarksAsync();
        }
        catch (Exception ex)
        {
            Round2RecentStatus.Text = "关闭提示失败：" + ex.Message;
            Round2RecentStatus.Visibility = Visibility.Visible;
        }
    }

    private async void Round2RecentRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Round2RecentRow row } || !row.Bookmarked || row.Id.Length == 0) return;
        var owner = activeAccount;
        if (owner == null) return;
        var reopenAll = Round2AllBookmarksPanel.Visibility == Visibility.Visible;
        try
        {
            await service.Round2Request(HttpMethod.Delete, "round2/bookmarks/" + Uri.EscapeDataString(row.Id), null, CancellationToken.None);
            if (owner != activeAccount) return;
            Round2HomeInvalidate();
            await Round2HomeLoadAsync();
            if (reopenAll && owner == activeAccount) await Round2LoadAllBookmarksAsync();
        }
        catch (Exception ex)
        {
            Round2RecentStatus.Text = "移除书签失败：" + ex.Message;
            Round2RecentStatus.Visibility = Visibility.Visible;
        }
    }

    private async void Round2RecentClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Round2RecentRow row }) return;
        if (row.Stale || row.Unverified) return;
        if (row.TargetKind == "practice")
        {
            OpenPracticeBookmark(row);
            return;
        }
        if (row.TargetKind != "conversation") return;
        var jump = await ResolveConversationJumpAsync(row.TargetId, row.TurnId);
        if (jump.Entry is not { } entry)
        {
            Round2RecentStatus.Text = jump.Error.Length > 0 ? jump.Error : "未能打开原会话，请稍后重试。";
            Round2RecentStatus.Visibility = Visibility.Visible;
            return;
        }
        if (!TaskSidebarSelectEntry(entry, clearFiltersIfHidden: true))
        {
            Round2RecentStatus.Text = "无法在侧栏中打开原会话；书签仍保留，请稍后重试。";
            Round2RecentStatus.Visibility = Visibility.Visible;
            return;
        }
        Round2RecentStatus.Visibility = Visibility.Collapsed;
        if (jump.Answer is { } message)
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(Selected, entry) && entry.Messages.Contains(message))
                    TaskSidebarRevealMessage(entry, message);
            }), DispatcherPriority.Loaded);
    }

    /// <summary>4A: open a practice-question bookmark straight at the original record and question.</summary>
    private void OpenPracticeBookmark(Round2RecentRow row)
    {
        if (service.Offline || !ActiveStudent || !AccountCurrent)
        {
            Round2RecentStatus.Text = "当前不在学生账号或本地服务暂不可用，无法打开原练习。";
            Round2RecentStatus.Visibility = Visibility.Visible;
            return;
        }
        ClosePermissions();
        CloseUsagePopup();
        DismissSelection();
        Sharing.Close();
        Trash.Close();
        Archive.Close();
        CoachHome.Close();
        Textbook.Close();
        TeachingDesk.Close();
        ExerciseGenerator.Close();
        ReviewGenerator.Close();
        NotebookLeave();
        var opened = false;
        try
        {
            opened = PracticeLoop.OpenAt(service, lifetime.Token, row.TargetId, row.QuestionNo, selectedModel?.Id, selectedEffort);
        }
        catch (Exception ex)
        {
            Round2RecentStatus.Text = "打开原练习失败：" + ex.Message;
            Round2RecentStatus.Visibility = Visibility.Visible;
            return;
        }
        if (!opened)
        {
            Round2RecentStatus.Text = "未找到原练习记录；这条书签已失效，不再显示原题内容。";
            Round2RecentStatus.Visibility = Visibility.Visible;
            _ = MarkPracticeBookmarkStaleAsync(row);
            return;
        }
        // 把顶部模式同步成「练习生成」（与从练习页返回时切回学习教练的做法一致），
        // 这样用户点「学习教练」就能回到会话视图，而不是停留在旧的高亮上。
        if (QuizMode.IsChecked != true)
        {
            syncingTeachingStage = true;
            try { QuizMode.IsChecked = true; }
            finally { syncingTeachingStage = false; }
            mode = Options.First(o => o.Code == "quiz");
            UpdateComposer();
            RefreshWorkflow();
            RefreshInput();
        }
        EnterPage(PracticeLoop);
    }

    private async Task MarkPracticeBookmarkStaleAsync(Round2RecentRow row)
    {
        var owner = activeAccount;
        if (owner == null || service.Offline) return;
        try
        {
            await service.Round2Request(HttpMethod.Post, "round2/bookmarks/targets/delete",
                new Dictionary<string, object?> { ["targetKind"] = "practice", ["targetId"] = row.TargetId }, CancellationToken.None);
            if (owner != activeAccount) return;
            Round2HomeInvalidate();
            await Round2HomeLoadAsync();
        }
        catch (Exception)
        {
            // 下一次进入欢迎区会重新读取服务端状态。
        }
    }

    private async void BookmarkMessageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not ChatMessage msg) return;
        if (!AccountCurrent || msg.Role != "assistant" || msg.State != "normal" || msg.Text.Length == 0) return;
        void FailBookmark(string message)
        {
            button.ToolTip = message;
            KeyState.Text = message + "（书签未保存，可稍后重试）";
        }
        var entry = entries.FirstOrDefault(x => x.Owner == activeAccount && !x.Dropped && x.Messages.Contains(msg));
        if (entry == null)
        {
            FailBookmark("未找到这条回答所属的会话，无法标记书签。");
            return;
        }
        var sessionId = ChatLinkFor(entry).SessionId;
        if (sessionId.Length == 0)
        {
            FailBookmark("当前会话尚未同步完成，稍后再标记书签。");
            return;
        }
        var turnId = chatTurns.TryGetValue(msg, out var route) && route.PendingTurnId.Length > 0 ? route.PendingTurnId : msg.TurnId;
        if (turnId.Length == 0)
        {
            FailBookmark("这条回答尚未落库，稍后再标记书签。");
            return;
        }
        var turnNo = entry.Messages.TakeWhile(m => !ReferenceEquals(m, msg)).Count(m => m.Role == "user");
        if (turnNo < 1) turnNo = 1;
        var title = R2Clip(entry.Title.Trim().Length > 0 ? entry.Title.Trim() : "会话提问", 200);
        var subject = R2Clip((entry.SidebarSubject ?? "").Trim(), 60);
        var topic = R2Clip((entry.SidebarTopic ?? "").Trim(), 120);
        var preview = R2Clip(string.Join(" ", msg.Text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim(), 120);
        var payload = new Dictionary<string, object?>
        {
            ["targetKind"] = "conversation",
            ["targetId"] = sessionId,
            ["turnId"] = turnId,
            ["turnOrdinal"] = turnNo,
            ["title"] = title,
            ["subject"] = subject,
            ["topic"] = topic,
            ["preview"] = preview,
            ["positionLabel"] = R2Clip($"第 {turnNo} 轮回答", 80),
        };
        var keyStateBefore = KeyState.Text;
        try
        {
            button.IsEnabled = false;
            var response = await service.Round2Request(HttpMethod.Post, "round2/bookmarks", payload, CancellationToken.None);
            var itemState = "";
            if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("item", out var item) &&
                item.ValueKind == JsonValueKind.Object) itemState = R2Text(item, "state");
            if (itemState.Length > 0 && itemState != "active")
            {
                FailBookmark("书签已保留，但暂时无法验证原会话位置，请稍后重试。");
                return;
            }
            button.ToolTip = "已标记书签，可在欢迎区「近期」回到这条回答。";
            if (KeyState.Text.Contains("书签未保存", StringComparison.Ordinal)) KeyState.Text = keyStateBefore;
            Round2HomeInvalidate();
            if (Selected == null && Empty.Visibility == Visibility.Visible) await Round2HomeLoadAsync();
        }
        catch (Exception ex)
        {
            FailBookmark("标记书签失败：" + ex.Message);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
