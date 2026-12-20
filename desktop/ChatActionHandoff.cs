using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FinEduApp;

/// <summary>
/// Hands the composer's single circular action slot between the send arrow and the stop square.
/// The business state (which button is interactive, whether stop is enabled and whether a stop is
/// already in flight) switches before the 120 ms opacity handoff starts; a double click cannot
/// reach the newly arrived action, and Run.IsEnabled stays owned by RefreshInput.
/// </summary>
public sealed class ChatActionHandoff
{
    private readonly Button send;
    private readonly Button stop;
    private readonly FrameworkElement slot;
    private readonly HashSet<object> stopping = new(ReferenceEqualityComparer.Instance);
    private bool sendShown;
    private bool initialized;
    private int fadeVersion;

    public bool SendActive { get; private set; } = true;
    public bool StopActive { get; private set; }
    public int Transitions { get; private set; }

    public ChatActionHandoff(Button send, Button stop, FrameworkElement slot)
    {
        this.send = send;
        this.stop = stop;
        this.slot = slot;
        send.PreviewMouseLeftButtonDown += GuardPointerDown;
        stop.PreviewMouseLeftButtonDown += GuardPointerDown;
    }

    /// <summary>Only the first click of a mouse gesture may reach a chat action.</summary>
    public static bool AcceptsPointerDown(int clickCount) => clickCount <= 1;

    private static void GuardPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (!AcceptsPointerDown(e.ClickCount)) e.Handled = true;
    }

    /// <summary>Returns false while a cancel request for the same entry is already awaiting a reply.</summary>
    public bool TryBeginStop(object entry) => stopping.Add(entry);
    public void EndStop(object entry) => stopping.Remove(entry);

    public void Sync(bool conversation, bool canStop, bool animate = true)
    {
        var showStop = conversation && canStop;
        var showSend = !showStop;
        SendActive = showSend;
        StopActive = showStop;

        // Run changes styles between the circular chat arrow and the auto-sized task label.
        // ActualWidth still describes the previous layout here. Carry Auto (NaN) through
        // even when the mode changes without a send/stop transition.
        slot.Width = showStop ? stop.Width : send.Width;

        // Business state first: incoming action is live, outgoing action cannot receive input, and
        // stop is enabled only while it is the current action. Run.IsEnabled is never touched here.
        send.IsHitTestVisible = showSend;
        stop.IsHitTestVisible = showStop;
        stop.IsEnabled = showStop;
        if (initialized && showSend == sendShown) return;

        var wasInitialized = initialized;
        initialized = true;
        sendShown = showSend;
        var sendWasVisible = send.Visibility == Visibility.Visible;
        var stopWasVisible = stop.Visibility == Visibility.Visible;
        var motion = animate && wasInitialized && Motion.Enabled && send.IsLoaded && stop.IsLoaded;
        if (!motion)
        {
            Settle();
            return;
        }

        Transitions++;
        var version = ++fadeVersion;
        var incoming = showSend ? send : stop;
        var outgoing = showSend ? stop : send;
        // Capture effective opacities before clearing timelines so reversing mid-fade continues
        // from the value actually on screen.
        var sendFrom = sendWasVisible ? send.Opacity : 0;
        var stopFrom = stopWasVisible ? stop.Opacity : 0;

        // Both buttons share the same Grid slot; both keep a resting base opacity of 1 while an
        // opacity timeline (FillBehavior.Stop) plays from whatever is currently on screen.
        incoming.BeginAnimation(UIElement.OpacityProperty, null);
        outgoing.BeginAnimation(UIElement.OpacityProperty, null);
        incoming.Opacity = outgoing.Opacity = 1;
        incoming.Visibility = Visibility.Visible;
        var fadeIn = Motion.Tween(showSend ? sendFrom : stopFrom, 1, Motion.Feedback);
        fadeIn.Completed += (_, _) => FinishFade(version);
        incoming.BeginAnimation(UIElement.OpacityProperty, fadeIn);

        if (outgoing.Visibility == Visibility.Visible)
        {
            var outgoingFrom = showSend ? stopFrom : sendFrom;
            outgoing.BeginAnimation(UIElement.OpacityProperty, Motion.Tween(outgoingFrom, 0, Motion.Feedback));
        }
    }

    public void Settle()
    {
        fadeVersion++;
        send.BeginAnimation(UIElement.OpacityProperty, null);
        stop.BeginAnimation(UIElement.OpacityProperty, null);
        send.Opacity = stop.Opacity = 1;
        send.Visibility = SendActive ? Visibility.Visible : Visibility.Collapsed;
        stop.Visibility = StopActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FinishFade(int version)
    {
        if (version != fadeVersion) return;
        Settle();
    }

}
