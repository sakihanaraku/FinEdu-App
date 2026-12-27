using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FinEduApp;

public partial class MainWindow
{
    private bool pomodoroPositioned;

    private void InitPomodoro()
    {
        var settings = PomodoroSettings.Load();
        Pomodoro.Configure(settings);
        ApplyPomodoroEnabled(settings.Enabled);
        Pomodoro.CloseRequested += PomodoroCloseRequested;
        Deactivated += (_, _) => Pomodoro.CancelDrag();
        PomodoroLayer.SizeChanged += (_, _) => PositionPomodoro();
        Loaded += (_, _) => PositionPomodoro();
    }

    private void PositionPomodoro()
    {
        if (Pomodoro.Visibility != Visibility.Visible || PomodoroLayer.ActualWidth <= 0 || PomodoroLayer.ActualHeight <= 0)
            return;
        if (!pomodoroPositioned)
        {
            Pomodoro.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = Pomodoro.DesiredSize.Width;
            var workspaceRight = PomodoroLayer.ActualWidth - 24d;
            try
            {
                var origin = WorkspaceHost.TranslatePoint(new Point(WorkspaceHost.ActualWidth, 0), PomodoroLayer);
                if (origin.X > width + 20) workspaceRight = origin.X;
            }
            catch (InvalidOperationException) { /* not yet connected to presentation source */ }
            Canvas.SetLeft(Pomodoro, Math.Max(12, workspaceRight - width - 24));
            Canvas.SetTop(Pomodoro, 62);
            pomodoroPositioned = true;
        }
        Pomodoro.ClampToParent();
    }

    private void ApplyPomodoroEnabled(bool enabled)
    {
        Pomodoro.SetFloatingVisible(enabled);
        if (enabled) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(PositionPomodoro));
        AppPomodoroMenuItem.IsChecked = enabled;
        AppPomodoroMenuItem.InputGestureText = enabled ? "✓" : "";
    }

    internal bool SetPomodoroEnabled(bool enabled, bool showError = true)
    {
        try
        {
            (PomodoroSettings.Load() with { Enabled = enabled }).Save();
            ApplyPomodoroEnabled(enabled);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            var saved = PomodoroSettings.Load().Enabled;
            ApplyPomodoroEnabled(saved);
            if (showError)
                MessageBox.Show(this, "无法保存番茄时钟悬浮窗设置，请检查本机数据目录。", "番茄时钟",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void ApplyPomodoroSetting(bool enabled) => ApplyPomodoroEnabled(enabled);

    private void PomodoroCloseRequested() => SetPomodoroEnabled(false);

    private void TopBarPomodoroClick(object sender, RoutedEventArgs e)
    {
        var enabled = AppPomodoroMenuItem.IsChecked;
        SetPomodoroEnabled(enabled);
    }
}
