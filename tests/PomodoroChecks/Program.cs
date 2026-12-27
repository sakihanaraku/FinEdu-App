using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FinEduApp;
using FinEduTests;

namespace PomodoroChecks;

internal static class Program
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string ShotDir => Path.Combine(RepoRoot, ".runtime", "PomodoroChecks");
    private static readonly List<string> failures = new();
    private static int passed;
    private static Window shell = null!;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Directory.CreateDirectory(ShotDir);
        try
        {
            using var profile = new TestProfile();
            Motion.Install();
            Motion.AnimationOverride = false;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            app.Resources = LoadResources();
            shell = new Window
            {
                Width = 1000, Height = 720, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -8000, Top = -8000, ShowInTaskbar = false, ShowActivated = false
            };
            shell.Show();
            Pump(60);

            Test("settings default, clamp, round-trip and corruption fallback", SettingsChecks);
            Test("clock auto-cycles phases and keeps running", ClockChecks);
            Test("widget auto-cycles with rest/focus reminders plus input, presets, collapse and drag", WidgetChecks);
            Test("widget press-drag releases mouse capture on every exit path", PressDragChecks);
            Test("settings general page Pomodoro toggle persists and raises event", SettingsWindowChecks);
            Test("main window in-app overlay, close button and app menu stay in sync", MainWindowOverlayChecks);

            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failures.Add("harness");
        }

        Console.WriteLine();
        Console.WriteLine($"PomodoroChecks: {passed} passed, {failures.Count} failed");
        if (failures.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failures));
            return 1;
        }
        Console.WriteLine("Screenshots: " + ShotDir);
        return 0;
    }

    private static void SettingsChecks()
    {
        var defaults = new PomodoroSettings();
        Assert(defaults.Enabled && defaults.FocusMinutes == 25 && defaults.ShortBreakMinutes == 5 && defaults.LongBreakMinutes == 15,
            "defaults should be enabled with 25/5/15");

        (PomodoroSettings.Load() with { Enabled = true, FocusMinutes = 40, ShortBreakMinutes = 7, LongBreakMinutes = 20 }).Save();
        var loaded = PomodoroSettings.Load();
        Assert(loaded is { Enabled: true, FocusMinutes: 40, ShortBreakMinutes: 7, LongBreakMinutes: 20 }, "round trip failed");

        File.WriteAllText(PomodoroSettings.FilePath, "{\"Enabled\":true,\"FocusMinutes\":999,\"ShortBreakMinutes\":0,\"LongBreakMinutes\":-4}");
        var clamped = PomodoroSettings.Load();
        Assert(clamped is { Enabled: true, FocusMinutes: 120, ShortBreakMinutes: 1, LongBreakMinutes: 1 }, "out-of-range values not clamped");

        File.WriteAllText(PomodoroSettings.FilePath, "{not-json");
        Assert(PomodoroSettings.Load() == defaults, "damaged json should fall back to defaults");
    }

    private static void ClockChecks()
    {
        var clock = new PomodoroClock(new PomodoroSettings(true, 2, 1, 3));
        Assert(PomodoroClock.Format(clock.Remaining) == "02:00", "initial format");
        clock.Start();
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert(clock.IsRunning && clock.Remaining == TimeSpan.FromSeconds(90), "running advance");
        clock.Pause();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert(!clock.IsRunning && clock.Remaining == TimeSpan.FromSeconds(90), "paused timer must not advance");

        clock.Start();
        Assert(clock.Advance(TimeSpan.FromSeconds(90)) is { Count: 1 } first && first[0] == PomodoroPhase.Focus,
            "focus should finish and report completion");
        Assert(clock is { Phase: PomodoroPhase.ShortBreak, IsRunning: true } && clock.Remaining == TimeSpan.FromMinutes(1),
            "first focus must auto-enter short break and keep running");

        // A single large advance carries leftover time across short break into the next focus automatically.
        Assert(clock.Advance(TimeSpan.FromSeconds(70)) is { Count: >= 1 }, "break should auto-finish during advance");
        Assert(clock.Phase == PomodoroPhase.Focus && clock.IsRunning &&
               Math.Abs((clock.Remaining - TimeSpan.FromSeconds(110)).TotalSeconds) < 0.01,
            $"after break finishes, focus auto-starts with remaining 110s, got {clock.Remaining}");

        Assert(clock.CompletedFocusCount == 1, "only one focus completed so far");

        // Clean four-focus cycle from a fresh clock: 1..3 -> short break, 4 -> long break, all auto-running.
        var cycle = new PomodoroClock(new PomodoroSettings(true, 2, 1, 3));
        cycle.Start();
        for (var i = 1; i <= 4; i++)
        {
            Assert(cycle.Advance(TimeSpan.FromMinutes(2)) is { Count: 1 }, $"focus {i} should complete");
            var expected = i == 4 ? PomodoroPhase.LongBreak : PomodoroPhase.ShortBreak;
            Assert(cycle.Phase == expected && cycle.IsRunning, $"after {i} focuses expected auto-running {expected}, got {cycle.Phase}");
            // Finish the break too so the cycle returns to focus on its own.
            Assert(cycle.Advance(cycle.Remaining) is { Count: 1 }, $"break after focus {i} should complete");
            Assert(cycle.Phase == PomodoroPhase.Focus && cycle.IsRunning, $"after break {i} must auto-start next focus");
        }
        // Above ended with 4 focuses having entered and finished a long break, then restarted focus.
        Assert(cycle.CompletedFocusCount == 4, $"expected 4 completed focuses, got {cycle.CompletedFocusCount}");
        // Large jump spanning multiple full cycles (e.g. laptop sleep) keeps timer running in a valid phase.
        cycle.Advance(TimeSpan.FromHours(5));
        Assert(cycle.IsRunning && cycle.Remaining > TimeSpan.Zero && cycle.CompletedFocusCount > 4,
            "multi-hour sleep/wake jump still leaves timer running in a valid phase");

        clock.SwitchPhase(PomodoroPhase.Focus);
        clock.SetMinutes(PomodoroPhase.Focus, 0);
        Assert(clock.Duration == TimeSpan.FromMinutes(1) && clock.Remaining == TimeSpan.FromMinutes(1), "minimum focus clamp");
        Assert(PomodoroClock.Format(TimeSpan.FromSeconds(60.2)) == "01:01", "partial seconds round up");
    }

    private static void WidgetChecks()
    {
        new PomodoroSettings(true, 25, 5, 15).Save();
        var host = new Canvas { Width = 960, Height = 680 };
        var widget = new PomodoroWidget();
        host.Children.Add(widget);
        shell.Content = host;
        Canvas.SetLeft(widget, 40);
        Canvas.SetTop(widget, 70);
        widget.Configure(new PomodoroSettings(true, 25, 5, 15));
        widget.SetFloatingVisible(true);
        widget.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        widget.Arrange(new Rect(40, 70, widget.DesiredSize.Width, widget.DesiredSize.Height));
        host.Measure(new Size(960, 680));
        host.Arrange(new Rect(0, 0, 960, 680));
        Pump(80);

        var time = (TextBlock)widget.FindName("TimeText");
        var box = (TextBox)widget.FindName("MinutesBox");
        var feedback = (TextBlock)widget.FindName("FeedbackText");
        Assert(time.Text == "25:00", "initial widget time should be 25:00");

        Click(widget, "PlusButton");
        Assert(time.Text == "26:00" && PomodoroSettings.Load().FocusMinutes == 26, "plus button should add and persist 1 minute");

        box.Text = "45";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "45:00" && PomodoroSettings.Load().FocusMinutes == 45, "manual minute entry should apply on lost focus");

        box.Text = "999";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "45:00" && box.Text == "45" && feedback.Visibility == Visibility.Visible, "invalid input should revert and explain");

        Click(widget, "Preset2"); // 45 -> 45; preset 1 is 25
        Click(widget, "Preset1");
        Assert(time.Text == "25:00", "preset 25 minutes should reset active duration");

        Click(widget, "StartPauseButton");
        Assert(((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停", "start button switches to pause");
        widget.AdvanceForTesting(TimeSpan.FromMinutes(10));
        Assert(time.Text == "15:00", "advance after start should count down");

        Click(widget, "CollapseButton");
        Assert(((StackPanel)widget.FindName("BodyPanel")).Visibility == Visibility.Collapsed &&
               ((TextBlock)widget.FindName("CompactTimeText")).Visibility == Visibility.Visible &&
               ((TextBlock)widget.FindName("CompactTimeText")).Text == "15:00", "collapse keeps a compact live readout");

        SaveShot(widget, "pomodoro-collapsed.png");
        Click(widget, "CollapseButton");
        widget.AdvanceForTesting(TimeSpan.FromMinutes(15));
        Assert(time.Text == "05:00" && feedback.Text.Contains("专注完成") && feedback.Text.Contains("自动开始"),
            "finishing focus auto-starts short break with reminder");
        Assert(((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停" &&
               ((TextBlock)widget.FindName("PhaseLabel")).Text.Contains("短休息"),
            "short break runs automatically without user confirmation");
        SaveShot(widget, "pomodoro-expanded.png");

        // Break ends -> focus starts automatically, still without touching the mouse.
        widget.AdvanceForTesting(TimeSpan.FromMinutes(5));
        Assert(time.Text == "25:00" && feedback.Text.Contains("休息结束") && feedback.Text.Contains("自动开始"),
            "finishing short break auto-starts next focus with reminder");
        Assert(((TextBlock)widget.FindName("PhaseLabel")).Text.Contains("专注") &&
               ((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停",
            "next focus runs automatically");

        // Manual mode switch while running keeps auto loop going; changing minutes while running also continues.
        Click(widget, "ShortBreakModeButton");
        Assert(time.Text == "05:00" && ((TextBlock)widget.FindName("RangeHint")).Text.Contains("1–60"), "short break mode button");
        Assert(((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停", "manual switch keeps running state");
        box.Text = "7";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "07:00" && PomodoroSettings.Load().ShortBreakMinutes == 7 &&
               ((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停",
            "editing active duration while running applies new duration and keeps auto timer running");

        widget.MoveForTesting(-500, -500);
        Assert(Canvas.GetLeft(widget) >= 10 && Canvas.GetTop(widget) >= 64, "drag position should stay clear of caption and edges");
        widget.MoveForTesting(5000, 5000);
        widget.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert(Canvas.GetLeft(widget) + widget.DesiredSize.Width <= 960 && Canvas.GetTop(widget) + widget.DesiredSize.Height <= 680,
            "widget should clamp to bottom-right of host");
        widget.Shutdown();
        shell.Content = null;
    }

    private static void PressDragChecks()
    {
        new PomodoroSettings(true, 25, 5, 15).Save();
        var host = new Canvas { Width = 960, Height = 680 };
        var widget = new PomodoroWidget();
        host.Children.Add(widget);
        shell.Content = host;
        Canvas.SetLeft(widget, 120);
        Canvas.SetTop(widget, 100);
        widget.Configure(new PomodoroSettings(true, 25, 5, 15));
        widget.SetFloatingVisible(true);
        host.Measure(new Size(960, 680));
        host.Arrange(new Rect(0, 0, 960, 680));
        widget.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        widget.Arrange(new Rect(120, 100, widget.DesiredSize.Width, widget.DesiredSize.Height));
        Pump(60);

        var header = (Grid)widget.FindName("DragHeader");
        MouseButtonEventArgs Down() => new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        MouseButtonEventArgs Up() => new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.MouseLeftButtonUpEvent };

        try
        {
            // 1. Pressing the header enters drag immediately; mouse-up on root releases everything.
            header.RaiseEvent(Down());
            Assert(widget.IsDraggingForTesting, "pressing the header must start drag immediately");
            widget.RaiseEvent(Up());
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting,
                "mouse-up cancels press-drag and leaves no capture");

            // 2. Active drag moves smoothly and releases even when mouse-up targets the widget root
            //    (the exact case that used to strand capture on the old card).
            Assert(widget.BeginDragForTesting(new Point(180, 115)), "press-drag should enter dragging state");
            Assert(widget.IsDraggingForTesting, "widget reports active drag");
            widget.MoveDragForTesting(new Point(260, 185));
            Assert(Math.Abs(Canvas.GetLeft(widget) - 200) < 0.5 && Math.Abs(Canvas.GetTop(widget) - 170) < 0.5,
                $"drag moved to {Canvas.GetLeft(widget)},{Canvas.GetTop(widget)}, expected 200,170");

            widget.RaiseEvent(Up());
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting &&
                   !widget.IsMouseCaptured && Mouse.Captured is null,
                "release after drag clears dragging flag and all mouse capture");

            // 3. External capture loss (Alt-Tab / window switch) resets state; subsequent moves never move the card.
            Assert(widget.BeginDragForTesting(new Point(260, 185)), "second drag starts");
            header.ReleaseMouseCapture();
            Pump(20);
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting,
                "losing capture externally resets dragging state");
            var settledLeft = Canvas.GetLeft(widget);
            widget.MoveDragForTesting(new Point(500, 400));
            Assert(Math.Abs(Canvas.GetLeft(widget) - settledLeft) < 0.01, "moves after capture loss cannot drag the card");

            // 4. Deactivation / close cancels an active drag; controls work immediately afterwards.
            Assert(widget.BeginDragForTesting(new Point(230, 150)), "third drag starts");
            widget.CancelDrag();
            widget.SetFloatingVisible(false);
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting && widget.Visibility == Visibility.Collapsed,
                "hiding floating window cancels drag and capture");
            widget.SetFloatingVisible(true);
            Click(widget, "StartPauseButton");
            Assert(((Button)widget.FindName("StartPauseButton")).Content.ToString() == "暂停",
                "controls respond immediately after dragging without switching windows");
        }
        finally
        {
            widget.CancelDrag();
            widget.Shutdown();
            shell.Content = null;
        }
    }

    private static void SettingsWindowChecks()
    {
        new PomodoroSettings(true, 33, 6, 18).Save();
        using var service = new Backend();
        var settings = new SettingsWindow(service, new Status(true, false, true), CancellationToken.None)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, Opacity = 0.05,
            ShowInTaskbar = false, ShowActivated = false
        };
        var events = new List<bool>();
        settings.PomodoroChanged += value => events.Add(value);
        settings.Show();
        try
        {
            var nav = (ListBox)settings.FindName("Nav");
            nav.SelectedIndex = 3; // 通用设置 (existing 5-page order unchanged)
            Pump(80);
            var toggle = Descendants<CheckBox>(settings).FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "PomodoroToggle")
                         ?? throw new Exception("PomodoroToggle missing on general settings page");
            Assert(toggle.IsChecked == true, "pomodoro toggle should reflect saved enabled state");
            toggle.IsChecked = false;
            Pump(20);
            Assert(!PomodoroSettings.Load().Enabled && events.SequenceEqual(new[] { false }) &&
                   PomodoroSettings.Load().FocusMinutes == 33, "turning off must persist without losing custom durations");
            toggle.IsChecked = true;
            Pump(20);
            Assert(PomodoroSettings.Load().Enabled && events.SequenceEqual(new[] { false, true }), "turning back on must persist and notify");
        }
        finally
        {
            settings.Close();
            Pump(20);
        }
    }

    private static void MainWindowOverlayChecks()
    {
        new PomodoroSettings(true, 20, 5, 15).Save();
        using var service = new Backend();
        var main = new MainWindow(service, new Status(true, false, false));
        try
        {
            main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), main);
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Width = 1160; main.Height = 790; main.Left = -7000; main.Top = -7000;
            main.ShowInTaskbar = false; main.ShowActivated = false;
            main.Show();
            Pump(120);

            var layer = (Canvas)main.FindName("PomodoroLayer");
            var widget = (PomodoroWidget)main.FindName("Pomodoro");
            var menuItem = (MenuItem)main.FindName("AppPomodoroMenuItem");
            Assert(widget.Parent == layer && layer.Parent is Grid && main.Pomodoro.Visibility == Visibility.Visible,
                "pomodoro must be an in-app overlay inside MainWindow");
            Assert(menuItem.IsChecked == true, "app menu checkbox initially synced");

            Click(widget, "CloseButton");
            Assert(main.Pomodoro.Visibility == Visibility.Collapsed && !PomodoroSettings.Load().Enabled &&
                   menuItem.IsChecked == false, "card close button hides overlay, saves setting and syncs menu");

            menuItem.IsChecked = true;
            typeof(MainWindow).GetMethod("TopBarPomodoroClick", AnyInstance)!.Invoke(main, [menuItem, new RoutedEventArgs()]);
            Pump(30);
            Assert(main.Pomodoro.Visibility == Visibility.Visible && PomodoroSettings.Load().Enabled,
                "app menu item re-enables the floating window");

            Assert(main.SetPomodoroEnabled(false, showError: false) && main.Pomodoro.Visibility == Visibility.Collapsed,
                "programmatic setting helper hides widget");
            Assert(main.SetPomodoroEnabled(true, showError: false) && main.Pomodoro.Visibility == Visibility.Visible,
                "programmatic setting helper re-shows widget");
        }
        finally
        {
            main.Close();
            Pump(40);
        }
    }

    private static void Click(FrameworkElement root, string name)
    {
        var button = (ButtonBase)root.FindName(name);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(20);
    }

    private static void SaveShot(FrameworkElement element, string fileName)
    {
        var left = Canvas.GetLeft(element);
        var top = Canvas.GetTop(element);
        Canvas.SetLeft(element, 0);
        Canvas.SetTop(element, 0);
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, element.DesiredSize.Width, element.DesiredSize.Height));
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(ShotDir, fileName));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Pump(int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            System.Threading.Thread.Sleep(10);
        }
    }

    private static ResourceDictionary LoadResources()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "desktop", "App.xaml"));
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("App.xaml resources not found");
        var inner = xaml[(start + open.Length)..end].Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)XamlReader.Parse(dictionary);
    }

    private static void Test(string name, Action check)
    {
        try
        {
            check();
            passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            failures.Add(name);
            Console.WriteLine("FAIL  " + name + "\n      " + ex);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
    }
}
