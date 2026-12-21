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
    private readonly ObservableCollection<Entry> finalVisibleEntries = [];
    private bool finalFiltersUpdating;
    private bool finalRebindingHistory;
    private bool finalLoadingMore;
    private bool finalMetaSaving;
    private Entry? finalMetaEditingEntry;
    private string finalPendingOwner = "";
    private readonly List<StudioSessionSummary> finalPendingSessions = [];
    private readonly DispatcherTimer finalHighlightTimer = new() { Interval = TimeSpan.FromMilliseconds(1900) };
    private ChatMessage? finalLocatedMessage;

    private static string FinalSelected(ComboBox box) => box.SelectedItem as string ?? "";

    private void FinalInitSidebar()
    {
        entries.CollectionChanged += (_, _) => FinalRefreshHistoryRows();
        finalHighlightTimer.Tick += FinalHighlightTimerTick;
        FinalRefreshHistoryRows();
        FinalPopulateFilters();
        FinalUpdateLoadMoreUi();
    }

    private void FinalResetSidebar()
    {
        finalPendingSessions.Clear();
        finalPendingOwner = "";
        finalLoadingMore = false;
        finalMetaSaving = false;
        finalMetaEditingEntry = null;
        FinalClearLocated();
        if (FinalMetaPanel != null) FinalMetaPanel.Visibility = Visibility.Collapsed;
        if (FinalMetaStatus != null) FinalMetaStatus.Text = "";
        if (FinalFilterPanel != null)
        {
            FinalFilterPanel.Visibility = Visibility.Collapsed;
            FinalFilterToggle.Content = "筛选";
            finalFiltersUpdating = true;
            try
            {
                FinalSubjectFilter.ItemsSource = null;
                FinalStageFilter.ItemsSource = null;
                FinalTopicFilter.ItemsSource = null;
            }
            finally { finalFiltersUpdating = false; }
        }
        FinalPopulateFilters();
        FinalUpdateLoadMoreUi();
    }

    private void FinalUpdateLoadMoreUi()
    {
        if (FinalLoadMoreButton == null) return;
        var hasMore = AccountCurrent && activeAccount is "student" or "teacher" &&
                      finalPendingOwner == activeAccount && finalPendingSessions.Count > 0;
        FinalLoadMoreButton.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        FinalLoadMoreButton.IsEnabled = hasMore && !finalLoadingMore;
        FinalLoadMoreButton.Content = finalLoadingMore
            ? "正在加载更早会话…"
            : $"加载更早会话（还有 {finalPendingSessions.Count} 条）";
    }

    private static void FinalFillCombo(ComboBox box, IReadOnlyList<string> items, string? previous)
    {
        var keep = previous != null && items.Contains(previous) ? previous : items[0];
        box.ItemsSource = items;
        box.SelectedItem = keep;
    }

    // Filter values are derived only from the encrypted summaries already hydrated for this account.
    private void FinalPopulateFilters()
    {
        if (FinalSubjectFilter == null) return;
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

        var prevSubject = FinalSelected(FinalSubjectFilter);
        var prevStage = FinalSelected(FinalStageFilter);
        var prevTopic = FinalSelected(FinalTopicFilter);
        finalFiltersUpdating = true;
        try
        {
            FinalFillCombo(FinalSubjectFilter, subjects, prevSubject);
            FinalFillCombo(FinalStageFilter, stages, prevStage);
            FinalFillCombo(FinalTopicFilter, topics, prevTopic);
            FinalStageFilter.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
            FinalSubjectFilter.ToolTip = teacher ? "按学科筛选课题" : "按主学科筛选会话";
            FinalTopicFilter.ToolTip = teacher ? "按课题筛选" : "按知识点筛选";
        }
        finally { finalFiltersUpdating = false; }
        FinalRefreshHistoryRows();
    }

    private bool FinalFilterEntry(object candidate)
    {
        if (candidate is not Entry entry || entry.Owner != activeAccount) return false;
        if (entry.Owner is not ("student" or "teacher")) return true;
        var teacher = entry.Owner == "teacher";
        var subject = FinalSelected(FinalSubjectFilter);
        if (!subject.StartsWith("全部", StringComparison.Ordinal) &&
            !string.Equals(entry.SubjectTag, subject, StringComparison.Ordinal)) return false;
        if (teacher)
        {
            var stage = FinalSelected(FinalStageFilter);
            var actualStage = string.IsNullOrWhiteSpace(entry.SidebarStage) ? "未设置" : entry.SidebarStage.Trim();
            if (!stage.StartsWith("全部", StringComparison.Ordinal) &&
                !string.Equals(actualStage, stage, StringComparison.Ordinal)) return false;
        }
        var topic = FinalSelected(FinalTopicFilter);
        if (!topic.StartsWith("全部", StringComparison.Ordinal))
        {
            var actualTopic = string.IsNullOrWhiteSpace(entry.SidebarTopic)
                ? (teacher ? "未命名课题" : "未分类") : entry.SidebarTopic.Trim();
            if (!string.Equals(actualTopic, topic, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private void FinalFilterToggleClick(object sender, RoutedEventArgs e)
    {
        var showing = FinalFilterPanel.Visibility == Visibility.Visible;
        if (showing)
        {
            FinalFilterPanel.Visibility = Visibility.Collapsed;
            FinalFilterToggle.Content = "筛选";
            return;
        }
        FinalPopulateFilters();
        FinalFilterPanel.Visibility = Visibility.Visible;
        FinalFilterToggle.Content = "收起筛选";
        FinalEditMetaButton.Visibility = Selected is { Owner: "student" or "teacher" }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FinalFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (finalFiltersUpdating || !IsLoaded) return;
        FinalRefreshHistoryRows();
        Render();
    }

    // Keep the bound rows as real Entry objects, in source order, while applying the local
    // owner/subject/stage/topic predicates. Selection and an unfinished chat draft stay untouched.
    private void FinalRefreshHistoryRows()
    {
        if (History == null) return;
        var previous = History.SelectedItem;
        var wasRebinding = finalRebindingHistory;
        finalRebindingHistory = true;
        try
        {
            var desired = entries.Where(FinalFilterEntry).ToList();
            for (var i = finalVisibleEntries.Count - 1; i >= 0; i--)
                if (!desired.Contains(finalVisibleEntries[i])) finalVisibleEntries.RemoveAt(i);
            for (var i = 0; i < desired.Count; i++)
            {
                if (i < finalVisibleEntries.Count && ReferenceEquals(finalVisibleEntries[i], desired[i])) continue;
                var existing = finalVisibleEntries.IndexOf(desired[i]);
                if (existing >= 0) finalVisibleEntries.Move(existing, i);
                else finalVisibleEntries.Insert(i, desired[i]);
            }
            if (previous != null && finalVisibleEntries.Contains(previous)) History.SelectedItem = previous;
        }
        finally { finalRebindingHistory = wasRebinding; }
    }

    internal void FinalApplySessionSummary(Entry entry, StudioSessionSummary? summary)
    {
        if (summary == null) return;
        if (entry.Owner is not ("student" or "teacher")) return;
        entry.SetSidebarMeta(summary.Subject, summary.Stage, summary.Topic);
        if (!string.IsNullOrWhiteSpace(summary.Title)) entry.Rename(summary.Title);
        entry.RefreshSidebarActions();
        if (IsLoaded) FinalPopulateFilters();
    }

    private static string FinalAutoTitle(bool teacher, string subject, string stage, string topic)
    {
        subject = string.IsNullOrWhiteSpace(subject) ? (teacher ? "未分类" : "综合") : subject.Trim();
        stage = string.IsNullOrWhiteSpace(stage) ? "未设置" : stage.Trim();
        topic = string.IsNullOrWhiteSpace(topic) ? (teacher ? "未命名课题" : "未分类") : topic.Trim();
        return teacher ? $"{subject} · {stage} · {topic}" : $"{subject} · {topic}";
    }

    private bool FinalEditingLink(out Phase2EntryLink? link)
    {
        link = null;
        if (finalMetaEditingEntry is not { } entry || !AccountCurrent || entry.Owner != activeAccount ||
            entry.Dropped || entry.Owner is not ("student" or "teacher") || service.Offline) return false;
        if (!phase2EntryLinks.TryGetValue(entry, out link) || !link.StudioBacked || link.Deleted ||
            string.IsNullOrWhiteSpace(link.SessionId)) return false;
        return true;
    }

    private void FinalEditMetaClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry || entry.Owner is not ("student" or "teacher")) return;
        var teacher = entry.Owner == "teacher";
        finalMetaEditingEntry = entry;
        finalMetaSaving = false;
        var linked = FinalEditingLink(out _);
        FinalMetaSubjectLabel.Text = teacher ? "学科" : "主学科";
        FinalMetaStageLabel.Text = "学段 / 年级";
        FinalMetaStageLabel.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
        FinalMetaStageBox.Visibility = teacher ? Visibility.Visible : Visibility.Collapsed;
        FinalMetaTopicLabel.Text = teacher ? "课题" : "知识点";
        FinalMetaSubjectBox.Text = string.IsNullOrWhiteSpace(entry.SidebarSubject)
            ? (teacher ? "未分类" : "综合") : entry.SidebarSubject.Trim();
        FinalMetaStageBox.Text = string.IsNullOrWhiteSpace(entry.SidebarStage) ? "未设置" : entry.SidebarStage.Trim();
        FinalMetaTopicBox.Text = string.IsNullOrWhiteSpace(entry.SidebarTopic)
            ? (teacher ? "未命名课题" : "未分类") : entry.SidebarTopic.Trim();
        FinalMetaStatus.Text = linked ? "" : service.Offline
            ? "当前为离线模式，连接本地服务后才能编辑分类；已填写内容不会发送。"
            : "当前会话尚未保存到本地加密历史，完成首轮保存后可编辑分类。";
        FinalMetaSaveButton.IsEnabled = linked && !finalMetaSaving;
        FinalMetaPanel.Visibility = Visibility.Visible;
        if (linked) FinalMetaSubjectBox.Focus();
    }

    private void FinalMetaCancelClick(object sender, RoutedEventArgs e)
    {
        if (finalMetaSaving) return;
        FinalMetaPanel.Visibility = Visibility.Collapsed;
        FinalMetaStatus.Text = "";
        finalMetaEditingEntry = null;
    }

    private static string FinalFailureText(Exception ex)
    {
        var text = (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length > 180) text = text[..180] + "…";
        return text.Length > 0 ? text : "本地服务暂时不可用";
    }

    private async void FinalMetaSaveClick(object sender, RoutedEventArgs e)
    {
        if (finalMetaSaving || finalMetaEditingEntry is not { } entry || !ReferenceEquals(Selected, entry)) return;
        if (!FinalEditingLink(out var link) || link == null || phase2EntryLinks.TryGetValue(entry, out var latest) && latest != link)
        {
            FinalMetaStatus.Text = "当前会话未绑定本地加密记录，输入已保留；请完成首轮保存后重试。";
            return;
        }
        var sessionId = link.SessionId;
        var teacher = entry.Owner == "teacher";
        var subject = FinalMetaSubjectBox.Text.Trim();
        var stage = teacher ? FinalMetaStageBox.Text.Trim() : "";
        var topic = FinalMetaTopicBox.Text.Trim();
        subject = string.IsNullOrWhiteSpace(subject) ? (teacher ? "未分类" : "综合") : subject;
        stage = string.IsNullOrWhiteSpace(stage) ? "未设置" : stage;
        topic = string.IsNullOrWhiteSpace(topic) ? (teacher ? "未命名课题" : "未分类") : topic;
        var oldAutoTitle = FinalAutoTitle(teacher, entry.SidebarSubject, entry.SidebarStage, entry.SidebarTopic);
        var titleWasAutomatic = string.Equals(entry.Title, oldAutoTitle, StringComparison.Ordinal);
        var fields = new Dictionary<string, object?>
        {
            ["subject"] = subject,
            ["topic"] = topic
        };
        if (teacher) fields["stage"] = stage;
        if (titleWasAutomatic)
        {
            var newTitle = FinalAutoTitle(teacher, subject, stage, topic);
            if (newTitle.Length > 80) newTitle = newTitle[..80];
            fields["title"] = newTitle;
        }

        finalMetaSaving = true;
        FinalMetaSaveButton.IsEnabled = false;
        FinalMetaStatus.Text = "正在保存到本地加密会话，不发送给模型…";
        try
        {
            var response = await Phase2Studio.PatchSessionAsync(sessionId, fields, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (!AccountCurrent || entry.Owner != activeAccount || entry.Dropped) return;
            if (response?.Session is not { } saved)
                throw new ServiceError("未返回已保存的会话分类，请重试。");
            FinalApplySessionSummary(entry, saved);
            FinalPopulateFilters();
            FinalMetaPanel.Visibility = Visibility.Collapsed;
            FinalMetaStatus.Text = "";
            finalMetaEditingEntry = null;
            if (ReferenceEquals(Selected, entry)) Render();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested && finalMetaEditingEntry == entry)
            {
                FinalMetaStatus.Text = "保存失败，输入已保留，可重试：" + FinalFailureText(ex);
                FinalMetaSubjectBox.Text = subject;
                FinalMetaStageBox.Text = stage;
                FinalMetaTopicBox.Text = topic;
            }
        }
        finally
        {
            finalMetaSaving = false;
            if (FinalMetaSaveButton != null)
                FinalMetaSaveButton.IsEnabled = finalMetaEditingEntry != null && FinalEditingLink(out _);
        }
    }

    private void FinalExpandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Entry entry }) return;
        e.Handled = true;
        entry.ToggleSidebarExpanded();
    }

    private void FinalActionClick(object sender, RoutedEventArgs e)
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
        Dispatcher.BeginInvoke(new Action(() => FinalRevealMessage(entry, message)), DispatcherPriority.Loaded);
    }

    private void FinalRevealMessage(Entry entry, ChatMessage message)
    {
        if (!ReferenceEquals(Selected, entry) || !entry.Messages.Contains(message)) return;
        FinalClearLocated();
        ConversationList.UpdateLayout();
        if (ConversationList.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement container)
        {
            container.BringIntoView();
            // The container may be just outside the viewport; complete the scroll before the cue.
            ConversationScroll.UpdateLayout();
        }
        message.IsLocated = true;
        finalLocatedMessage = message;
        finalHighlightTimer.Start();
    }

    private void FinalClearLocated()
    {
        if (finalHighlightTimer.IsEnabled) finalHighlightTimer.Stop();
        if (finalLocatedMessage != null) finalLocatedMessage.IsLocated = false;
        finalLocatedMessage = null;
    }

    private void FinalHighlightTimerTick(object? sender, EventArgs e) => FinalClearLocated();

    private async void FinalLoadMoreClick(object sender, RoutedEventArgs e)
    {
        if (finalLoadingMore || !AccountCurrent || activeAccount is not ("student" or "teacher") ||
            finalPendingOwner != activeAccount || finalPendingSessions.Count == 0) return;
        var key = activeAccount;
        var epoch = phase2HistoryEpoch;
        var ct = lifetime.Token;
        finalLoadingMore = true;
        FinalUpdateLoadMoreUi();
        var hydrated = 0;
        try
        {
            while (hydrated < 40 && finalPendingSessions.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
                var summary = finalPendingSessions[0];
                if (string.IsNullOrWhiteSpace(summary.Id))
                {
                    finalPendingSessions.RemoveAt(0);
                    continue;
                }
                var alreadyBound = entries.Any(x => x.Owner == key && !x.Dropped &&
                    phase2EntryLinks.TryGetValue(x, out var existing) &&
                    existing.SessionId.Length > 0 && existing.SessionId == summary.Id);
                if (alreadyBound)
                {
                    finalPendingSessions.RemoveAt(0);
                    continue;
                }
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
                if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
                finalPendingSessions.RemoveAt(0);
                if (allTurns.Count == 0) continue;
                allTurns = allTurns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                var entry = Phase2HydrateEntry(summary, allTurns, key);
                if (entry == null) continue;
                entries.Add(entry);
                hydrated++;
                FinalUpdateLoadMoreUi();
            }
            if (epoch != phase2HistoryEpoch || !AccountCurrent || key != activeAccount) return;
            if (hydrated > 0)
            {
                FinalPopulateFilters();
                Render();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ServiceError) { }
        catch (Exception) { }
        finally
        {
            if (epoch == phase2HistoryEpoch)
            {
                finalLoadingMore = false;
                FinalUpdateLoadMoreUi();
            }
        }
    }
}
