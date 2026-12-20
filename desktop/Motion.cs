using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FinEduApp;

/// <summary>
/// Central motion language. Every animation starts from the value currently on screen, so a
/// reversal never jumps back to a stale origin, and every entry point checks the Windows
/// "Show animations in Windows" setting at the moment it is requested.
/// </summary>
internal static class Motion
{
    // 80–150 ms pointer feedback, 150–200 ms menus, 220–300 ms pages, 280 ms sidebar.
    public const int Hover = 110, Press = 90, Disabled = 120, Feedback = 120,
        Reveal = 180, Menu = 160, HistorySlide = 200, Page = 240, Sidebar = 280, Stream = 160,
        Composer = 160;

    // Production always follows Windows "Show animations in Windows". The optional override is an
    // internal seam for the isolated motion checks so the reduced-motion path can be exercised
    // without touching system settings.
    private static bool? animationOverride;
    internal static bool? AnimationOverride
    {
        get => animationOverride;
        set
        {
            if (animationOverride == value) return;
            animationOverride = value;
            // The self-check seam must behave like the Windows setting: running timelines settle
            // immediately when it turns off, and listeners restart them when it turns back on.
            if (!Enabled) ResetButtons();
            AnimationSettingChanged?.Invoke(null, EventArgs.Empty);
        }
    }
    public static bool Enabled => AnimationOverride ?? SystemParameters.ClientAreaAnimation;

    /// <summary>Raised when the Windows animation setting changes, so custom timelines can settle.</summary>
    public static event EventHandler? AnimationSettingChanged;

    public static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

    public static double Lerp(double from, double to, double progress) =>
        from + (to - from) * Clamp01(progress);

    public static double EaseOutCubic(double progress)
    {
        var t = 1 - Clamp01(progress);
        return 1 - t * t * t;
    }

    /// <summary>Stagger phase for one element inside a shared progress value (e.g. sidebar fold).</summary>
    public static double Stagger(double progress, double start, double span) =>
        span <= 0 ? (progress >= start ? 1 : 0) : Clamp01((progress - start) / span);

    public static double HoverScale(double width) => width > 220 ? 1.006 : 1.012;
    public static double PressScale(double width) => width > 220 ? .986 : .972;

    /// <summary>
    /// Opt-in for the shared button template: its Surface opacity is moved in code so hover,
    /// press, release and disable all start from the value currently on screen.
    /// </summary>
    public static readonly DependencyProperty SmoothSurfaceProperty = DependencyProperty.RegisterAttached(
        "SmoothSurface", typeof(bool), typeof(Motion), new PropertyMetadata(false));

    public static void SetSmoothSurface(DependencyObject element, bool value) => element.SetValue(SmoothSurfaceProperty, value);
    public static bool GetSmoothSurface(DependencyObject element) => (bool)element.GetValue(SmoothSurfaceProperty);

    /// <summary>Plain tween used by callers that animate a transform already based on the current value.</summary>
    public static DoubleAnimation Tween(double from, double to, int ms = Reveal, int delay = 0) =>
        new(from, to, TimeSpan.FromMilliseconds(Math.Max(1, ms)))
        {
            BeginTime = TimeSpan.FromMilliseconds(Math.Max(0, delay)),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

    /// <summary>
    /// A tween that honours a real delay: the start value is held for <paramref name="delay"/> ms
    /// instead of the property flashing its base value first (the first version stretched the
    /// duration instead, which made staggered items finish at different speeds).
    /// </summary>
    public static DoubleAnimationBase Timeline(double from, double to, int ms, int delay = 0)
    {
        ms = Math.Max(1, ms);
        delay = Math.Max(0, delay);
        if (delay == 0) return Tween(from, to, ms);
        var frames = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(delay + ms)),
            FillBehavior = FillBehavior.Stop
        };
        frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        frames.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + ms)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        return frames;
    }

    /// <summary>Move an Animatable (transform, brush, …) from whatever is on screen to a new base value.</summary>
    public static void Move(Animatable target, DependencyProperty property, double end, int ms, int delay = 0)
    {
        var start = (double)target.GetValue(property);
        // SetValue (not SetCurrentValue): WPF discards a SetCurrentValue-only base as soon as a
        // new animation is installed, so FillBehavior.Stop would flash the old value at the end.
        target.SetValue(property, end);
        target.BeginAnimation(property, Enabled && Math.Abs(start - end) > 0.0001 ? Timeline(start, end, ms, delay) : null);
    }

    /// <summary>Move a FrameworkElement property (height, opacity, …) from its current value to a new base value.</summary>
    public static void Move(FrameworkElement target, DependencyProperty property, double end, int ms, int delay = 0)
    {
        var start = (double)target.GetValue(property);
        target.SetValue(property, end);
        target.BeginAnimation(property, Enabled && Math.Abs(start - end) > 0.0001 ? Timeline(start, end, ms, delay) : null);
    }

    /// <summary>Fade from the opacity currently on screen to the element's design opacity.</summary>
    public static void Fade(FrameworkElement element, int ms = Feedback, int delay = 0)
    {
        var target = (double)element.GetAnimationBaseValue(UIElement.OpacityProperty);
        if (target <= 0) return;
        var current = element.Opacity;
        var start = current < target - 0.01 ? current : 0;
        if (!Enabled || ms <= 0 || Math.Abs(start - target) <= 0.001)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }
        element.BeginAnimation(UIElement.OpacityProperty, Timeline(start, target, ms, delay));
    }

    /// <summary>Fade newly materialized content in from transparent to its own resting opacity.</summary>
    public static void Appear(FrameworkElement element, int ms = Stream, int delay = 0)
    {
        var target = (double)element.GetAnimationBaseValue(UIElement.OpacityProperty);
        if (!Enabled || ms <= 0 || target <= 0) return;
        element.BeginAnimation(UIElement.OpacityProperty, Timeline(0, target, ms, delay));
    }

    /// <summary>
    /// Reveal an element with a short rise. Re-entering mid-flight starts from the opacity and
    /// offset currently visible, and delay is a real hold, which keeps quick toggles stable.
    /// </summary>
    public static void Enter(FrameworkElement element, double distance = 7, int ms = Reveal, int delay = 0)
    {
        if (!Enabled || !element.IsVisible || ms <= 0) return;
        var baseOpacity = (double)element.GetAnimationBaseValue(UIElement.OpacityProperty);
        if (baseOpacity <= 0) return;
        var currentOpacity = element.Opacity;
        var fromOpacity = currentOpacity < baseOpacity - 0.02 ? currentOpacity : 0;
        if (Math.Abs(fromOpacity - baseOpacity) > 0.001)
            element.BeginAnimation(UIElement.OpacityProperty, Timeline(fromOpacity, baseOpacity, ms, delay));
        else
            element.BeginAnimation(UIElement.OpacityProperty, null);

        if (distance == 0) return;
        if (element.RenderTransform == Transform.Identity) element.RenderTransform = new TranslateTransform();
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
        var baseY = (double)offset.GetAnimationBaseValue(TranslateTransform.YProperty);
        var currentY = offset.Y;
        var fromY = Math.Abs(currentY - baseY) > 0.01 ? currentY : baseY + distance;
        offset.BeginAnimation(TranslateTransform.YProperty, Timeline(fromY, baseY, ms, delay));
    }

    /// <summary>
    /// Settle a fully opaque page upward into its resting position. Unlike Enter, this never
    /// animates opacity: a whole-page fade briefly erases the page and exposes the window
    /// background, which reads as a flash on every navigation. Any stale entrance is cleared
    /// before the new one, and reduced-motion mode leaves the page at its resting position.
    /// </summary>
    public static void Rise(FrameworkElement element, double distance = 7, int ms = Reveal)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (element.RenderTransform == Transform.Identity) element.RenderTransform = new TranslateTransform();
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
        offset.BeginAnimation(TranslateTransform.YProperty, null);
        offset.Y = 0;
        if (!Enabled || !element.IsVisible || ms <= 0 || distance <= 0) return;
        offset.BeginAnimation(TranslateTransform.YProperty, Timeline(distance, 0, ms));
    }

    public static void OnShow(params FrameworkElement[] elements) => OnShow(Reveal, 5, elements);

    /// <summary>WPF TextBlock exposes no TextChanged event; this keeps feedback hooks to one line.</summary>
    public static void ObserveText(TextBlock text, Action<string> changed)
    {
        var descriptor = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        descriptor.AddValueChanged(text, (_, _) => changed(text.Text));
    }

    /// <summary>Reveal each element whenever it becomes visible. Subscriptions are installed once.</summary>
    public static void OnShow(int ms, double distance, params FrameworkElement[] elements)
    {
        foreach (var element in elements)
        {
            if (element.ReadLocalValue(ShowWatchedProperty) != DependencyProperty.UnsetValue) continue;
            element.SetValue(ShowWatchedProperty, true);
            element.SetValue(ShowDurationProperty, ms);
            element.SetValue(ShowDistanceProperty, distance);
            element.IsVisibleChanged += ShowElementChanged;
        }
    }

    private static readonly DependencyProperty ShowWatchedProperty = DependencyProperty.RegisterAttached(
        "ShowWatched", typeof(bool), typeof(Motion), new PropertyMetadata(false));
    private static readonly DependencyProperty ShowDurationProperty = DependencyProperty.RegisterAttached(
        "ShowDuration", typeof(int), typeof(Motion), new PropertyMetadata(Reveal));
    private static readonly DependencyProperty ShowDistanceProperty = DependencyProperty.RegisterAttached(
        "ShowDistance", typeof(double), typeof(Motion), new PropertyMetadata(5d));

    private static void ShowElementChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewValue is not true) return;
        Enter(element, (double)element.GetValue(ShowDistanceProperty), (int)element.GetValue(ShowDurationProperty));
    }

    /// <summary>
    /// One-shot entrance for custom dialogs: fade the window and let its root content rise a few
    /// pixels. The clock starts at Loaded, never replays on activation, and is skipped entirely
    /// when Windows animations are off.
    /// </summary>
    public static void RevealWindow(Window window, double distance = 5, int ms = Reveal)
    {
        if (window.ReadLocalValue(WindowRevealWatchedProperty) != DependencyProperty.UnsetValue) return;
        window.SetValue(WindowRevealWatchedProperty, true);
        window.Loaded += (_, _) =>
        {
            if (!Enabled || ms <= 0)
            {
                window.Opacity = 1;
                return;
            }
            window.Opacity = 1;
            window.BeginAnimation(UIElement.OpacityProperty, Timeline(0, 1, ms));
            if (distance <= 0 || window.Content is not FrameworkElement root) return;
            if (root.RenderTransform == Transform.Identity) root.RenderTransform = new TranslateTransform();
            if (root.RenderTransform is not TranslateTransform { IsFrozen: false } offset) return;
            var baseY = (double)offset.GetAnimationBaseValue(TranslateTransform.YProperty);
            offset.BeginAnimation(TranslateTransform.YProperty, Timeline(baseY + distance, baseY, ms));
        };
    }

    private static readonly DependencyProperty WindowRevealWatchedProperty = DependencyProperty.RegisterAttached(
        "WindowRevealWatched", typeof(bool), typeof(Motion), new PropertyMetadata(false));

    // ---- Buttons: hover lift, press dip, disabled settle. -----------------------------------

    private static readonly DependencyProperty ButtonWatchedProperty = DependencyProperty.RegisterAttached(
        "ButtonWatched", typeof(bool), typeof(Motion), new PropertyMetadata(false));
    private static bool installed;
    private static readonly List<WeakReference<Button>> TrackedButtons = new();
    private const int TrackedTrimThreshold = 64;
    private static readonly DependencyPropertyDescriptor PressedDescriptor =
        DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(ButtonBase));

    public static void Install()
    {
        if (installed) return;
        installed = true;
        // WPF's Loaded broadcast is not delivered to class handlers unless an instance also
        // listens to Loaded, so buttons cannot rely on it for automatic attachment. Attach
        // lazily from input events that every Button routes, then keep the instance handlers
        // only for the non-routed state changes (IsEnabled / IsPressed).
        EventManager.RegisterClassHandler(typeof(Button), Mouse.MouseEnterEvent,
            new MouseEventHandler(OnButtonMouseEnter), true);
        EventManager.RegisterClassHandler(typeof(Button), Mouse.MouseLeaveEvent,
            new MouseEventHandler(OnButtonMouseLeave), true);
        EventManager.RegisterClassHandler(typeof(Button), Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler((sender, _) => { if (sender is Button button) AttachButton(button); }), true);
        EventManager.RegisterClassHandler(typeof(Button), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler((sender, _) => { if (sender is Button button) AttachButton(button); }), true);
        EventManager.RegisterClassHandler(typeof(Button), ButtonBase.ClickEvent,
            new RoutedEventHandler((sender, _) => { if (sender is Button button) AttachButton(button); }), true);
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
            if (!Enabled) ResetButtons();
            AnimationSettingChanged?.Invoke(null, EventArgs.Empty);
        };
    }

    private static void AttachButton(Button button)
    {
        if (button.ReadLocalValue(ButtonWatchedProperty) != DependencyProperty.UnsetValue) return;
        button.SetValue(ButtonWatchedProperty, true);
        if (button.RenderTransform == Transform.Identity)
        {
            button.RenderTransformOrigin = new Point(.5, .5);
            button.RenderTransform = new ScaleTransform();
        }
        button.IsEnabledChanged += ButtonEnabledChanged;
        PressedDescriptor.AddValueChanged(button, ButtonPressedChanged);
        // Loaded/Unloaded broadcasts do not reliably reach class handlers; attach the instance
        // Unloaded handler so the registry and subscriptions are released with the visual tree.
        button.Unloaded += ButtonUnloaded;
        TrackButton(button);
        // Start from the resting state without animating on attach. On the first MouseEnter,
        // IsMouseOver is already true here; snapping to hover would make that first hover jump.
        ApplyButtonState(button, false, button.IsPressed && button.IsEnabled, 0);
    }

    private static void TrackButton(Button button)
    {
        // Unloaded normally removes the entry (see DetachButton); also self-heal here so a missed
        // Unloaded can never accumulate stale references or duplicate a button on re-attach.
        for (var i = TrackedButtons.Count - 1; i >= 0; i--)
        {
            if (!TrackedButtons[i].TryGetTarget(out var tracked))
            {
                TrackedButtons.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(tracked, button) ||
                tracked.ReadLocalValue(ButtonWatchedProperty) == DependencyProperty.UnsetValue)
                TrackedButtons.RemoveAt(i);
        }
        if (TrackedButtons.Count >= TrackedTrimThreshold)
        {
            for (var i = TrackedButtons.Count - 1; i >= 0; i--)
                if (!TrackedButtons[i].TryGetTarget(out var live) || !live.IsLoaded)
                    TrackedButtons.RemoveAt(i);
        }
        TrackedButtons.Add(new WeakReference<Button>(button));
    }

    private static void RemoveTrackedButton(Button button)
    {
        for (var i = TrackedButtons.Count - 1; i >= 0; i--)
        {
            if (!TrackedButtons[i].TryGetTarget(out var tracked) || ReferenceEquals(tracked, button))
                TrackedButtons.RemoveAt(i);
        }
    }

    private static void DetachButton(Button button)
    {
        if (button.ReadLocalValue(ButtonWatchedProperty) == DependencyProperty.UnsetValue) return;
        button.ClearValue(ButtonWatchedProperty);
        button.Unloaded -= ButtonUnloaded;
        button.IsEnabledChanged -= ButtonEnabledChanged;
        PressedDescriptor.RemoveValueChanged(button, ButtonPressedChanged);
        RemoveTrackedButton(button);
        if (button.RenderTransform is ScaleTransform { IsFrozen: false } scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
        }
        // A button can unload while hovered or pressed (popup rows, removed history items). Its
        // template border keeps the moved base Opacity, so reset it for a clean re-show.
        if (button.Template?.FindName("Surface", button) is Border surface)
        {
            surface.BeginAnimation(UIElement.OpacityProperty, null);
            surface.Opacity = 1;
        }
    }

    private static void ButtonUnloaded(object sender, RoutedEventArgs e) => DetachButton((Button)sender);

    private static void OnButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Button button) return;
        AttachButton(button);
        if (button.IsLoaded && button.IsEnabled) ApplyButtonState(button, true, button.IsPressed, Hover);
    }

    private static void OnButtonMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Button button && button.IsLoaded) ApplyButtonState(button, false, false, Feedback);
    }

    private static void ButtonPressedChanged(object? sender, EventArgs e)
    {
        if (sender is Button button && button.IsLoaded)
            ApplyButtonState(button, button.IsMouseOver && button.IsEnabled, button.IsPressed, button.IsPressed ? Press : Hover);
    }

    private static void ButtonEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Button button && button.IsLoaded)
            ApplyButtonState(button, button.IsMouseOver && button.IsEnabled, false, Disabled);
    }

    private static void ApplyButtonState(Button button, bool hovered, bool pressed, int ms)
    {
        if (ms <= 0 || !Motion.Enabled)
        {
            // Snap to the resting state when animations are off or this is the initial attach.
            if (button.RenderTransform is ScaleTransform { IsFrozen: false } resting)
            {
                resting.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                resting.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                var factor = button.IsEnabled && pressed ? PressScale(button.ActualWidth)
                    : button.IsEnabled && hovered ? HoverScale(button.ActualWidth) : 1;
                resting.ScaleX = resting.ScaleY = factor;
            }
            // Only the shared template marks its own Surface; custom-templated buttons keep their
            // own hover/press visuals and only receive the common scale feedback.
            if (button.Template?.FindName("Surface", button) is Border restingSurface && GetSmoothSurface(restingSurface))
            {
                restingSurface.BeginAnimation(UIElement.OpacityProperty, null);
                restingSurface.Opacity = !button.IsEnabled ? .45 : pressed ? .6 : hovered ? .8 : 1;
            }
            return;
        }
        if (!button.IsEnabled) pressed = hovered = false;
        if (button.RenderTransform is ScaleTransform { IsFrozen: false } scale)
        {
            var factor = button.IsEnabled && pressed ? PressScale(button.ActualWidth)
                : button.IsEnabled && hovered ? HoverScale(button.ActualWidth) : 1;
            Move(scale, ScaleTransform.ScaleXProperty, factor, ms);
            Move(scale, ScaleTransform.ScaleYProperty, factor, ms);
        }
        if (button.Template?.FindName("Surface", button) is Border surface && GetSmoothSurface(surface))
        {
            var opacity = !button.IsEnabled ? .45 : pressed ? .6 : hovered ? .8 : 1;
            Move(surface, UIElement.OpacityProperty, opacity, ms);
        }
    }

    private static void ResetButtons()
    {
        for (var i = TrackedButtons.Count - 1; i >= 0; i--)
        {
            if (!TrackedButtons[i].TryGetTarget(out var button)) { TrackedButtons.RemoveAt(i); continue; }
            if (!button.IsLoaded) continue;
            ApplyButtonState(button, false, false, 0);
        }
    }
}
