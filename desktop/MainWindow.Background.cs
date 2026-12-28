using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>One finished task waiting to be announced, kept until it is shown or the account resets.</summary>
internal sealed record BackgroundNotice(string Source, string Title, bool IsError, string RecordId, string StageKey);

public partial class MainWindow
{
    private TrayIcon? trayIcon;
    private bool exiting;
    private bool closePromptOpen;
    private readonly List<BackgroundNotice> pendingNotices = [];
    private readonly Queue<BackgroundNotice> noticeQueue = new();
    private DispatcherTimer? noticeTimer;
    private BackgroundNotice? activeNotice;

    /// <summary>Number of workbench tasks still generating, across all four workbench pages.</summary>
    internal int RunningBackgroundTaskCount => CollectRunningTasks().Count;

    internal IReadOnlyList<string> RunningBackgroundTaskLabels => CollectRunningTasks();

    internal TrayIcon? Tray => trayIcon;

    internal bool Exiting => exiting;

    internal int PendingNoticeCount => pendingNotices.Count;

    internal bool NoticeVisible => BackgroundNotice.Visibility == Visibility.Visible;

    internal string ActiveNoticeTitle => activeNotice?.Title ?? string.Empty;

    private List<string> CollectRunningTasks()
    {
        var labels = new List<string>();
        if (PracticeLoop.IsGenerating) labels.Add(PracticeLoop.GeneratingLabel);
        if (TeachingDesk.IsGenerating) labels.Add(TeachingDesk.GeneratingLabel);
        if (ExerciseGenerator.IsGenerating) labels.Add(ExerciseGenerator.GeneratingLabel);
        if (ReviewGenerator.IsGenerating) labels.Add(ReviewGenerator.GeneratingLabel);
        if (CoachHome.IsGenerating) labels.Add(CoachHome.GeneratingLabel);
        return labels;
    }

    private void InitBackgroundTasks()
    {
        Closing += OnWindowClosing;
        PracticeLoop.BackgroundChanged += OnBackgroundChanged;
        TeachingDesk.BackgroundChanged += OnBackgroundChanged;
        ExerciseGenerator.BackgroundChanged += OnBackgroundChanged;
        ReviewGenerator.BackgroundChanged += OnBackgroundChanged;
        CoachHome.BackgroundChanged += OnBackgroundChanged;
        PracticeLoop.TaskCompleted += OnBackgroundTaskCompleted;
        TeachingDesk.TaskCompleted += OnBackgroundTaskCompleted;
        ExerciseGenerator.TaskCompleted += OnBackgroundTaskCompleted;
        ReviewGenerator.TaskCompleted += OnBackgroundTaskCompleted;
        CoachHome.TaskCompleted += OnBackgroundTaskCompleted;
        noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        noticeTimer.Tick += (_, _) => DismissNotice();
        BackgroundNotice.Visibility = Visibility.Collapsed;
        Motion.OnShow(Motion.Reveal, 10, BackgroundNotice);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) ShowPendingNotices();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) Dispatcher.BeginInvoke(new Action(ShowPendingNotices));
        };
    }

    /// <summary>Account switch or logout: notices from the previous account must never surface.</summary>
    internal void ResetBackgroundNotices()
    {
        noticeTimer?.Stop();
        activeNotice = null;
        noticeQueue.Clear();
        pendingNotices.Clear();
        if (BackgroundNotice != null) BackgroundNotice.Visibility = Visibility.Collapsed;
    }

    private void OnBackgroundChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnBackgroundChanged));
            return;
        }
        if (trayIcon is { Visible: true }) trayIcon.UpdateTooltip(TrayTooltip());
    }

    private string TrayTooltip()
    {
        var count = CollectRunningTasks().Count;
        return count == 0 ? "FinEdu · 没有正在生成的任务" : $"FinEdu · 正在后台生成 {count} 个任务";
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        // Closing the application is also an explicit discard decision for an unsaved teacher
        // outcome draft. Ask first; saved versions and retryable edits stay intact until confirmed.
        if (TeachingDesk.HasUnsavedOutcomeDraft && !teachingExitConfirmed)
        {
            e.Cancel = true;
            if (closePromptOpen) return;
            closePromptOpen = true;
            try
            {
                var leave = MessageBox.Show(this,
                    "「成果与版本」还有尚未保存成功的修改。现在退出会放弃这份未保存草稿；已保存的成果版本不受影响。\n\n仍要退出吗？可先取消并回到教师工作台重试保存。",
                    "成果草稿尚未保存", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (leave != MessageBoxResult.Yes) return;
                teachingExitConfirmed = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { Close(); }
                    finally { teachingExitConfirmed = false; }
                }));
            }
            finally
            {
                closePromptOpen = false;
            }
            return;
        }
        // A dirty notebook edit needs an explicit Continue / Save and leave / Discard choice.
        // Never silently discard it; after a successful save/discard the normal close flow runs.
        if (NotebookHasUnsavedEdit && !notebookExitPrepared)
        {
            e.Cancel = true;
            if (!notebookExitPreparing) _ = PrepareNotebookExitAsync();
            return;
        }
        var running = CollectRunningTasks();
        if (running.Count == 0) return;
        e.Cancel = true;
        if (closePromptOpen) return;
        closePromptOpen = true;
        try
        {
            var prompt = new CloseConfirmWindow(running) { Owner = this };
            prompt.ShowDialog();
            switch (prompt.Choice)
            {
                case CloseConfirmWindow.CloseChoice.MinimizeToTray:
                    MinimizeToTray();
                    break;
                case CloseConfirmWindow.CloseChoice.StopAndExit:
                    _ = StopBackgroundAndExitAsync();
                    break;
            }
        }
        finally
        {
            closePromptOpen = false;
        }
    }

    private bool notebookExitPrepared;
    private bool notebookExitPreparing;
    private bool teachingExitConfirmed;

    private async Task PrepareNotebookExitAsync()
    {
        if (notebookExitPreparing) return;
        notebookExitPreparing = true;
        try
        {
            if (NotebookHasUnsavedEdit && !await TryPrepareNotebookLeaveAsync()) return;
            notebookExitPrepared = true;
            Close();
        }
        finally
        {
            notebookExitPreparing = false;
            notebookExitPrepared = false;
        }
    }

    /// <summary>Hide to the notification area while the tasks keep polling and saving in the background.</summary>
    private void MinimizeToTray()
    {
        trayIcon ??= new TrayIcon();
        trayIcon.ShowRequested -= RestoreFromTray;
        trayIcon.ShowRequested += RestoreFromTray;
        trayIcon.ExitRequested -= OnTrayExit;
        trayIcon.ExitRequested += OnTrayExit;
        trayIcon.EnsureVisible(TrayTooltip());
        Hide();
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        ShowPendingNotices();
    }

    private void OnTrayExit()
    {
        if (closePromptOpen || exiting) return;
        RestoreFromTray();
        Close();
    }

    private async Task StopBackgroundAndExitAsync()
    {
        if (!notebookExitPrepared && NotebookHasUnsavedEdit)
        {
            if (!await TryPrepareNotebookLeaveAsync()) return;
            notebookExitPrepared = true;
        }
        var cancellations = new List<Task>();
        if (PracticeLoop.IsGenerating) cancellations.Add(PracticeLoop.CancelBackground());
        if (TeachingDesk.IsGenerating) cancellations.Add(TeachingDesk.CancelBackground());
        if (ExerciseGenerator.IsGenerating) cancellations.Add(ExerciseGenerator.CancelBackground());
        if (ReviewGenerator.IsGenerating) cancellations.Add(ReviewGenerator.CancelBackground());
        if (CoachHome.IsGenerating) cancellations.Add(CoachHome.CancelBackground());
        try
        {
            await Task.WhenAll(cancellations).WaitAsync(TimeSpan.FromMilliseconds(1200));
        }
        catch
        {
            // Stopping is best effort: exit proceeds even if a backend call is slow or already gone.
        }
        exiting = true;
        Close();
    }

    private void OnBackgroundTaskCompleted(string source, string title, bool isError, string recordId, string stageKey)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnBackgroundTaskCompleted(source, title, isError, recordId, stageKey)));
            return;
        }
        if (exiting) return;
        var notice = new BackgroundNotice(source, title, isError, recordId, stageKey);
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            noticeQueue.Enqueue(notice);
            if (activeNotice == null) ShowNextNotice();
        }
        else
        {
            pendingNotices.Add(notice);
            trayIcon?.UpdateTooltip(TrayTooltip());
            trayIcon?.Balloon("FinEdu", $"{title}；点击托盘图标查看。");
        }
    }

    private void ShowPendingNotices()
    {
        if (pendingNotices.Count == 0) return;
        foreach (var notice in pendingNotices) noticeQueue.Enqueue(notice);
        pendingNotices.Clear();
        if (activeNotice == null) ShowNextNotice();
    }

    private void ShowNextNotice()
    {
        if (activeNotice != null || noticeQueue.Count == 0) return;
        var notice = noticeQueue.Dequeue();
        activeNotice = notice;
        BackgroundNoticeTitle.Text = notice.Title;
        BackgroundNoticeDetail.Text = notice.IsError
            ? "任务没有完成，点「查看」回到原任务看看原因。"
            : "结果已保存，点「查看结果」回到原任务。";
        BackgroundNoticeIcon.Text = notice.IsError ? "\uE7BA" : "\uE73E";
        BackgroundNoticeAction.Content = notice.IsError ? "查看" : "查看结果";
        BackgroundNotice.Visibility = Visibility.Visible;
        noticeTimer?.Stop();
        noticeTimer?.Start();
    }

    private void DismissNotice()
    {
        noticeTimer?.Stop();
        BackgroundNotice.Visibility = Visibility.Collapsed;
        activeNotice = null;
        if (noticeQueue.Count > 0) ShowNextNotice();
    }

    private void BackgroundNoticeActionClick(object sender, RoutedEventArgs e)
    {
        var notice = activeNotice;
        DismissNotice();
        if (notice != null) OpenNoticeTarget(notice);
    }

    private void BackgroundNoticeCloseClick(object sender, RoutedEventArgs e) => DismissNotice();

    /// <summary>Take the user back to the page and record that produced the notice.</summary>
    private void OpenNoticeTarget(BackgroundNotice notice)
    {
        if (!AccountCurrent || service.Offline) return;
        switch (notice.Source)
        {
            case "practice":
                if (!ActiveStudent) return;
                ClosePermissions();
                CloseUsagePopup();
                DismissSelection();
                Sharing.Close();
                Archive.Close();
                CoachHome.Close();
                Textbook.Close();
                TeachingDesk.Close();
                ExerciseGenerator.Close();
                ReviewGenerator.Close();
                PracticeLoop.Open(service, lifetime.Token, selectedModel?.Id, selectedEffort, notice.RecordId);
                EnterPage(PracticeLoop);
                break;
            case "variant":
                if (!ActiveStudent) return;
                OpenCoachHomeTab("today");
                break;
            case "student-review":
                if (!ActiveStudent) return;
                ClosePermissions();
                CloseUsagePopup();
                DismissSelection();
                Sharing.Close();
                Archive.Close();
                CoachHome.Close();
                Textbook.Close();
                TeachingDesk.Close();
                ExerciseGenerator.Close();
                PracticeLoop.Close();
                ReviewGenerator.Open(service, lifetime.Token, "review", selectedModel?.Id, selectedEffort,
                    notice.RecordId, false, student: true);
                EnterPage(ReviewGenerator);
                break;
            case "teaching":
            case "exercise":
            case "review":
                if (!teacher) return;
                OpenTeachingStage(notice.Source == "teaching" ? notice.StageKey : notice.Source, notice.RecordId);
                break;
        }
    }
}
