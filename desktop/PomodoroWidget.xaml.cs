using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// In-app floating Pomodoro card. It lives in MainWindow's overlay layer (never an OS-level window),
/// can be dragged inside the window and collapses to a compact row. Users only tune the focus length:
/// short/long breaks and the long-break cadence follow the recommended PomodoroCycle tier. Phases
/// advance automatically (focus -> break -> focus), so a session can only start with focus and the
/// length editor is locked while the timer is running.
/// </summary>
public partial class PomodoroWidget : UserControl
{
    private static readonly int[] FocusPresets = [15, 25, 45, 90];
    private static readonly Brush IdleBorderBrush = FrozenBrush(0xCF, 0xE3, 0xDE);
    private static readonly Brush ActiveBorderBrush = FrozenBrush(0x5E, 0xB2, 0xA4);

    private readonly DispatcherTimer timer;
    private readonly Stopwatch stopwatch = new();
    private PomodoroSettings settings = new();
    private PomodoroClock clock = new(new PomodoroSettings());
    private bool expanded = true;
    private bool feedbackIsError;
    private string feedback = "";
    private PomodoroPhase shownPhase = PomodoroPhase.Focus;
    private string shownCycle = "";
    private string shownFeedback = "";
    private bool dragging;
    private Point dragOffset;

    internal event Action? CloseRequested;

    public PomodoroWidget()
    {
        InitializeComponent();
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += TimerTick;
        Unloaded += (_, _) => CancelDrag();
        Configure(PomodoroSettings.Load());
    }

    internal void Configure(PomodoroSettings value)
    {
        settings = value.Normalize();
        timer.Stop();
        stopwatch.Reset();
        clock = new PomodoroClock(settings);
        feedback = "";
        feedbackIsError = false;
        shownPhase = clock.Phase;
        shownCycle = clock.Cycle.Name;
        shownFeedback = "";
        Render();
    }

    internal void SetFloatingVisible(bool visible)
    {
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            CancelDrag();
            PauseClock();
        }
        else
        {
            Render();
            // Clamp after layout, then let the card rise into place with the shared page rhythm.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (Visibility != Visibility.Visible) return;
                ClampToParent();
                Motion.Enter(this, 9, Motion.Page);
            }));
        }
    }

    internal void Shutdown()
    {
        CancelDrag();
        PauseClock();
    }

    internal void ClampToParent()
    {
        if (Parent is not Canvas { ActualWidth: > 0, ActualHeight: > 0 } canvas) return;
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var left = double.IsNaN(Canvas.GetLeft(this)) ? canvas.ActualWidth - DesiredSize.Width - 24 : Canvas.GetLeft(this);
        var top = double.IsNaN(Canvas.GetTop(this)) ? 64 : Canvas.GetTop(this);
        SetPositionInBounds(canvas, left, top);
    }

    internal void MoveForTesting(double left, double top)
    {
        if (Parent is Canvas canvas) SetPositionInBounds(canvas, left, top);
    }

    /// <summary>Deterministic clock advancement used by offline checks without waiting in real time.</summary>
    internal void AdvanceForTesting(TimeSpan elapsed)
    {
        if (clock.Advance(elapsed) is { Count: > 0 } completed) HandlePhasesCompleted(completed, playSound: false);
        Render();
    }

    private void TimerTick(object? sender, EventArgs e)
    {
        var elapsed = stopwatch.Elapsed;
        stopwatch.Restart();
        if (clock.Advance(elapsed) is { Count: > 0 } completed) HandlePhasesCompleted(completed, playSound: true);
        Render();
    }

    private void HandlePhasesCompleted(List<PomodoroPhase> completed, bool playSound)
    {
        // Auto cycle: never stop the timer here - clock already entered and started the next phase.
        feedbackIsError = false;
        var enteringFocus = clock.Phase == PomodoroPhase.Focus;
        feedback = enteringFocus
            ? $"休息结束！已自动开始 {clock.FocusMinutes} 分钟专注，该开始学习了。"
            : $"专注完成！已自动开始{PhaseName(clock.Phase)}（{clock.MinutesFor(clock.Phase)} 分钟），起来休息一下吧。";
        if (playSound)
        {
            try
            {
                if (enteringFocus) SystemSounds.Exclamation.Play();
                else SystemSounds.Asterisk.Play();
            }
            catch (InvalidOperationException) { /* audio optional */ }
        }
    }

    private void PauseClock()
    {
        clock.Pause();
        timer.Stop();
        stopwatch.Reset();
        Render();
    }

    private void ResumeClock()
    {
        clock.Start();
        stopwatch.Restart();
        timer.Start();
    }

    private void StartPauseClick(object sender, RoutedEventArgs e)
    {
        if (clock.IsRunning)
        {
            PauseClock();
            return;
        }
        ResumeClock();
        feedback = "";
        feedbackIsError = false;
        Render();
    }

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        PauseClock();
        clock.Reset();
        feedback = "";
        feedbackIsError = false;
        Render();
    }

    private void MinusClick(object sender, RoutedEventArgs e) => ApplyMinutes(clock.FocusMinutes - 1);

    private void PlusClick(object sender, RoutedEventArgs e) => ApplyMinutes(clock.FocusMinutes + 1);

    private void PresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var index)) return;
        if (index < 0 || index >= FocusPresets.Length) return;
        ApplyMinutes(FocusPresets[index]);
    }

    private void MinutesBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyMinutesFromInput();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            MinutesBox.Text = clock.FocusMinutes.ToString(CultureInfo.InvariantCulture);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void MinutesBoxLostFocus(object sender, RoutedEventArgs e) => ApplyMinutesFromInput();

    private void ApplyMinutesFromInput()
    {
        if (clock.IsRunning)
        {
            MinutesBox.Text = clock.FocusMinutes.ToString(CultureInfo.InvariantCulture);
            return;
        }
        var current = clock.FocusMinutes;
        if (!int.TryParse(MinutesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) ||
            minutes < PomodoroSettings.MinFocusMinutes || minutes > PomodoroSettings.MaxFocusMinutes)
        {
            MinutesBox.Text = current.ToString(CultureInfo.InvariantCulture);
            ShowFeedback($"请输入 {PomodoroSettings.MinFocusMinutes}–{PomodoroSettings.MaxFocusMinutes} 之间的分钟数。", isError: true);
            return;
        }
        ApplyMinutes(minutes);
    }

    /// <summary>
    /// Applies a new focus length. Rejected while running (the editor is disabled then); otherwise the
    /// setting is saved first, then the clock recomputes the break tier and resets the current phase timer.
    /// </summary>
    private void ApplyMinutes(int requested)
    {
        if (clock.IsRunning)
        {
            Render();
            return;
        }
        var value = PomodoroSettings.ClampFocus(requested);
        var next = settings with { FocusMinutes = value };
        try
        {
            next.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowFeedback("保存时长失败，已保留原设置。", isError: true);
            Render();
            return;
        }
        settings = next;
        clock.SetFocusMinutes(value);
        timer.Stop();
        stopwatch.Reset();
        Render();
        var cycle = clock.Cycle;
        ShowFeedback($"专注时长已设为 {value} 分钟 · 短休 {cycle.ShortBreakMinutes} 分 / 每 {cycle.FocusesPerLongBreak} 个后长休 {cycle.LongBreakMinutes} 分。", isError: false);
    }

    private void ShowFeedback(string message, bool isError)
    {
        feedback = message;
        feedbackIsError = isError;
        RenderFeedback();
    }

    private static string PhaseName(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Focus => "专注",
        PomodoroPhase.ShortBreak => "短休息",
        PomodoroPhase.LongBreak => "长休息",
        _ => "专注"
    };

    private void Render()
    {
        var cycle = clock.Cycle;
        var editable = !clock.IsRunning;
        var phaseChanged = clock.Phase != shownPhase;
        shownPhase = clock.Phase;
        var cycleChanged = shownCycle.Length > 0 && shownCycle != cycle.Name;
        shownCycle = cycle.Name;
        var timeText = PomodoroClock.Format(clock.Remaining);
        TimeText.Text = timeText;
        CompactTimeText.Text = timeText;
        AutomationProperties.SetName(TimeText, timeText);
        PhaseLabel.Text = clock.IsRunning ? PhaseName(clock.Phase) + "中" : PhaseName(clock.Phase);
        if (phaseChanged)
        {
            // A new phase starts from empty: snap the bar instead of rewinding it backwards.
            ProgressBar.BeginAnimation(RangeBase.ValueProperty, null);
            ProgressBar.Value = clock.Progress * 100;
            Motion.Enter(expanded ? TimeText : CompactTimeText, 5, Motion.Page);
            Motion.Enter(PhaseLabel, 3, Motion.Reveal);
        }
        else
        {
            // Ease the bar between timer ticks so the countdown glides instead of stepping.
            Motion.Move(ProgressBar, RangeBase.ValueProperty, clock.Progress * 100, 220);
        }

        MinutesBox.IsEnabled = editable;
        MinusButton.IsEnabled = editable;
        PlusButton.IsEnabled = editable;
        RangeHint.Text = editable
            ? $"可调 {PomodoroSettings.MinFocusMinutes}–{PomodoroSettings.MaxFocusMinutes} 分钟"
            : "运行中不可修改 · 暂停后可调";
        if (!MinutesBox.IsKeyboardFocusWithin)
            MinutesBox.Text = clock.FocusMinutes.ToString(CultureInfo.InvariantCulture);

        var presetButtons = new[] { Preset0, Preset1, Preset2, Preset3 };
        for (var i = 0; i < presetButtons.Length; i++)
        {
            var selected = FocusPresets[i] == clock.FocusMinutes;
            presetButtons[i].IsEnabled = editable;
            presetButtons[i].Content = FocusPresets[i] + " 分";
            presetButtons[i].Background = new SolidColorBrush(selected ? Color.FromRgb(0xDF, 0xF2, 0xED) : Color.FromRgb(0xF4, 0xF7, 0xF7));
            presetButtons[i].Foreground = new SolidColorBrush(selected ? Color.FromRgb(0x00, 0x6C, 0x63) : Color.FromRgb(0x3E, 0x57, 0x60));
        }

        var cycleText = $"推荐休息（{cycle.Name}）：短休 {cycle.ShortBreakMinutes} 分 · 每 {cycle.FocusesPerLongBreak} 个专注后长休 {cycle.LongBreakMinutes} 分";
        CycleHint.Text = cycleText;
        AutomationProperties.SetName(CycleHint, cycleText);
        if (cycleChanged) Motion.Enter(CycleHint, 3, Motion.Reveal);

        StartPauseButton.Content = clock.IsRunning
            ? "暂停"
            : clock.Phase == PomodoroPhase.Focus && clock.Remaining == clock.Duration ? "开始专注" : "继续";
        AutomationProperties.SetName(StartPauseButton, clock.IsRunning ? "暂停番茄时钟" : "开始番茄时钟");
        FooterText.Text = $"自动循环 · 已完成 {clock.CompletedFocusCount} 个番茄 · 每 {cycle.FocusesPerLongBreak} 个后长休 {cycle.LongBreakMinutes} 分钟";
        RenderFeedback();
    }

    private void RenderFeedback()
    {
        var changed = shownFeedback != feedback || (feedback.Length > 0 && FeedbackText.Visibility != Visibility.Visible);
        shownFeedback = feedback;
        FeedbackText.Text = feedback;
        FeedbackText.Foreground = feedbackIsError
            ? new SolidColorBrush(Color.FromRgb(0xAB, 0x39, 0x1F))
            : new SolidColorBrush(Color.FromRgb(0x00, 0x6C, 0x63));
        var visible = feedback.Length > 0;
        FeedbackText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        // Only animate new messages; the 200 ms timer re-renders the same text dozens of times.
        if (changed && visible) Motion.Enter(FeedbackText, 3, Motion.Reveal);
    }

    private void CollapseClick(object sender, RoutedEventArgs e)
    {
        expanded = !expanded;
        BodyPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        CompactTimeText.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = expanded ? "\uE70E" : "\uE70D";
        if (expanded) Motion.Enter(BodyPanel, 7, Motion.Page);
        else Motion.Enter(CompactTimeText, 0, Motion.Reveal);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ClampToParent));
    }

    private void CloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    // ---- Press-to-drag -----------------------------------------------------
    // Capture is always taken on DragHeader, never on the whole UserControl, and all release /
    // capture-loss handlers live at the UserControl level so they fire regardless of where the
    // pointer is released.

    private void DragHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source)) return;
        if (Parent is not Canvas canvas) return;
        CancelDrag();
        BeginDrag(canvas, e.GetPosition(canvas));
    }

    private void BeginDrag(Canvas canvas, Point canvasPointer)
    {
        var left = Canvas.GetLeft(this);
        var top = Canvas.GetTop(this);
        if (double.IsNaN(left) || double.IsNaN(top))
        {
            CancelDrag();
            return;
        }
        // Offset from current pointer to card top-left: the card never jumps when drag begins.
        dragOffset = new Point(canvasPointer.X - left, canvasPointer.Y - top);
        dragging = DragHeader.CaptureMouse();
        if (!dragging)
        {
            dragOffset = default;
            return;
        }
        CardSurface.BorderBrush = ActiveBorderBrush;
    }

    private void MoveDragTo(Canvas canvas, Point canvasPointer) =>
        SetPositionInBounds(canvas, canvasPointer.X - dragOffset.X, canvasPointer.Y - dragOffset.Y);

    /// <summary>Stops an active drag and releases every possible mouse capture.</summary>
    internal void CancelDrag()
    {
        dragging = false;
        if (DragHeader.IsMouseCaptured) DragHeader.ReleaseMouseCapture();
        if (IsMouseCaptured) ReleaseMouseCapture();
        CardSurface.BorderBrush = IdleBorderBrush;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging || Parent is not Canvas canvas) return;
        // Self-heal if a physical mouse-up was ever missed by the OS.
        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            CancelDrag();
            return;
        }
        MoveDragTo(canvas, e.GetPosition(canvas));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (dragging) CancelDrag();
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (dragging) CancelDrag();
        base.OnLostMouseCapture(e);
    }

    internal bool IsDraggingForTesting => dragging;
    internal bool IsHeaderCapturedForTesting => DragHeader.IsMouseCaptured;

    internal bool BeginDragForTesting(Point canvasPoint)
    {
        if (Parent is not Canvas canvas) return false;
        BeginDrag(canvas, canvasPoint);
        return dragging;
    }

    internal void MoveDragForTesting(Point canvasPoint)
    {
        if (dragging && Parent is Canvas canvas) MoveDragTo(canvas, canvasPoint);
    }

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current != null)
        {
            if (current is ButtonBase) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void SetPositionInBounds(Canvas canvas, double left, double top)
    {
        var width = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        var height = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        var maxLeft = Math.Max(10, canvas.ActualWidth - width - 12);
        var maxTop = Math.Max(64, canvas.ActualHeight - height - 12);
        Canvas.SetLeft(this, Math.Clamp(left, 10, maxLeft));
        Canvas.SetTop(this, Math.Clamp(top, 64, maxTop));
    }
}
