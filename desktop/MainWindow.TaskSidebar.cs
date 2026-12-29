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
    private readonly Dictionary<string, StudioSessionSummary> taskSidebarFailedSessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> taskSidebarHydratingIds = new(StringComparer.Ordinal);
    private string taskSidebarLoadMoreNotice = "";
    private string taskSidebarFilterNotice = "";
    private int taskSidebarSkippedInvalidCount;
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
        taskSidebarFailedSessions.Clear();
        taskSidebarHydratingIds.Clear();
        taskSidebarLoadMoreNotice = "";
        taskSidebarFilterNotice = "";
        taskSidebarSkippedInvalidCount = 0;
        taskSidebarSelectedEntry = null;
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
        var failed = AccountCurrent && taskSidebarPendingOwner == activeAccount ? taskSidebarFailedSessions.Count : 0;
        if (TaskSidebarLoadMoreStatus != null)
        {
            var notice = taskSidebarLoadMoreNotice;
            if (notice.Length == 0 && failed > 0) notice = $"有 {failed} 条更早会话暂时加载失败，可重试或暂时跳过。";
            if (notice.Length == 0 && taskSidebarSkippedInvalidCount > 0)
                notice = $"已跳过 {taskSidebarSkippedInvalidCount} 条已失效或空的会话，其余历史仍可继续加载。";
            TaskSidebarLoadMoreStatus.Text = notice;
            TaskSidebarLoadMoreStatus.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (TaskSidebarLoadMoreRetryPanel != null)
            TaskSidebarLoadMoreRetryPanel.Visibility = failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (TaskSidebarRetryFailedButton != null) TaskSidebarRetryFailedButton.IsEnabled = failed > 0 && !taskSidebarLoadingMore;
        if (TaskSidebarSkipFailedButton != null) TaskSidebarSkipFailedButton.IsEnabled = failed > 0 && !taskSidebarLoadingMore;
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

        var realSubjects = source.Select(e => Effective(e.SidebarSubject, e.SubjectTag)).Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        var realStages = source.Where(e => e.Owner == "teacher")
            .Select(e => Effective(e.SidebarStage, "未设置")).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var realTopics = source.Select(e => Effective(e.SidebarTopic, teacher ? "未命名课题" : "未分类"))
            .Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        // The first item is always the wildcard, identified by index 0 in matching. If a real
        // subject/topic is literally named "全部…", the wildcard caption gets a suffix instead
        // of mistaking the real value for an unfiltered selection.
        string AllCaption(string caption, IReadOnlyCollection<string> real) => real.Contains(caption) ? caption + "（不限）" : caption;
        var allSubject = AllCaption(teacher ? "全部学科" : "全部主科", realSubjects);
        var allStage = AllCaption("全部年级", realStages);
        var allTopic = AllCaption(teacher ? "全部课题" : "全部知识点", realTopics);
        var subjects = new List<string> { allSubject };
        var stages = new List<string> { allStage };
        var topics = new List<string> { allTopic };
        var prevSubject = TaskSidebarSelected(TaskSidebarSubjectFilter);
        var prevStage = TaskSidebarSelected(TaskSidebarStageFilter);
        var prevTopic = TaskSidebarSelected(TaskSidebarTopicFilter);
        var subjectFiltered = TaskSidebarSubjectFilter.SelectedIndex > 0 && prevSubject.Length > 0;
        var stageFiltered = TaskSidebarStageFilter.SelectedIndex > 0 && prevStage.Length > 0;
        var topicFiltered = TaskSidebarTopicFilter.SelectedIndex > 0 && prevTopic.Length > 0;
        subjects.AddRange(realSubjects);
        stages.AddRange(realStages);
        topics.AddRange(realTopics);
        // A value that no longer exists on any loaded row is still a valid active filter.
        // Keep it selected so the result is an explicit empty match, not a silent reset.
        if (subjectFiltered && !subjects.Contains(prevSubject)) subjects.Add(prevSubject);
        if (stageFiltered && !stages.Contains(prevStage)) stages.Add(prevStage);
        if (topicFiltered && !topics.Contains(prevTopic)) topics.Add(prevTopic);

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
        TaskSidebarRefreshFilterChrome();
    }

    private bool TaskSidebarFilterEntry(object candidate)
    {
        if (candidate is not Entry entry || entry.Owner != activeAccount) return false;
        if (entry.Owner is not ("student" or "teacher")) return true;
        var teacher = entry.Owner == "teacher";
        var subject = TaskSidebarSelected(TaskSidebarSubjectFilter);
        if (TaskSidebarSubjectFilter.SelectedIndex > 0 &&
            !string.Equals(entry.SubjectTag, subject, StringComparison.Ordinal)) return false;
        if (teacher)
        {
            var stage = TaskSidebarSelected(TaskSidebarStageFilter);
            var actualStage = string.IsNullOrWhiteSpace(entry.SidebarStage) ? "未设置" : entry.SidebarStage.Trim();
            if (TaskSidebarStageFilter.SelectedIndex > 0 &&
                !string.Equals(actualStage, stage, StringComparison.Ordinal)) return false;
        }
        var topic = TaskSidebarSelected(TaskSidebarTopicFilter);
        if (TaskSidebarTopicFilter.SelectedIndex > 0)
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
            TaskSidebarRefreshFilterChrome();
            return;
        }
        TaskSidebarPopulateFilters();
        TaskSidebarFilterPanel.Visibility = Visibility.Visible;
        TaskSidebarRefreshFilterChrome();
    }

    private void TaskSidebarFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (taskSidebarFiltersUpdating || !IsLoaded) return;
        taskSidebarFilterNotice = "";
        TaskSidebarRefreshFilterChrome();
        TaskSidebarRefreshHistoryRows();
        Render();
    }

    private bool TaskSidebarHasActiveFilter =>
        (TaskSidebarSubjectFilter?.SelectedIndex ?? 0) > 0 ||
        (activeAccount == "teacher" && (TaskSidebarStageFilter?.SelectedIndex ?? 0) > 0) ||
        (TaskSidebarTopicFilter?.SelectedIndex ?? 0) > 0;

    private int TaskSidebarActiveFilterCount =>
        ((TaskSidebarSubjectFilter?.SelectedIndex ?? 0) > 0 ? 1 : 0) +
        ((activeAccount == "teacher" && (TaskSidebarStageFilter?.SelectedIndex ?? 0) > 0) ? 1 : 0) +
        ((TaskSidebarTopicFilter?.SelectedIndex ?? 0) > 0 ? 1 : 0);

    private void TaskSidebarRefreshFilterChrome()
    {
        if (TaskSidebarFilterToggle == null) return;
        var count = TaskSidebarActiveFilterCount;
        var open = TaskSidebarFilterPanel?.Visibility == Visibility.Visible;
        TaskSidebarFilterToggle.Content = open
            ? (count > 0 ? $"收起 · {count}项" : "收起筛选")
            : (count > 0 ? $"筛选 · {count}项" : "筛选");
        TaskSidebarFilterToggle.ToolTip = count > 0
            ? $"已生效 {count} 项筛选条件；收起后仍生效，可用下方「清除筛选」恢复全部已加载会话"
            : "按主学科、年级、课题/知识点筛选会话；收起后生效条件仍保留";
        if (TaskSidebarFilterSummaryPanel != null)
            TaskSidebarFilterSummaryPanel.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (TaskSidebarFilterSummary != null && count > 0)
        {
            var parts = new List<string>();
            if (TaskSidebarSubjectFilter is { SelectedIndex: > 0 } subjectFilter) parts.Add(TaskSidebarSelected(subjectFilter));
            if (activeAccount == "teacher" && TaskSidebarStageFilter is { SelectedIndex: > 0 } stageFilter) parts.Add(TaskSidebarSelected(stageFilter));
            if (TaskSidebarTopicFilter is { SelectedIndex: > 0 } topicFilter) parts.Add(TaskSidebarSelected(topicFilter));
            var matched = taskSidebarVisibleEntries.Count;
            var total = entries.Count(e => e.Owner == activeAccount && !e.Dropped);
            var text = $"已生效：{string.Join(" · ", parts)}（显示 {matched}/{total} 条）";
            if (taskSidebarFilterNotice.Length > 0) text += "\n" + taskSidebarFilterNotice;
            TaskSidebarFilterSummary.Text = text;
        }
        TaskSidebarUpdateEmptyState();
        TaskSidebarUpdateEditMetaState();
    }

    private void TaskSidebarClearFilters()
    {
        taskSidebarFiltersUpdating = true;
        try
        {
            if (TaskSidebarSubjectFilter?.Items.Count > 0) TaskSidebarSubjectFilter.SelectedIndex = 0;
            if (TaskSidebarStageFilter?.Items.Count > 0) TaskSidebarStageFilter.SelectedIndex = 0;
            if (TaskSidebarTopicFilter?.Items.Count > 0) TaskSidebarTopicFilter.SelectedIndex = 0;
        }
        finally { taskSidebarFiltersUpdating = false; }
        taskSidebarFilterNotice = "";
        TaskSidebarRefreshHistoryRows();
        TaskSidebarRefreshFilterChrome();
        Render();
    }

    private void TaskSidebarClearFilterClick(object sender, RoutedEventArgs e) => TaskSidebarClearFilters();

    private void TaskSidebarUpdateEmptyState()
    {
        if (NoHistory == null || History == null) return;
        if (History.HasItems)
        {
            NoHistory.Visibility = Visibility.Collapsed;
            return;
        }
        NoHistory.Visibility = Visibility.Visible;
        NoHistory.Text = !AccountCurrent
            ? "还没有会话"
            : TaskSidebarHasActiveFilter
                ? "没有符合当前筛选条件的会话，可清除筛选查看全部已加载会话。"
                : "还没有会话";
    }

    private void TaskSidebarUpdateEditMetaState()
    {
        if (TaskSidebarEditMetaButton == null) return;
        TaskSidebarEditMetaButton.Visibility = Visibility.Visible;
        var entry = Selected;
        string reason;
        if (!AccountCurrent) reason = "尚未登录，登录并选择一条已保存的会话后可编辑分类";
        else if (entry == null) reason = "先在侧栏选择一条会话，再编辑它的学科、年级和课题/知识点";
        else if (entry.Owner is not ("student" or "teacher")) reason = "当前会话暂不支持编辑分类";
        else if (service.Offline) reason = "当前为离线模式，连接本地服务后才能编辑分类";
        else if (!chatEntryLinks.TryGetValue(entry, out var link) || !link.StudioBacked || link.Deleted ||
                 string.IsNullOrWhiteSpace(link.SessionId))
            reason = "当前会话尚未保存到本地加密历史，完成首轮保存后可编辑分类";
        else reason = "修改当前会话的学科、年级和课题/知识点（仅保存到本地加密会话）";
        var canEdit = AccountCurrent && entry is { Owner: "student" or "teacher" } && !service.Offline &&
                      chatEntryLinks.TryGetValue(entry, out var editableLink) && editableLink.StudioBacked &&
                      !editableLink.Deleted && !string.IsNullOrWhiteSpace(editableLink.SessionId);
        TaskSidebarEditMetaButton.IsEnabled = canEdit;
        TaskSidebarEditMetaButton.ToolTip = reason;
        System.Windows.Automation.AutomationProperties.SetHelpText(TaskSidebarEditMetaButton, reason);
    }

    // Keep the bound rows as real Entry objects, in source order, while applying the local
    // owner/subject/stage/topic predicates. Selection and an unfinished chat draft stay untouched.
    private void TaskSidebarRefreshHistoryRows()
    {
        if (History == null) return;
        var previous = taskSidebarSelectedEntry;
        if (previous != null && (!entries.Contains(previous) || previous.Dropped || previous.Owner != activeAccount))
        {
            taskSidebarSelectedEntry = null;
            previous = null;
        }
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
            // While filters are active the logical selection can be hidden. Keep it alive,
            // clear only the list highlight, and restore the highlight when the row returns.
            var target = previous != null && taskSidebarVisibleEntries.Contains(previous) ? previous : null;
            if (!ReferenceEquals(History.SelectedItem, target)) History.SelectedItem = target;
        }
        finally { taskSidebarRebindingHistory = wasRebinding; }
        TaskSidebarRefreshFilterChrome();
    }

    internal void TaskSidebarApplySessionSummary(Entry entry, StudioSessionSummary? summary)
    {
        if (summary == null) return;
        if (entry.Owner is not ("student" or "teacher")) return;
        entry.SetSidebarMeta(summary.Subject, summary.Stage, summary.Topic);
        if (!string.IsNullOrWhiteSpace(summary.Title)) entry.Rename(summary.Title);
        entry.RefreshSidebarActions();
        if (chatEntryLinks.TryGetValue(entry, out var link)) link.Summary = summary;
        if (IsLoaded) TaskSidebarPopulateFilters();
        if (!chatHistoryLoading && !taskSidebarLoadingMore) NotifySessionCatalogChanged();
    }

    private static string TaskSidebarAutoTitle(bool teacher, string subject, string stage, string topic)
    {
        subject = string.IsNullOrWhiteSpace(subject) ? (teacher ? "未分类" : "综合") : subject.Trim();
        stage = string.IsNullOrWhiteSpace(stage) ? "未设置" : stage.Trim();
        topic = string.IsNullOrWhiteSpace(topic) ? (teacher ? "未命名课题" : "未分类") : topic.Trim();
        return teacher ? $"{subject} · {stage} · {topic}" : $"{subject} · {topic}";
    }

    /// <summary>
    /// Keep the server history reachable when the in-memory window is full. A studio-backed,
    /// inactive, non-selected-overflow conversation moves to the head of the paged queue;
    /// local-only or active rows are never silently discarded.
    /// </summary>
    private void TaskSidebarMoveOverflowToPending(Entry added)
    {
        var key = activeAccount;
        if (!AccountCurrent || key is not ("student" or "teacher")) return;
        if (chatHistoryLoadedKey != key || taskSidebarPendingOwner != key || chatHistoryLoading) return;
        Entry? victim = null;
        ChatEntryLink? victimLink = null;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var candidate = entries[i];
            if (candidate.Owner != key || candidate.Active || candidate.Dropped || ReferenceEquals(candidate, added)) continue;
            if (!chatEntryLinks.TryGetValue(candidate, out var link) || !link.StudioBacked ||
                string.IsNullOrWhiteSpace(link.SessionId)) continue;
            victim = candidate;
            victimLink = link;
            break;
        }
        if (victim == null || victimLink == null) return;
        StudioSessionSummary summary;
        if (victimLink.Summary is { } cached && cached.Id == victimLink.SessionId)
        {
            // Keep the latest title/category if the cached server payload predates an edit.
            summary = new StudioSessionSummary
            {
                Id = victimLink.SessionId, Title = string.IsNullOrWhiteSpace(victim.Title) ? cached.Title : victim.Title,
                Subject = string.IsNullOrWhiteSpace(victim.SidebarSubject) ? cached.Subject : victim.SidebarSubject,
                Stage = string.IsNullOrWhiteSpace(victim.SidebarStage) ? cached.Stage : victim.SidebarStage,
                Topic = string.IsNullOrWhiteSpace(victim.SidebarTopic) ? cached.Topic : victim.SidebarTopic,
                Kind = cached.Kind, CreatedAt = cached.CreatedAt, UpdatedAt = cached.UpdatedAt,
                TurnCount = cached.TurnCount, MessageCount = cached.MessageCount,
                LastAction = cached.LastAction, LastActionLabel = cached.LastActionLabel,
            };
        }
        else
        {
            summary = new StudioSessionSummary
            {
                Id = victimLink.SessionId, Title = victim.Title, Subject = victim.SidebarSubject,
                Stage = victim.SidebarStage, Topic = victim.SidebarTopic,
                Kind = victim.Owner == "teacher" ? "teacher" : "student",
            };
        }
        var sessionId = victimLink.SessionId;
        victim.Dropped = true;
        entries.Remove(victim);
        if (taskSidebarFailedSessions.Remove(sessionId)) taskSidebarLoadMoreNotice = "";
        taskSidebarPendingSessions.RemoveAll(x => !string.IsNullOrWhiteSpace(x.Id) && x.Id == sessionId);
        taskSidebarPendingSessions.Insert(0, summary);
        if (IsLoaded) TaskSidebarPopulateFilters();
        TaskSidebarUpdateLoadMoreUi();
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
            if (!taskSidebarVisibleEntries.Contains(entry))
            {
                taskSidebarFilterNotice = "分类已保存；当前会话被筛选隐藏，可清除筛选查看。";
                TaskSidebarRefreshFilterChrome();
            }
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
            if (!TaskSidebarSelectEntry(entry, clearFiltersIfHidden: true)) return;
        }
        Dispatcher.BeginInvoke(new Action(() => TaskSidebarRevealMessage(entry, message)), DispatcherPriority.Loaded);
    }

    /// <summary>Select a hydrated conversation by object identity. Only an explicit jump may clear a filter.</summary>
    private bool TaskSidebarSelectEntry(Entry entry, bool clearFiltersIfHidden)
    {
        if (!AccountCurrent || entry.Owner != activeAccount || entry.Dropped || !entries.Contains(entry)) return false;
        if (!taskSidebarVisibleEntries.Contains(entry))
        {
            if (!clearFiltersIfHidden) return false;
            TaskSidebarClearFilters();
            if (!taskSidebarVisibleEntries.Contains(entry)) return false;
        }
        taskSidebarSelectedEntry = entry;
        if (!ReferenceEquals(History.SelectedItem, entry)) History.SelectedItem = entry;
        return ReferenceEquals(Selected, entry);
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
        var skipped = 0;
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        string? lastError = null;
        var authExpired = false;
        try
        {
            while (hydrated < 40 && taskSidebarPendingSessions.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                var summary = taskSidebarPendingSessions[0];
                var summaryId = (summary?.Id ?? "").Trim();
                if (summary is null || summaryId.Length == 0)
                {
                    taskSidebarPendingSessions.RemoveAt(0);
                    skipped++;
                    continue;
                }
                if (!attempted.Add(summaryId) || !taskSidebarHydratingIds.Add(summaryId))
                {
                    taskSidebarPendingSessions.RemoveAt(0);
                    continue;
                }
                var alreadyBound = entries.Any(x => x.Owner == key && !x.Dropped &&
                    chatEntryLinks.TryGetValue(x, out var existing) &&
                    existing.SessionId.Length > 0 && existing.SessionId == summaryId);
                if (alreadyBound)
                {
                    taskSidebarHydratingIds.Remove(summaryId);
                    taskSidebarPendingSessions.RemoveAt(0);
                    continue;
                }
                var allTurns = new List<StudioTurn>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var invalid = false;
                Exception? transient = null;
                try
                {
                    for (var page = 1; page <= ChatMaxPages; page++)
                    {
                        var result = await ChatStudio.GetTurnsAsync(summaryId, page, 50, ct);
                        if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                        if (result?.Items is not { Count: > 0 }) break;
                        foreach (var turn in result.Items)
                            if (turn != null && !string.IsNullOrWhiteSpace(turn.Id) && ids.Add(turn.Id)) allTurns.Add(turn);
                        if (!result.HasMore) break;
                    }
                }
                catch (AuthRequired ex)
                {
                    authExpired = true;
                    lastError = UiFailureText(ex);
                }
                catch (ServiceError ex) when (ex.StatusCode is 404 or 410)
                {
                    invalid = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    transient = ex;
                }
                finally
                {
                    taskSidebarHydratingIds.Remove(summaryId);
                }
                if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
                var currentIndex = taskSidebarPendingSessions.IndexOf(summary);
                if (currentIndex < 0) continue;
                if (invalid || transient != null || authExpired)
                {
                    taskSidebarPendingSessions.RemoveAt(currentIndex);
                    taskSidebarFailedSessions[summaryId] = summary;
                    if (transient != null) lastError = UiFailureText(transient);
                    if (authExpired) break;
                    continue;
                }
                taskSidebarPendingSessions.RemoveAt(currentIndex);
                if (allTurns.Count == 0)
                {
                    skipped++;
                    continue;
                }
                allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                var entry = ChatHydrateEntry(summary, allTurns, key);
                if (entry == null)
                {
                    skipped++;
                    continue;
                }
                entries.Add(entry);
                hydrated++;
                TaskSidebarUpdateLoadMoreUi();
            }
            if (epoch != chatHistoryEpoch || !AccountCurrent || key != activeAccount) return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lastError = UiFailureText(ex);
            taskSidebarLoadMoreNotice = "加载更早会话时出错，已保留未加载项目，可重试：" + lastError;
        }
        finally
        {
            if (epoch == chatHistoryEpoch)
            {
                taskSidebarLoadingMore = false;
                if (AccountCurrent && key == activeAccount && epoch == chatHistoryEpoch)
                {
                    taskSidebarSkippedInvalidCount += skipped;
                    if (authExpired)
                        taskSidebarLoadMoreNotice = "登录状态已失效，未能加载更早会话；请重新登录后再试。" +
                            (lastError != null ? "（" + lastError + "）" : "");
                    else if (lastError != null)
                        taskSidebarLoadMoreNotice = $"有 {taskSidebarFailedSessions.Count} 条更早会话暂时无法加载，已保留可重试：{lastError}";
                    else if (skipped > 0 && hydrated == 0)
                        taskSidebarLoadMoreNotice = $"已跳过 {skipped} 条已失效或空的会话，其余历史仍可继续加载。";
                    else if (skipped > 0)
                        taskSidebarLoadMoreNotice = $"已加载 {hydrated} 条；已跳过 {skipped} 条已失效或空的会话。";
                    else if (hydrated > 0)
                        taskSidebarLoadMoreNotice = "";
                }
                TaskSidebarUpdateLoadMoreUi();
                if (hydrated > 0 && AccountCurrent && key == activeAccount && epoch == chatHistoryEpoch)
                {
                    TaskSidebarPopulateFilters();
                    Render();
                }
            }
        }
    }

    private void TaskSidebarRetryFailedClick(object sender, RoutedEventArgs e)
    {
        if (taskSidebarLoadingMore || !AccountCurrent || activeAccount is not ("student" or "teacher") ||
            taskSidebarPendingOwner != activeAccount || taskSidebarFailedSessions.Count == 0) return;
        var retry = taskSidebarFailedSessions.Values.ToList();
        taskSidebarFailedSessions.Clear();
        taskSidebarLoadMoreNotice = "";
        for (var i = retry.Count - 1; i >= 0; i--)
        {
            var id = retry[i].Id;
            if (string.IsNullOrWhiteSpace(id) || taskSidebarPendingSessions.Any(x => x.Id == id)) continue;
            taskSidebarPendingSessions.Insert(0, retry[i]);
        }
        TaskSidebarUpdateLoadMoreUi();
        TaskSidebarLoadMoreClick(sender, e);
    }

    private void TaskSidebarSkipFailedClick(object sender, RoutedEventArgs e)
    {
        if (taskSidebarLoadingMore || !AccountCurrent || taskSidebarPendingOwner != activeAccount ||
            taskSidebarFailedSessions.Count == 0) return;
        var skipped = taskSidebarFailedSessions.Values.ToList();
        taskSidebarFailedSessions.Clear();
        foreach (var summary in skipped)
            if (!string.IsNullOrWhiteSpace(summary.Id) && !taskSidebarPendingSessions.Any(x => x.Id == summary.Id))
                taskSidebarPendingSessions.Add(summary);
        taskSidebarLoadMoreNotice = $"已暂时跳过 {skipped.Count} 条暂时无法加载的会话，它们仍保留在更早会话中，稍后可再次加载。";
        TaskSidebarUpdateLoadMoreUi();
    }
}
