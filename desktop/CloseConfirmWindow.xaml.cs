using System.Windows;

namespace FinEduApp;

public partial class CloseConfirmWindow : Window
{
    internal enum CloseChoice
    {
        Dismiss,
        MinimizeToTray,
        StopAndExit,
    }

    internal CloseChoice Choice { get; private set; } = CloseChoice.Dismiss;

    internal CloseConfirmWindow(IReadOnlyList<string> runningTasks)
    {
        InitializeComponent();
        Motion.RevealWindow(this);
        var count = runningTasks?.Count ?? 0;
        Headline.Text = $"还有 {count} 个 AI 任务正在生成";
        var lines = new List<string>();
        if (runningTasks != null)
        {
            for (var i = 0; i < runningTasks.Count && i < 4; i++) lines.Add("· " + runningTasks[i]);
            if (count > 4) lines.Add($"· 以及另外 {count - 4} 个任务");
        }
        TaskList.Text = string.Join("\n", lines);
        TaskList.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => MinimizeButton.Focus();
    }

    private void MinimizeClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.MinimizeToTray;
        DialogResult = true;
    }

    private void StopClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.StopAndExit;
        DialogResult = true;
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.Dismiss;
        DialogResult = false;
    }
}
