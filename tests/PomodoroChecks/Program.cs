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

            Test("settings default, clamp, round-trip, legacy keys and corruption fallback", SettingsChecks);
            Test("cycle tiers map every focus minute to fixed breaks", CycleChecks);
            Test("clock starts in focus, derives breaks from focus minutes and auto-cycles", ClockChecks);
            Test("widget only starts from focus, recommends breaks, locks minutes while running", WidgetChecks);
            Test("widget animations honour motion and snap when animations are off", WidgetMotionChecks);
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
        Assert(defaults is { Enabled: true, FocusMinutes: 25 }, "defaults should be enabled with 25 focus minutes");

        new PomodoroSettings(true, 40).Save();
        var loaded = PomodoroSettings.Load();
        Assert(loaded is { Enabled: true, FocusMinutes: 40 }, "round trip failed");

        // Files written by the old build still carry short/long break minutes; those keys are ignored now.
        File.WriteAllText(PomodoroSettings.FilePath, "{\"Enabled\":true,\"FocusMinutes\":46,\"ShortBreakMinutes\":7,\"LongBreakMinutes\":20}");
        var legacy = PomodoroSettings.Load();
        Assert(legacy is { Enabled: true, FocusMinutes: 46 }, "legacy break fields should load and be ignored");
        Assert(PomodoroCycle.ForFocus(46) is { ShortBreakMinutes: 10, LongBreakMinutes: 20, FocusesPerLongBreak: 3 },
            "breaks must follow the recommended tier, not stale saved break minutes");

        File.WriteAllText(PomodoroSettings.FilePath, "{\"Enabled\":true,\"FocusMinutes\":999}");
        Assert(PomodoroSettings.Load().FocusMinutes == 120, "focus minutes should clamp to 120");
        File.WriteAllText(PomodoroSettings.FilePath, "{\"Enabled\":false,\"FocusMinutes\":-5}");
        Assert(PomodoroSettings.Load() is { Enabled: false, FocusMinutes: 1 }, "focus minutes should clamp to 1");

        File.WriteAllText(PomodoroSettings.FilePath, "{not-json");
        Assert(PomodoroSettings.Load() == defaults, "damaged json should fall back to defaults");
    }

    private static void CycleChecks()
    {
        Assert(PomodoroCycle.ForFocus(1) is { ShortBreakMinutes: 3, LongBreakMinutes: 10, FocusesPerLongBreak: 4 }, "tier 1 low");
        Assert(PomodoroCycle.ForFocus(20) is { ShortBreakMinutes: 3, LongBreakMinutes: 10, FocusesPerLongBreak: 4 }, "tier 1 high");
        Assert(PomodoroCycle.ForFocus(21) is { ShortBreakMinutes: 5, LongBreakMinutes: 15, FocusesPerLongBreak: 4 }, "tier 2 low");
        Assert(PomodoroCycle.ForFocus(40) is { ShortBreakMinutes: 5, LongBreakMinutes: 15, FocusesPerLongBreak: 4 }, "tier 2 high");
        Assert(PomodoroCycle.ForFocus(41) is { ShortBreakMinutes: 10, LongBreakMinutes: 20, FocusesPerLongBreak: 3 }, "tier 3 low");
        Assert(PomodoroCycle.ForFocus(70) is { ShortBreakMinutes: 10, LongBreakMinutes: 20, FocusesPerLongBreak: 3 }, "tier 3 high");
        Assert(PomodoroCycle.ForFocus(71) is { ShortBreakMinutes: 15, LongBreakMinutes: 30, FocusesPerLongBreak: 2 }, "tier 4 low");
        Assert(PomodoroCycle.ForFocus(120) is { ShortBreakMinutes: 15, LongBreakMinutes: 30, FocusesPerLongBreak: 2 }, "tier 4 high");
    }

    private static void ClockChecks()
    {
        var clock = new PomodoroClock(new PomodoroSettings(true, 25));
        Assert(clock is { Phase: PomodoroPhase.Focus, IsRunning: false, FocusMinutes: 25 } && clock.Remaining == TimeSpan.FromMinutes(25),
            "clock always starts idle in focus");
        Assert(clock.MinutesFor(PomodoroPhase.ShortBreak) == 5 && clock.MinutesFor(PomodoroPhase.LongBreak) == 15 &&
               clock.Cycle.FocusesPerLongBreak == 4, "25 minutes recommends 5/15 breaks every 4 focuses");
        Assert(PomodoroClock.Format(clock.Remaining) == "25:00", "initial format");
        clock.Start();
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert(clock.IsRunning && clock.Remaining == TimeSpan.FromMinutes(24.5), "running advance");
        Assert(!clock.SetFocusMinutes(45) && clock.FocusMinutes == 25 && clock.Cycle.ShortBreakMinutes == 5,
            "focus minutes are locked while running");
        clock.Pause();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert(!clock.IsRunning && clock.Remaining == TimeSpan.FromMinutes(24.5), "paused timer must not advance");

        Assert(clock.SetFocusMinutes(45), "paused focus edit accepted");
        Assert(clock.FocusMinutes == 45 && clock.Remaining == TimeSpan.FromMinutes(45), "focus edit resets the focus timer");
        Assert(clock.Cycle is { ShortBreakMinutes: 10, LongBreakMinutes: 20, FocusesPerLongBreak: 3 }, "45 minutes recommends 10/20 every 3");

        // Clean tier-3 cycle: focuses 1..2 -> 10-minute short break, focus 3 -> 20-minute long break, all auto-running.
        clock.Reset();
        clock.Start();
        for (var i = 1; i <= 3; i++)
        {
            Assert(clock.Advance(TimeSpan.FromMinutes(45)) is { Count: 1 } && clock.IsRunning &&
                   clock.Phase == (i == 3 ? PomodoroPhase.LongBreak : PomodoroPhase.ShortBreak),
                $"after focus {i} the clock auto-starts {(i == 3 ? "long" : "short")} break");
            Assert(clock.Remaining == TimeSpan.FromMinutes(i == 3 ? 20 : 10), $"break {i} length follows the 41-70 tier");
            Assert(clock.Advance(clock.Remaining) is { Count: 1 } && clock.Phase == PomodoroPhase.Focus && clock.IsRunning,
                $"after break {i} the next focus auto-starts");
        }
        Assert(clock.CompletedFocusCount == 3, $"expected 3 completed focuses, got {clock.CompletedFocusCount}");

        clock.Advance(TimeSpan.FromMinutes(45));
        Assert(clock is { Phase: PomodoroPhase.ShortBreak, IsRunning: true } && clock.Remaining == TimeSpan.FromMinutes(10), "entered 10-minute short break");
        clock.Pause();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert(clock.SetFocusMinutes(90) && clock is { Phase: PomodoroPhase.ShortBreak, IsRunning: false } &&
               clock.Duration == TimeSpan.FromMinutes(15) && clock.Remaining == TimeSpan.FromMinutes(15),
            "changing focus while paused in a break resets the break to the new tier");
        Assert(clock.Cycle is { ShortBreakMinutes: 15, LongBreakMinutes: 30, FocusesPerLongBreak: 2 }, "90 minutes recommends 15/30 every 2");

        clock.Reset();
        Assert(clock is { Phase: PomodoroPhase.Focus, IsRunning: false, FocusMinutes: 90, CompletedFocusCount: 4 } &&
               clock.Remaining == TimeSpan.FromMinutes(90),
            "reset returns to paused focus and keeps the completed count");

        var big = new PomodoroClock(new PomodoroSettings(true, 90));
        big.Start();
        big.Advance(TimeSpan.FromMinutes(90));
        Assert(big.Phase == PomodoroPhase.ShortBreak && big.Remaining == TimeSpan.FromMinutes(15), "first 90-minute focus -> 15-minute short break");
        big.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromMinutes(90));
        Assert(big is { Phase: PomodoroPhase.LongBreak, IsRunning: true } && big.Remaining == TimeSpan.FromMinutes(30),
            "second 90-minute focus -> 30-minute long break");

        var tiny = new PomodoroClock(new PomodoroSettings(true, 0));
        Assert(tiny.FocusMinutes == 1 && tiny.MinutesFor(PomodoroPhase.ShortBreak) == 3 && tiny.MinutesFor(PomodoroPhase.LongBreak) == 10,
            "minimum focus clamp and tier");
        Assert(PomodoroClock.Format(TimeSpan.FromSeconds(60.2)) == "01:01", "partial seconds round up");
    }

    private static void WidgetChecks()
    {
        new PomodoroSettings(true, 25).Save();
        var host = new Canvas { Width = 960, Height = 680 };
        var widget = new PomodoroWidget();
        host.Children.Add(widget);
        shell.Content = host;
        Canvas.SetLeft(widget, 40);
        Canvas.SetTop(widget, 70);
        widget.Configure(new PomodoroSettings(true, 25));
        widget.SetFloatingVisible(true);
        widget.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        widget.Arrange(new Rect(40, 70, widget.DesiredSize.Width, widget.DesiredSize.Height));
        host.Measure(new Size(960, 680));
        host.Arrange(new Rect(0, 0, 960, 680));
        Pump(80);

        var time = (TextBlock)widget.FindName("TimeText");
        var box = (TextBox)widget.FindName("MinutesBox");
        var feedback = (TextBlock)widget.FindName("FeedbackText");
        var hint = (TextBlock)widget.FindName("RangeHint");
        var cycleHint = (TextBlock)widget.FindName("CycleHint");
        var footer = (TextBlock)widget.FindName("FooterText");
        var start = (Button)widget.FindName("StartPauseButton");
        var presets = new[] { "Preset0", "Preset1", "Preset2", "Preset3" }.Select(n => (Button)widget.FindName(n)).ToArray();
        Assert(widget.FindName("FocusModeButton") is null && widget.FindName("ShortBreakModeButton") is null && widget.FindName("LongBreakModeButton") is null,
            "manual phase buttons must be gone");
        Assert(time.Text == "25:00" && start.Content.ToString() == "开始专注", "widget starts in focus at 25:00");
        Assert(cycleHint.Text.Contains("短休 5 分") && cycleHint.Text.Contains("每 4 个专注后长休 15 分"), $"recommended hint for 25 minutes, got: {cycleHint.Text}");
        Assert(footer.Text.Contains("每 4 个后长休 15 分钟"), "footer explains the long-break cadence");
        SaveShot(widget, "pomodoro-idle.png");

        Click(widget, "PlusButton");
        Assert(time.Text == "26:00" && PomodoroSettings.Load().FocusMinutes == 26, "plus button adds and persists 1 focus minute");

        box.Text = "45";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "45:00" && PomodoroSettings.Load().FocusMinutes == 45, "manual focus entry applies on lost focus");
        Assert(cycleHint.Text.Contains("短休 10 分") && cycleHint.Text.Contains("每 3 个专注后长休 20 分"), $"45 minutes recommends 10/20 every 3, got: {cycleHint.Text}");

        box.Text = "999";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "45:00" && box.Text == "45" && feedback.Visibility == Visibility.Visible, "invalid input reverts and explains");

        Click(widget, "Preset3");
        Assert(time.Text == "90:00" && cycleHint.Text.Contains("短休 15 分") && cycleHint.Text.Contains("每 2 个专注后长休 30 分"), "preset 90 applies tier 4");
        Click(widget, "Preset1");
        Assert(time.Text == "25:00", "preset 25 restores the classic tier");

        Click(widget, "StartPauseButton");
        Assert(start.Content.ToString() == "暂停", "start button switches to pause");
        Assert(!box.IsEnabled && !((Button)widget.FindName("MinusButton")).IsEnabled && !((Button)widget.FindName("PlusButton")).IsEnabled && presets.All(p => !p.IsEnabled),
            "all focus-length controls are disabled while running");
        Assert(hint.Text.Contains("运行中不可修改"), $"running hint explains the lock, got: {hint.Text}");
        Click(widget, "PlusButton");
        Assert(time.Text == "25:00" && PomodoroSettings.Load().FocusMinutes == 25, "clicking + while running must not change focus minutes");
        widget.AdvanceForTesting(TimeSpan.FromMinutes(10));
        Assert(time.Text == "15:00", "advance after start counts down");

        Click(widget, "CollapseButton");
        Assert(((StackPanel)widget.FindName("BodyPanel")).Visibility == Visibility.Collapsed &&
               ((TextBlock)widget.FindName("CompactTimeText")).Visibility == Visibility.Visible &&
               ((TextBlock)widget.FindName("CompactTimeText")).Text == "15:00", "collapse keeps a compact live readout");
        SaveShot(widget, "pomodoro-collapsed.png");
        Click(widget, "CollapseButton");
        widget.AdvanceForTesting(TimeSpan.FromMinutes(15));
        Assert(time.Text == "05:00" && feedback.Text.Contains("专注完成") && feedback.Text.Contains("自动开始"),
            "finishing focus auto-starts the 5-minute short break with a reminder");
        Assert(start.Content.ToString() == "暂停" && ((TextBlock)widget.FindName("PhaseLabel")).Text.Contains("短休息") && !box.IsEnabled,
            "short break runs automatically and keeps the editor locked");
        SaveShot(widget, "pomodoro-expanded.png");

        widget.AdvanceForTesting(TimeSpan.FromMinutes(5));
        Assert(time.Text == "25:00" && feedback.Text.Contains("休息结束") && feedback.Text.Contains("自动开始"),
            "finishing short break auto-starts the next focus");
        Assert(((TextBlock)widget.FindName("PhaseLabel")).Text.Contains("专注") && start.Content.ToString() == "暂停", "next focus runs automatically");

        // Pause inside an auto-started break, then edit focus minutes: the break is rebuilt from the new tier and the timer resets.
        widget.AdvanceForTesting(TimeSpan.FromMinutes(25));
        Assert(time.Text == "05:00" && ((TextBlock)widget.FindName("PhaseLabel")).Text.Contains("短休息"), "second focus leads to short break");
        Click(widget, "StartPauseButton");
        Assert(start.Content.ToString() == "继续" && box.IsEnabled, "pausing unlocks the focus editor");
        box.Text = "50";
        box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
        Assert(time.Text == "10:00" && start.Content.ToString() == "继续" && PomodoroSettings.Load().FocusMinutes == 50 &&
               cycleHint.Text.Contains("短休 10 分") && cycleHint.Text.Contains("每 3 个专注后长休 20 分"),
            $"paused edit rebuilds the break from the new tier, got {time.Text} / {cycleHint.Text}");
        Assert(feedback.Text.Contains("50") && feedback.Visibility == Visibility.Visible, "edit feedback names the new focus length");

        Click(widget, "ResetButton");
        Assert(time.Text == "50:00" && ((TextBlock)widget.FindName("PhaseLabel")).Text == "专注" && start.Content.ToString() == "开始专注" && box.IsEnabled,
            "reset returns to paused focus at the new length");

        widget.MoveForTesting(-500, -500);
        Assert(Canvas.GetLeft(widget) >= 10 && Canvas.GetTop(widget) >= 64, "drag position should stay clear of caption and edges");
        widget.MoveForTesting(5000, 5000);
        widget.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert(Canvas.GetLeft(widget) + widget.DesiredSize.Width <= 960 && Canvas.GetTop(widget) + widget.DesiredSize.Height <= 680,
            "widget should clamp to bottom-right of host");
        widget.Shutdown();
        shell.Content = null;
    }

    private static void WidgetMotionChecks()
    {
        new PomodoroSettings(true, 25).Save();
        var oldLeft = shell.Left;
        var oldTop = shell.Top;
        var oldOpacity = shell.Opacity;
        // Off-screen windows stop receiving regular render ticks; borrow the same visible sliver
        // approach MotionChecks uses so the timelines can be observed mid-flight.
        shell.Left = SystemParameters.WorkArea.Right - 8;
        shell.Top = SystemParameters.WorkArea.Bottom - 8;
        shell.Opacity = 0.02;
        try
        {
            Motion.AnimationOverride = true;
            Pump(60);
            var host = new Canvas { Width = 960, Height = 680 };
            var widget = new PomodoroWidget();
            host.Children.Add(widget);
            shell.Content = host;
            Canvas.SetLeft(widget, 40);
            Canvas.SetTop(widget, 70);
            widget.Configure(new PomodoroSettings(true, 25));
            widget.Visibility = Visibility.Collapsed;
            host.Measure(new Size(960, 680));
            host.Arrange(new Rect(0, 0, 960, 680));
            Pump(40);

            widget.SetFloatingVisible(true);
            Assert(Observe(() => widget.Opacity is > .05 and < .95, 300), "showing the card should fade it in through Motion");
            Pump(320);
            Near(widget.Opacity, 1, .01, "card entrance settle");

            var body = (StackPanel)widget.FindName("BodyPanel");
            var compact = (TextBlock)widget.FindName("CompactTimeText");
            var feedback = (TextBlock)widget.FindName("FeedbackText");
            var time = (TextBlock)widget.FindName("TimeText");
            var phase = (TextBlock)widget.FindName("PhaseLabel");
            var cycle = (TextBlock)widget.FindName("CycleHint");
            var progress = (ProgressBar)widget.FindName("ProgressBar");
            var box = (TextBox)widget.FindName("MinutesBox");

            Click(widget, "CollapseButton");
            Assert(compact.Visibility == Visibility.Visible && Observe(() => compact.Opacity is > .05 and < .95, 200),
                "collapsing should fade the compact readout in");
            Pump(260);
            Click(widget, "CollapseButton");
            Assert(body.Visibility == Visibility.Visible && Observe(() => body.Opacity is > .05 and < .95, 200),
                "expanding should rise the body panel in");
            Pump(280);

            box.Text = "999";
            box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
            Assert(feedback.Visibility == Visibility.Visible && Observe(() => feedback.Opacity is > .05 and < .95, 200),
                "new feedback should enter through Motion");
            Pump(260);

            Click(widget, "StartPauseButton");
            widget.AdvanceForTesting(TimeSpan.FromMilliseconds(250));
            Assert(progress.HasAnimatedProperties, "progress should ease between timer ticks");
            widget.AdvanceForTesting(TimeSpan.FromMinutes(25) - TimeSpan.FromMilliseconds(250));
            Assert(time.Text == "05:00" && phase.Text.Contains("短休息"), $"expected the first short break, got {time.Text}/{phase.Text}");
            Assert(Observe(() => time.Opacity is > .05 and < .95, 200) || Observe(() => phase.Opacity is > .05 and < .95, 200),
                "phase change should animate the time and phase label");
            Assert(Observe(() => feedback.Opacity is > .05 and < .95, 200), "phase reminder should re-enter through Motion");
            Pump(300);

            Click(widget, "StartPauseButton");
            box.Text = "45";
            box.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
            Assert(cycle.Text.Contains("短休 10 分") && Observe(() => cycle.Opacity is > .05 and < .95, 200),
                "changing the recommended tier should animate the cycle hint");
            Pump(280);
            widget.Shutdown();
            shell.Content = null;

            // Reduced motion: fresh widget jumps straight to every resting state.
            Motion.AnimationOverride = false;
            var quietHost = new Canvas { Width = 960, Height = 680 };
            var quiet = new PomodoroWidget();
            quietHost.Children.Add(quiet);
            shell.Content = quietHost;
            Canvas.SetLeft(quiet, 40);
            Canvas.SetTop(quiet, 70);
            quiet.Configure(new PomodoroSettings(true, 25));
            quiet.Visibility = Visibility.Collapsed;
            quietHost.Measure(new Size(960, 680));
            quietHost.Arrange(new Rect(0, 0, 960, 680));
            Pump(40);
            quiet.SetFloatingVisible(true);
            Pump(60);
            var quietBody = (StackPanel)quiet.FindName("BodyPanel");
            var quietCompact = (TextBlock)quiet.FindName("CompactTimeText");
            var quietTime = (TextBlock)quiet.FindName("TimeText");
            var quietFeedback = (TextBlock)quiet.FindName("FeedbackText");
            var quietCycle = (TextBlock)quiet.FindName("CycleHint");
            var quietProgress = (ProgressBar)quiet.FindName("ProgressBar");
            var quietBox = (TextBox)quiet.FindName("MinutesBox");

            Assert(!quiet.HasAnimatedProperties && Math.Abs(quiet.Opacity - 1) < .001,
                "reduced motion should show the card without a fade");
            Click(quiet, "CollapseButton");
            Assert(!quietCompact.HasAnimatedProperties && Math.Abs(quietCompact.Opacity - 1) < .001,
                "reduced motion should collapse without animating");
            Click(quiet, "CollapseButton");
            Assert(!quietBody.HasAnimatedProperties && Math.Abs(quietBody.Opacity - 1) < .001,
                "reduced motion should expand without animating");
            quietBox.Text = "999";
            quietBox.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
            Assert(quietFeedback.Visibility == Visibility.Visible && !quietFeedback.HasAnimatedProperties && Math.Abs(quietFeedback.Opacity - 1) < .001,
                "reduced motion should show feedback instantly");
            Click(quiet, "StartPauseButton");
            quiet.AdvanceForTesting(TimeSpan.FromMilliseconds(250));
            Assert(!quietProgress.HasAnimatedProperties, "reduced motion should snap progress instead of easing");
            quiet.AdvanceForTesting(TimeSpan.FromMinutes(25) - TimeSpan.FromMilliseconds(250));
            Assert(quietTime.Text == "05:00" && !quietTime.HasAnimatedProperties && Math.Abs(quietTime.Opacity - 1) < .001,
                "reduced motion should snap the phase change");
            Click(quiet, "StartPauseButton");
            quietBox.Text = "45";
            quietBox.RaiseEvent(new RoutedEventArgs(TextBox.LostFocusEvent));
            Assert(quietCycle.Text.Contains("短休 10 分") && !quietCycle.HasAnimatedProperties && Math.Abs(quietCycle.Opacity - 1) < .001,
                "reduced motion should snap the cycle hint");
            quiet.Shutdown();
            shell.Content = null;
        }
        finally
        {
            Motion.AnimationOverride = false;
            shell.Content = null;
            shell.Left = oldLeft;
            shell.Top = oldTop;
            shell.Opacity = oldOpacity;
        }
    }

    private static void PressDragChecks()
    {
        new PomodoroSettings(true, 25).Save();
        var host = new Canvas { Width = 960, Height = 680 };
        var widget = new PomodoroWidget();
        host.Children.Add(widget);
        shell.Content = host;
        Canvas.SetLeft(widget, 120);
        Canvas.SetTop(widget, 100);
        widget.Configure(new PomodoroSettings(true, 25));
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
            header.RaiseEvent(Down());
            Assert(widget.IsDraggingForTesting, "pressing the header must start drag immediately");
            widget.RaiseEvent(Up());
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting,
                "mouse-up cancels press-drag and leaves no capture");

            Assert(widget.BeginDragForTesting(new Point(180, 115)), "press-drag should enter dragging state");
            Assert(widget.IsDraggingForTesting, "widget reports active drag");
            widget.MoveDragForTesting(new Point(260, 185));
            Assert(Math.Abs(Canvas.GetLeft(widget) - 200) < 0.5 && Math.Abs(Canvas.GetTop(widget) - 170) < 0.5,
                $"drag moved to {Canvas.GetLeft(widget)},{Canvas.GetTop(widget)}, expected 200,170");

            widget.RaiseEvent(Up());
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting &&
                   !widget.IsMouseCaptured && Mouse.Captured is null,
                "release after drag clears dragging flag and all mouse capture");

            Assert(widget.BeginDragForTesting(new Point(260, 185)), "second drag starts");
            header.ReleaseMouseCapture();
            Pump(20);
            Assert(!widget.IsDraggingForTesting && !widget.IsHeaderCapturedForTesting,
                "losing capture externally resets dragging state");
            var settledLeft = Canvas.GetLeft(widget);
            widget.MoveDragForTesting(new Point(500, 400));
            Assert(Math.Abs(Canvas.GetLeft(widget) - settledLeft) < 0.01, "moves after capture loss cannot drag the card");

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
        new PomodoroSettings(true, 33).Save();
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
                   PomodoroSettings.Load().FocusMinutes == 33, "turning off must persist without losing the focus length");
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
        new PomodoroSettings(true, 20).Save();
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

    private static bool Observe(Func<bool> predicate, int timeoutMs, int stepMs = 8)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (predicate()) return true;
            if (Environment.TickCount64 >= deadline) return false;
            Pump(stepMs);
        }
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

    private static void Near(double actual, double expected, double tolerance, string label)
    {
        if (double.IsNaN(actual) || Math.Abs(actual - expected) > tolerance)
            throw new Exception($"{label}: expected {expected:0.####} ± {tolerance:0.####}, got {actual:0.####}");
    }
}
