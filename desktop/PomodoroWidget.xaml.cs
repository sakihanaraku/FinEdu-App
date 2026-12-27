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
/// can be dragged inside the window, supports adjustable focus/break minutes and collapses to a compact row.
/// </summary>
public partial class PomodoroWidget : UserControl
{
    private static readonly int[] FocusPresets = [15, 25, 45, 60];
    private static readonly int[] BreakPresets = [5, 10, 15, 20];
    private static readonly Brush IdleBorderBrush = FrozenBrush(0xCF, 0xE3, 0xDE);
    private static readonly Brush ActiveBorderBrush = FrozenBrush(0x5E, 0xB2, 0xA4);

    private readonly DispatcherTimer timer;
    private readonly Stopwatch stopwatch = new();
    private PomodoroSettings settings = new();
    private PomodoroClock clock = new(new PomodoroSettings());
    private bool expanded = true;
    private bool feedbackIsError;
    private string feedback = "";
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
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ClampToParent));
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
        // Auto cycle: never stop the timer here — clock already entered and started the next phase.
        feedbackIsError = false;
        var enteringFocus = clock.Phase == PomodoroPhase.Focus;
        feedback = enteringFocus
            ? $"休息结束！已自动开始 {clock.MinutesFor(PomodoroPhase.Focus)} 分钟专注，该开始学习了。"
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

    private void ModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<PomodoroPhase>(tag, out var phase)) return;
        SwitchPhase(phase);
    }

    private void SwitchPhase(PomodoroPhase phase)
    {
        var wasRunning = clock.IsRunning;
        clock.SwitchPhase(phase);
        timer.Stop();
        stopwatch.Reset();
        if (wasRunning) ResumeClock();
        feedback = "";
        feedbackIsError = false;
        Render();
    }

    private void MinusClick(object sender, RoutedEventArgs e) =>
        ApplyMinutes(clock.MinutesFor(clock.Phase) - 1);

    private void PlusClick(object sender, RoutedEventArgs e) =>
        ApplyMinutes(clock.MinutesFor(clock.Phase) + 1);

    private void PresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var index)) return;
        var presets = clock.Phase == PomodoroPhase.Focus ? FocusPresets : BreakPresets;
        if (index < 0 || index >= presets.Length) return;
        ApplyMinutes(presets[index]);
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
            MinutesBox.Text = clock.MinutesFor(clock.Phase).ToString(CultureInfo.InvariantCulture);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void MinutesBoxLostFocus(object sender, RoutedEventArgs e) => ApplyMinutesFromInput();

    private void ApplyMinutesFromInput()
    {
        var current = clock.MinutesFor(clock.Phase);
        if (!int.TryParse(MinutesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) ||
            minutes < 1 || minutes > MaxMinutes(clock.Phase))
        {
            MinutesBox.Text = current.ToString(CultureInfo.InvariantCulture);
            ShowFeedback($"请输入 1–{MaxMinutes(clock.Phase)} 之间的分钟数。", isError: true);
            return;
        }
        ApplyMinutes(minutes);
    }

    private void ApplyMinutes(int requested)
    {
        var min = 1;
        var max = MaxMinutes(clock.Phase);
        var value = Math.Clamp(requested, min, max);
        var phase = clock.Phase;
        var previous = clock.MinutesFor(phase);
        var wasRunning = clock.IsRunning;
        clock.SetMinutes(phase, value);
        try
        {
            settings = (PomodoroSettings.Load() with
            {
                FocusMinutes = clock.MinutesFor(PomodoroPhase.Focus),
                ShortBreakMinutes = clock.MinutesFor(PomodoroPhase.ShortBreak),
                LongBreakMinutes = clock.MinutesFor(PomodoroPhase.LongBreak)
            }).Normalize();
            settings.Save();
            if (wasRunning) ResumeClock();
            else
            {
                timer.Stop();
                stopwatch.Reset();
            }
            ShowFeedback($"{PhaseName(phase)}时长已设为 {value} 分钟。", isError: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            clock.SetMinutes(phase, previous);
            if (wasRunning) ResumeClock();
            ShowFeedback("保存时长失败，已保留原设置。", isError: true);
        }
        Render();
    }

    private void ShowFeedback(string message, bool isError)
    {
        feedback = message;
        feedbackIsError = isError;
        RenderFeedback();
    }

    private static int MaxMinutes(PomodoroPhase phase) =>
        phase == PomodoroPhase.Focus ? PomodoroSettings.MaxFocusMinutes : PomodoroSettings.MaxBreakMinutes;

    private static string PhaseName(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Focus => "专注",
        PomodoroPhase.ShortBreak => "短休息",
        PomodoroPhase.LongBreak => "长休息",
        _ => "专注"
    };

    private void Render()
    {
        var timeText = PomodoroClock.Format(clock.Remaining);
        TimeText.Text = timeText;
        CompactTimeText.Text = timeText;
        AutomationProperties.SetName(TimeText, timeText);
        PhaseLabel.Text = clock.IsRunning ? PhaseName(clock.Phase) + "中" : PhaseName(clock.Phase);
        ProgressBar.Value = clock.Progress * 100;
        RangeHint.Text = clock.Phase == PomodoroPhase.Focus ? "可调 1–120 分钟" : "可调 1–60 分钟";
        if (!MinutesBox.IsKeyboardFocusWithin)
            MinutesBox.Text = clock.MinutesFor(clock.Phase).ToString(CultureInfo.InvariantCulture);

        StyleModeButton(FocusModeButton, clock.Phase == PomodoroPhase.Focus);
        StyleModeButton(ShortBreakModeButton, clock.Phase == PomodoroPhase.ShortBreak);
        StyleModeButton(LongBreakModeButton, clock.Phase == PomodoroPhase.LongBreak);

        var presets = clock.Phase == PomodoroPhase.Focus ? FocusPresets : BreakPresets;
        var currentMinutes = clock.MinutesFor(clock.Phase);
        var presetButtons = new[] { Preset0, Preset1, Preset2, Preset3 };
        for (var i = 0; i < presetButtons.Length; i++)
        {
            var selected = presets[i] == currentMinutes;
            presetButtons[i].Content = presets[i] + " 分";
            presetButtons[i].Background = new SolidColorBrush(selected ? Color.FromRgb(0xDF, 0xF2, 0xED) : Color.FromRgb(0xF4, 0xF7, 0xF7));
            presetButtons[i].Foreground = new SolidColorBrush(selected ? Color.FromRgb(0x00, 0x6C, 0x63) : Color.FromRgb(0x3E, 0x57, 0x60));
        }

        StartPauseButton.Content = clock.IsRunning
            ? "暂停"
            : clock.Remaining < clock.Duration ? "继续" : clock.Phase == PomodoroPhase.Focus ? "开始专注" : "开始休息";
        AutomationProperties.SetName(StartPauseButton, clock.IsRunning ? "暂停番茄时钟" : "开始番茄时钟");
        FooterText.Text = $"自动循环 · 已完成 {clock.CompletedFocusCount} 个番茄 · 每 {PomodoroClock.FocusesPerLongBreak} 个后长休";
        RenderFeedback();
    }

    private void RenderFeedback()
    {
        FeedbackText.Text = feedback;
        FeedbackText.Foreground = feedbackIsError
            ? new SolidColorBrush(Color.FromRgb(0xAB, 0x39, 0x1F))
            : new SolidColorBrush(Color.FromRgb(0x00, 0x6C, 0x63));
        FeedbackText.Visibility = feedback.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StyleModeButton(Button button, bool selected)
    {
        button.Background = new SolidColorBrush(selected ? Color.FromRgb(0x00, 0x6C, 0x63) : Color.FromRgb(0xEE, 0xF4, 0xF3));
        button.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromRgb(0x3E, 0x57, 0x60));
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void CollapseClick(object sender, RoutedEventArgs e)
    {
        expanded = !expanded;
        BodyPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        CompactTimeText.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = expanded ? "\uE70E" : "\uE70D";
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
