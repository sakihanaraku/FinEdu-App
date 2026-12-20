using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// The collapsible thinking chain of one answer. The header toggles the body, which is a bounded
/// scroll area because a reasoning model can return far more text than fits on screen. An empty
/// text collapses the whole control, so callers can bind it straight to an optional reasoning
/// string without extra visibility logic.
/// </summary>
public partial class ThinkingPanel : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(ThinkingPanel), new PropertyMetadata("", OnTextChanged));

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(ThinkingPanel),
        new PropertyMetadata(false, OnExpandedChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public ThinkingPanel()
    {
        InitializeComponent();
        Chevron.RenderTransformOrigin = new Point(.5, .5);
        Chevron.RenderTransform = arrow;
        Loaded += (_, _) =>
        {
            Motion.AnimationSettingChanged -= OnMotionSettingChanged;
            Motion.AnimationSettingChanged += OnMotionSettingChanged;
            if (!Motion.Enabled) Settle();
        };
        Unloaded += (_, _) =>
        {
            Motion.AnimationSettingChanged -= OnMotionSettingChanged;
            StopTimelines();
        };
        UpdateVisual();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var panel = (ThinkingPanel)d;
        var appended = e.OldValue is string { Length: > 0 } old && e.NewValue is string next &&
                       next.StartsWith(old, StringComparison.Ordinal);
        // Appended snapshots belong to the current answer. Preserve the reader's scroll position.
        if (!appended)
        {
            panel.SetCurrentValue(IsExpandedProperty, false);
            panel.Scroller.ScrollToHome();
        }
        panel.UpdateVisual(appended);
    }

    private static void OnExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ThinkingPanel panel) panel.UpdateVisual();
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (Visibility != Visibility.Visible) return;
        SetCurrentValue(IsExpandedProperty, !IsExpanded);
    }

    private readonly RotateTransform arrow = new();
    private int revealVersion;
    private bool showingBody;
    private bool heightAnimating;

    private void ShowBody(bool expanded)
    {
        var version = ++revealVersion;
        var start = RevealHost.IsVisible ? RevealHost.ActualHeight : 0;
        heightAnimating = false;
        RevealHost.BeginAnimation(HeightProperty, null);
        RevealHost.Height = double.NaN;
        Motion.Move(arrow, RotateTransform.AngleProperty, expanded ? 180 : 0, Motion.Reveal);
        if (!IsLoaded || !IsVisible || !Motion.Enabled || ActualWidth <= 0)
        {
            RevealHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        RevealHost.Visibility = Visibility.Visible;
        Body.Measure(new Size(ActualWidth, double.PositiveInfinity));
        var target = expanded ? Body.DesiredSize.Height : 0;
        if (Math.Abs(target - start) < 0.5)
        {
            if (!expanded) RevealHost.Visibility = Visibility.Collapsed;
            return;
        }
        heightAnimating = true;
        var animation = Motion.Tween(start, target, Motion.Reveal);
        animation.Completed += (_, _) =>
        {
            if (version != revealVersion) return;
            heightAnimating = false;
            RevealHost.BeginAnimation(HeightProperty, null);
            RevealHost.Height = double.NaN;
            if (!expanded) RevealHost.Visibility = Visibility.Collapsed;
        };
        RevealHost.BeginAnimation(HeightProperty, animation);
        if (expanded)
        {
            Motion.Enter(Body, -3);
            Scroller.ScrollToHome();
        }
    }

    /// <summary>Grow an in-flight reveal to follow appended reasoning without restarting the arrow.</summary>
    private void RetargetHeight()
    {
        if (!heightAnimating || !IsLoaded || !IsVisible || ActualWidth <= 0) return;
        Body.Measure(new Size(ActualWidth, double.PositiveInfinity));
        var target = Body.DesiredSize.Height;
        var current = RevealHost.ActualHeight;
        if (target <= current + 0.5) return;
        var version = ++revealVersion;
        var animation = Motion.Tween(current, target, 140);
        animation.Completed += (_, _) =>
        {
            if (version != revealVersion) return;
            heightAnimating = false;
            RevealHost.BeginAnimation(HeightProperty, null);
            RevealHost.Height = double.NaN;
        };
        RevealHost.BeginAnimation(HeightProperty, animation);
    }

    private void Settle()
    {
        heightAnimating = false;
        revealVersion++;
        RevealHost.BeginAnimation(HeightProperty, null);
        RevealHost.Height = double.NaN;
        RevealHost.Visibility = showingBody ? Visibility.Visible : Visibility.Collapsed;
        arrow.BeginAnimation(RotateTransform.AngleProperty, null);
        arrow.Angle = showingBody ? 180 : 0;
    }

    private void StopTimelines()
    {
        heightAnimating = false;
        revealVersion++;
        RevealHost.BeginAnimation(HeightProperty, null);
        RevealHost.Height = double.NaN;
        RevealHost.Visibility = showingBody ? Visibility.Visible : Visibility.Collapsed;
        arrow.BeginAnimation(RotateTransform.AngleProperty, null);
        arrow.Angle = showingBody ? 180 : 0;
    }

    private void OnMotionSettingChanged(object? sender, EventArgs e)
    {
        if (!Motion.Enabled) Settle();
    }

    private void UpdateVisual(bool appended = false)
    {
        var oldText = BodyText.Text;
        var text = (Text ?? "").Trim();
        var hasText = text.Length > 0;
        var expanded = hasText && IsExpanded;
        var append = appended && hasText && oldText.Length > 0 && text.StartsWith(oldText, StringComparison.Ordinal);
        var offset = Scroller.VerticalOffset;
        var followEnd = Scroller.ScrollableHeight <= 0 || Scroller.ScrollableHeight - Scroller.VerticalOffset <= 8;

        if (!hasText)
        {
            revealVersion++;
            heightAnimating = false;
            RevealHost.BeginAnimation(HeightProperty, null);
            RevealHost.Height = double.NaN;
            RevealHost.Visibility = Visibility.Collapsed;
            arrow.BeginAnimation(RotateTransform.AngleProperty, null);
            arrow.Angle = 0;
            showingBody = false;
            BodyText.Text = "";
        }
        else
        {
            BodyText.Text = text;
            if (expanded != showingBody)
            {
                showingBody = expanded;
                ShowBody(expanded);
            }
            else if (expanded && append)
            {
                // Streaming reasoning must not yank a reader who scrolled up, and must not restart
                // the reveal when the body is already open.
                RetargetHeight();
                var restoreOffset = offset;
                var toEnd = followEnd;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!showingBody || !(hasText && IsExpanded) || BodyText.Text != text) return;
                    if (toEnd) Scroller.ScrollToEnd();
                    else Scroller.ScrollToVerticalOffset(Math.Min(restoreOffset, Scroller.ScrollableHeight));
                }));
            }
        }
        Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        State.Text = expanded ? "收起" : "展开";
        Toggle.IsEnabled = hasText;
        ToolTip = expanded ? "点击收起思考过程" : "点击展开思考过程";
        AutomationProperties.SetAutomationId(this, "ThinkingPanel");
        AutomationProperties.SetName(Toggle, hasText
            ? $"思考过程，共 {text.Length} 字，{(expanded ? "已展开" : "已收起")}"
            : "思考过程");
        AutomationProperties.SetHelpText(Toggle, expanded ? "点击收起思考过程" : "点击展开思考过程");
        AutomationProperties.SetName(Scroller, "思考内容");
    }

    private readonly ReadingWheel readingWheel = new();

    private void ForwardWheel(object sender, MouseWheelEventArgs e)
    {
        // Keep the wheel useful inside a short body: only consume it while the body itself scrolls.
        var scrollable = Scroller.ScrollableHeight > 0;
        if (scrollable && (e.Delta > 0 ? Scroller.VerticalOffset > 0 : Scroller.VerticalOffset < Scroller.ScrollableHeight))
        {
            readingWheel.TryScroll(Scroller, e);
            return;
        }
        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = this,
        };
        if (VisualTreeHelper.GetParent(this) is UIElement parent)
            parent.RaiseEvent(forwarded);
    }
}
