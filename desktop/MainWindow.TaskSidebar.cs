using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace FinEduApp;

// Final stage: the original sidebar keeps its identity (Entry objects, never titles) and adds
// local-only metadata editing, filtering, independently expandable action rows and paged hydration.
public partial class MainWindow
{
    private readonly ObservableCollection<Entry> taskSidebarVisibleEntries = [];
    private bool taskSidebarFiltersUpdating;
    private bool taskSidebarRebindingHistory;
    private bool taskSidebarLoadingMore;
    private bool taskSidebarMetaSaving;
    private Entry? taskSidebarMetaEditingEntry;
    private string taskSidebarPendingOwner = "";
    private readonly List<StudioSessionSummary> taskSidebarPendingSessions = [];
    private readonly DispatcherTimer taskSidebarHighlightTimer = new() { Interval = TimeSpan.FromMilliseconds(1900) };
    private ChatMessage? taskSidebarLocatedMessage;

    private static string TaskSidebarSelected(ComboBox box) => box.SelectedItem as string ?? "";

    private void TaskSidebarInit()
    {
        entries.CollectionChanged += (_, _) => TaskSidebarRefreshHistoryRows();
        taskSidebarHighlightTimer.Tick += TaskSidebarHighlightTimerTick;
        TaskSidebarRefreshHistoryRows();
        TaskSidebarPopulateFilters();
        TaskSidebarUpdateLoadMoreUi();
    }

    private void TaskSidebarReset()
    {
        taskSidebarPendingSessions.Clear();
        taskSidebarPendingOwner = "";
        taskSidebarLoadingMore = false;
        taskSidebarMetaSaving = false;
        taskSidebarMetaEditingEntry = null;
        TaskSidebarClearLocated();
        if (TaskSidebarMetaPanel != null) TaskSidebarMetaPanel.Visibility = Visibility.Collapsed;
        if (TaskSidebarMetaStatus != null) TaskSidebarMetaStatus.Text = "";
        if (TaskSidebarFilterPanel != null)
        {
            TaskSidebarFilterPanel.Visibility = Visibility.Collapsed;
            TaskSidebarFilterToggle.Content = "筛选";
            taskSidebarFiltersUpdating = true;
            try
            {
                TaskSidebarSubjectFilter.ItemsSource = null;
                TaskSidebarStageFilter.ItemsSource = null;
                TaskSidebarTopicFilter.ItemsSource = null;
            }
            finally { taskSidebarFiltersUpdating = false; }
        }
        TaskSidebarPopulateFilters();
        TaskSidebarUpdateLoadMoreUi();
    }

    private void TaskSidebarUpdateLoadMoreUi()
    {
        if (TaskSidebarLoadMoreButton == null) return;
        var hasMore = AccountCurrent && activeAccount is "student" or "teacher" &&
                      taskSidebarPendingOwner == activeAccount && taskSidebarPendingSessions.Count > 0;
        TaskSidebarLoadMoreButton.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        TaskSidebarLoadMoreButton.IsEnabled = hasMore && !taskSidebarLoadingMore;
        TaskSidebarLoadMoreButton.Content = taskSidebarLoadingMore
            ? "正在加载更早会话…"
            : $"加载更早会话（还有 {taskSidebarPendingSessions.Count} 条）";
    }

    private static void TaskSidebarFillCombo(ComboBox box, IReadOnlyList<string> items, string? previous)
    {
        var keep = previous != null && items.Contains(previous) ? previous : items[0];
        box.ItemsSource = items;
        box.SelectedItem = keep;
    }

    // Filter values are derived only from the encrypted summaries already hydrated for this account.
    private void TaskSidebarPopulateFilters()
    {
        if (TaskSidebarSubjectFilter == null) return;
        var key = activeAccount;
        var teacher = key == "teacher";
        var known = key is "student" or "teacher";
        var source = entries.Where(e => known && !e.Dropped && e.Owner == key).ToList();
        static string Effective(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

        var subjects = new List<string> { teacher ? "全部学科" : "全部主科" };
        subjects.AddRange(source.Select(e => Effective(e.SidebarSubject, e.SubjectTag)).Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal));
        var stages = new List<string> { "全部年级" };
        stages.AddRange(source.Where(e => e.Owner == "teacher")
            .Select(e => Effective(e.SidebarStage, "未设置")).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal));
        var topics = new List<string> { teacher ? "全部课题" : "全部知识点" };
        topics.AddRange(source.Select(e => Effective(e.SidebarTopic, teacher ? "未命名课题" : "未分类"))
            .Where(s => s.Length > 0).Distinct(StringComparer.Ordinal));

        var prevSubject = TaskSidebarSelected(TaskSidebarSubjectFilter);
        var prevStage = TaskSidebarSelected(TaskSidebarStageFilter);
        var prevTopic = TaskSidebarSelected(TaskSidebarTopicFilter);
        taskSidebarFiltersUpdating = true;
        try
        {
            TaskSidebarFillCombo(TaskSidebarSubjectFilter, subjects, prevSubject);
            TaskSidebarFillCombo(TaskSidebarStageFilter, stages, prevStage);
            TaskSidebarFillCombo(TaskSidebarTopicFilter, topics, prevTopic);
            TaskSidebarStageFilter.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
            TaskSidebarSubjectFilter.ToolTip = teacher ? "按学科筛选课题" : "按主学科筛选会话";
            TaskSidebarTopicFilter.ToolTip = teacher ? "按课题筛选" : "按知识点筛选";
        }
        finally { taskSidebarFiltersUpdating = false; }
        TaskSidebarRefreshHistoryRows();
    }

    private bool TaskSidebarFilterEntry(object candidate)
    {
        if (candidate is not Entry entry || entry.Owner != activeAccount) return false;
        if (entry.Owner is not ("student" or "teacher")) return true;
        var teacher = entry.Owner == "teacher";
        var subject = TaskSidebarSelected(TaskSidebarSubjectFilter);
        if (!subject.StartsWith("全部", StringComparison.Ordinal) &&
            !string.Equals(entry.SubjectTag, subject, StringComparison.Ordinal)) return false;
        if (teacher)
        {
            var stage = TaskSidebarSelected(TaskSidebarStageFilter);
            var actualStage = string.IsNullOrWhiteSpace(entry.SidebarStage) ? "未设置" : entry.SidebarStage.Trim();
            if (!stage.StartsWith("全部", StringComparison.Ordinal) &&
                !string.Equals(actualStage, stage, StringComparison.Ordinal)) return false;
        }
        var topic = TaskSidebarSelected(TaskSidebarTopicFilter);
        if (!topic.StartsWith("全部", StringComparison.Ordinal))
        {
            var actualTopic = string.IsNullOrWhiteSpace(entry.SidebarTopic)
                ? (teacher ? "未命名课题" : "未分类") : entry.SidebarTopic.Trim();
            if (!string.Equals(actualTopic, topic, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private void TaskSidebarFilterToggleClick(object sender, RoutedEventArgs e)
    {
        if (sidebarCollapsed) return;
        var showing = TaskSidebarFilterPanel.Visibility == Visibility.Visible;
        if (showing)
        {
            TaskSidebarFilterPanel.Visibility = Visibility.Collapsed;
            TaskSidebarFilterToggle.Content = "筛选";
            return;
        }
        TaskSidebarPopulateFilters();
        TaskSidebarFilterPanel.Visibility = Visibility.Visible;
        TaskSidebarFilterToggle.Content = "收起筛选";
        TaskSidebarEditMetaButton.Visibility = Selected is { Owner: "student" or "teacher" }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TaskSidebarFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (taskSidebarFiltersUpdating || !IsLoaded) return;
        TaskSidebarRefreshHistoryRows();
        Render();
    }

    // Keep the bound rows as real Entry objects, in source order, while applying the local
    // owner/subject/stage/topic predicates. Selection and an unfinished chat draft stay untouched.
    private void TaskSidebarRefreshHistoryRows()
    {
        if (History == null) return;
        var previous = History.SelectedItem;
        var wasRebinding = taskSidebarRebindingHistory;
        taskSidebarRebindingHistory = true;
        try
        {
            var desired = entries.Where(TaskSidebarFilterEntry).ToList();
            for (var i = taskSidebarVisibleEntries.Count - 1; i >= 0; i--)
                if (!desired.Contains(taskSidebarVisibleEntries[i])) taskSidebarVisibleEntries.RemoveAt(i);
            for (var i = 0; i < desired.Count; i++)
            {
                if (i < taskSidebarVisibleEntries.Count && ReferenceEquals(taskSidebarVisibleEntries[i], desired[i])) continue;
                var existing = taskSidebarVisibleEntries.IndexOf(desired[i]);
                if (existing >= 0) taskSidebarVisibleEntries.Move(existing, i);
                else taskSidebarVisibleEntries.Insert(i, desired[i]);
            }
            if (previous != null && taskSidebarVisibleEntries.Contains(previous)) History.SelectedItem = previous;
        }
        finally { taskSidebarRebindingHistory = wasRebinding; }
    }

    internal void TaskSidebarApplySessionSummary(Entry entry, StudioSessionSummary? summary)
    {
        if (summary == null) return;
        if (entry.Owner is not ("student" or "teacher")) return;
        entry.SetSidebarMeta(summary.Subject, summary.Stage, summary.Topic);
        if (!string.IsNullOrWhiteSpace(summary.Title)) entry.Rename(summary.Title);
        entry.RefreshSidebarActions();
        if (IsLoaded) TaskSidebarPopulateFilters();
    }

    private static string TaskSidebarAutoTitle(bool teacher, string subject, string stage, string topic)
    {
        subject = string.IsNullOrWhiteSpace(subject) ? (teacher ? "未分类" : "综合") : subject.Trim();
        stage = string.IsNullOrWhiteSpace(stage) ? "未设置" : stage.Trim();
        topic = string.IsNullOrWhiteSpace(topic) ? (teacher ? "未命名课题" : "未分类") : topic.Trim();
        return teacher ? $"{subject} · {stage} · {topic}" : $"{subject} · {topic}";
    }

    private bool TaskSidebarEditingLink(out ChatEntryLink? link)
    {
        link = null;
        if (taskSidebarMetaEditingEntry is not { } entry || !AccountCurrent || entry.Owner != activeAccount ||
            entry.Dropped || entry.Owner is not ("student" or "teacher") || service.Offline) return false;
        if (!chatEntryLinks.TryGetValue(entry, out link) || !link.StudioBacked || link.Deleted ||
            string.IsNullOrWhiteSpace(link.SessionId)) return false;
        return true;
    }

    private void TaskSidebarEditMetaClick(object sender, RoutedEventArgs e)
    {
        if (sidebarCollapsed) return;
        if (Selected is not { } entry || entry.Owner is not ("student" or "teacher")) return;
        var teacher = entry.Owner == "teacher";
        taskSidebarMetaEditingEntry = entry;
        taskSidebarMetaSaving = false;
        var linked = TaskSidebarEditingLink(out _);
        TaskSidebarMetaSubjectLabel.Text = teacher ? "学科" : "主学科";
        TaskSidebarMetaStageLabel.Text = "学段 / 年级";
        TaskSidebarMetaStageLabel.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
        TaskSidebarMetaStageBox.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
        TaskSidebarMetaTopicLabel.Text = teacher ? "课题" : "知识点";
        TaskSidebarMetaSubjectBox.Text = string.IsNullOrWhiteSpace(entry.SidebarSubject)
            ? (teacher ? "未分类" : "综合") : entry.SidebarSubject.Trim();
        TaskSidebarMetaStageBox.Text = string.IsNullOrWhiteSpace(entry.SidebarStage) ? "未设置" : entry.SidebarStage.Trim();
        TaskSidebarMetaTopicBox.Text = string.IsNullOrWhiteSpace(entry.SidebarTopic)
            ? (teacher ? "未命名课题" : "未分类") : entry.SidebarTopic.Trim();
        TaskSidebarMetaStatus.Text = linked ? "" : service.Offline
            ? "当前为离线模式，连接本地服务后才能编辑分类；已填写内容不会发送。"
            : "当前会话尚未保存到本地加密历史，完成首轮保存后可编辑分类。";
        TaskSidebarMetaSaveButton.IsEnabled = linked && !taskSidebarMetaSaving;
        TaskSidebarMetaPanel.Visibility = Visibility.Visible;
        if (linked) TaskSidebarMetaSubjectBox.Focus();
    }

    private void TaskSidebarMetaCancelClick(object sender, RoutedEventArgs e)
    {
        if (taskSidebarMetaSaving) return;
        TaskSidebarMetaPanel.Visibility = Visibility.Collapsed;
        TaskSidebarMetaStatus.Text = "";
        taskSidebarMetaEditingEntry = null;
    }

    private static string UiFailureText(Exception ex)
    {
        var text = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length > 180) text = text[..180] + "…";
        return text.Length > 0 ? text : "本地服务暂时不可用";
    }

    private async void TaskSidebarMetaSaveClick(object sender, RoutedEventArgs e)
    {
        if (taskSidebarMetaSaving || taskSidebarMetaEditingEntry is not { } entry || !ReferenceEquals(Selected, entry)) return;
        if (!TaskSidebarEditingLink(out var link) || link == null || chatEntryLinks.TryGetValue(entry, out var latest) && latest != link)
        {
            TaskSidebarMetaStatus.Text = "当前会话未绑定本地加密记录，输入已保留；请完成首轮保存后重试。";
            return;
        }
        var sessionId = link.SessionId;
        var teacher = entry.Owner == "teacher";
        var subject = TaskSidebarMetaSubjectBox.Text.Trim();
        var stage = teacher ? TaskSidebarMetaStageBox.Text.Trim() : "";
        var topic = TaskSidebarMetaTopicBox.Text.Trim();
        subject = string.IsNullOrWhiteSpace(subject) ? (teacher ? "未分类" : "综合") : subject;
        stage = string.IsNullOrWhiteSpace(stage) ? "未设置" : stage;
        topic = string.IsNullOrWhiteSpace(topic) ? (teacher ? "未命名课题" : "未分类") : topic;
        var oldAutoTitle = TaskSidebarAutoTitle(teacher, entry.SidebarSubject, entry.SidebarStage, entry.SidebarTopic);
        var titleWasAutomatic = string.Equals(entry.Title, oldAutoTitle, StringComparison.Ordinal);
        var fields = new Dictionary<string, object?>
        {
            ["subject"] = subject,
            ["topic"] = topic
        };
        if (teacher) fields["stage"] = stage;
        if (titleWasAutomatic)
        {
            var newTitle = TaskSidebarAutoTitle(teacher, subject, stage, topic);
            if (newTitle.Length > 80) newTitle = newTitle[..80];
            fields["title"] = newTitle;
        }

        taskSidebarMetaSaving = true;
        TaskSidebarMetaSaveButton.IsEnabled = false;
        TaskSidebarMetaStatus.Text = "正在保存到本地加密会话，不发送给模型…";
        try
        {
            var response = await ChatStudio.PatchSessionAsync(sessionId, fields, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (!AccountCurrent || entry.Owner != activeAccount || entry.Dropped) return;
            if (response?.Session is not { } saved)
                throw new ServiceError("未返回已保存的会话分类，请重试。");
            TaskSidebarApplySessionSummary(entry, saved);
            TaskSidebarPopulateFilters();
            TaskSidebarMetaPanel.Visibility = Visibility.Collapsed;
            TaskSidebarMetaStatus.Text = "";
            taskSidebarMetaEditingEntry = null;
            if (ReferenceEquals(Selected, entry)) Render();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested && taskSidebarMetaEditingEntry == entry)
            {
                TaskSidebarMetaStatus.Text = "保存失败，输入已保留，可重试：" + UiFailureText(ex);
                TaskSidebarMetaSubjectBox.Text = subject;
                TaskSidebarMetaStageBox.Text = stage;
                TaskSidebarMetaTopicBox.Text = topic;
            }
        }
        finally
        {
            taskSidebarMetaSaving = false;
            if (TaskSidebarMetaSaveButton != null)
                TaskSidebarMetaSaveButton.IsEnabled = taskSidebarMetaEditingEntry != null && TaskSidebarEditingLink(out _);
        }
    }

    private void TaskSidebarExpandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Entry entry }) return;
        e.Handled = true;
        entry.ToggleSidebarExpanded();
    }

    private void TaskSidebarActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessage message }) return;
        e.Handled = true;
        var entry = entries.FirstOrDefault(x => x.Owner == activeAccount && !x.Dropped && x.Messages.Contains(message));
        if (entry == null) return;
        if (!ReferenceEquals(Selected, entry))
        {
            History.SelectedItem = entry;
            if (!ReferenceEquals(Selected, entry)) return;
        }
        Dispatcher.BeginInvoke(new Action(() => TaskSidebarRevealMessage(entry, message)), DispatcherPriority.Loaded);
    }

    private void TaskSidebarRevealMessage(Entry entry, ChatMessage message)
    {
        if (!ReferenceEquals(Selected, entry) || !entry.Messages.Contains(message)) return;
        TaskSidebarClearLocated();
        ConversationList.UpdateLayout();
        if (ConversationList.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement container)
        {
            container.BringIntoView();
            // The container may be just outside the viewport; complete the scroll before the cue.
            ConversationScroll.UpdateLayout();
        }
        message.IsLocated = true;
        taskSidebarLocatedMessage = message;
        taskSidebarHighlightTimer.Start();
    }

    private void TaskSidebarClearLocated()
    {
        if (taskSidebarHighlightTimer.IsEnabled) taskSidebarHighlightTimer.Stop();
        if (taskSidebarLocatedMessage != null) taskSidebarLocatedMessage.IsLocated = false;
        taskSidebarLocatedMessage = null;
    }

    private void TaskSidebarHighlightTimerTick(object? sender, EventArgs e) => TaskSidebarClearLocated();

    private async void TaskSidebarLoadMoreClick(object sender, RoutedEventArgs e)
    {
        if (taskSidebarLoadingMore || !AccountCurrent || activeAccount is not ("student" or "teacher") ||
            taskSidebarPendingOwner != activeAccount || taskSidebarPendingSessions.Count == 0) return;
        var key = activeAccount;
        var epoch = chatHistoryEpoch;
        var ct = lifetime.Token;
        taskSidebarLoadingMore = true;
        TaskSidebarUpdateLoadMoreUi();
        var hydrated = 0;
        try
        {
            while (hydrated < 40 && taskSidebarPendingSessions.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                var summary = taskSidebarPendingSessions[0];
                if (string.IsNullOrWhiteSpace(summary.Id))
                {
                    taskSidebarPendingSessions.RemoveAt(0);
                    continue;
                }
                var alreadyBound = entries.Any(x => x.Owner == key && !x.Dropped &&
                    chatEntryLinks.TryGetValue(x, out var existing) &&
                    existing.SessionId.Length > 0 && existing.SessionId == summary.Id);
                if (alreadyBound)
                {
                    taskSidebarPendingSessions.RemoveAt(0);
                    continue;
                }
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
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                taskSidebarPendingSessions.RemoveAt(0);
                if (allTurns.Count == 0) continue;
                allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                var entry = ChatHydrateEntry(summary, allTurns, key);
                if (entry == null) continue;
                entries.Add(entry);
                hydrated++;
                TaskSidebarUpdateLoadMoreUi();
            }
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
            if (hydrated > 0)
            {
                TaskSidebarPopulateFilters();
                Render();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ServiceError) { }
        catch (Exception) { }
        finally
        {
            if (epoch == chatHistoryEpoch)
            {
                taskSidebarLoadingMore = false;
                TaskSidebarUpdateLoadMoreUi();
            }
        }
    }
}
