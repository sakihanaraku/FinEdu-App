using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace FinEduApp;

// The physical scroll presenter normally moves 16 DIPs per system line, less than
// one line of the reading view. Keep fractional wheel deltas and the OS line count.
internal sealed class ReadingWheel
{
    private ScrollViewer? pending;
    private double target;

    internal bool TryScroll(ScrollViewer viewer, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || viewer.ScrollableHeight <= 0 ||
            Keyboard.Modifiers != ModifierKeys.None) return false;
        var lines = SystemParameters.WheelScrollLines;
        if (lines <= 0) return false; // retain native page scrolling / disabled wheel

        // ScrollViewer applies offsets during layout. Use the last requested position for
        // a burst of wheel packets, otherwise they all start at the same stale offset.
        var start = pending == viewer ? target : viewer.VerticalOffset;
        target = Math.Clamp(start - e.Delta / 120d * lines * 32, 0, viewer.ScrollableHeight);
        e.Handled = true;
        if (target == start) return true;
        viewer.ScrollToVerticalOffset(target);
        if (pending == null)
            viewer.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => pending = null));
        pending = viewer;
        return true;
    }
}

public sealed class ReadingScrollViewer : ScrollViewer
{
    private readonly ReadingWheel wheel = new();
    public event EventHandler? ScrollingUp;

    // Bubble phase: a scrollable reasoning panel gets first refusal. Compact Markdown
    // forwards its wheel here as well, so text and empty bubble space move identically.
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!e.Handled && e.Delta > 0 && ScrollableHeight > 0 && SystemParameters.WheelScrollLines != 0)
            ScrollingUp?.Invoke(this, EventArgs.Empty);
        if (!wheel.TryScroll(this, e)) base.OnMouseWheel(e);
    }
}
