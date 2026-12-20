using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace FinEduApp;

/// <summary>
/// Keeps a non-interactive frame behind the composer in sync with the composer's native bounds.
/// The Prompt keeps its own 40–132 measurement, caret and IME behaviour; only the frame's own
/// Canvas.Top/Height tween. Two native layout cases are animated:
/// <list type="bullet">
/// <item>top-fixed growth (top row / slot fixed): only Height moves, Top stays put;</item>
/// <item>bottom-anchored growth (chat composer in a bottom Auto row, above is a * row): Top moves
/// up while Height grows, and both are driven by one Storyboard clock so Top + Height (the bottom
/// edge) stays constant on every frame, including mid-flight reversals.</item>
/// </list>
/// Moves that change the bottom edge, width changes and slot changes snap so the visual box never
/// drifts away from the content or the other controls.
/// </summary>
public sealed class ComposerFrameMotion
{
    private const double Epsilon = .25;
    private const double BottomTolerance = .75;

    private readonly Canvas layer;
    private readonly Border frame;
    private readonly FrameworkElement target;
    private Rect targetRect;
    private bool hasRect;
    private int geometryVersion;
    private Storyboard? bottomStoryboard;

    public int AnimatedHeightChanges { get; private set; }
    public int AnimatedBottomAnchoredChanges { get; private set; }
    public int SnappedChanges { get; private set; }
    public bool IsAnimating { get; private set; }
    public Rect TargetRect => targetRect;
    public double FrameHeight => double.IsNaN(frame.Height) ? frame.ActualHeight : frame.Height;
    public double FrameTop => Canvas.GetTop(frame);
    /// <summary>Effective bottom edge of the frame: animated Top + animated Height.</summary>
    public double FrameBottom => FrameTop + FrameHeight;
    public double TargetBottom => targetRect.Y + targetRect.Height;
    public double NativeHeight => target.ActualHeight;

    public ComposerFrameMotion(Canvas layer, Border frame, FrameworkElement target)
    {
        this.layer = layer;
        this.frame = frame;
        this.target = target;
        frame.IsHitTestVisible = false;
        frame.Visibility = Visibility.Collapsed;
        // LayoutUpdated only follows native layout changes. The frame's own layout passes see the
        // same targetRect and return immediately, so the tween cannot feed back into this loop.
        target.LayoutUpdated += (_, _) => Sync();
        layer.SizeChanged += (_, _) => Sync();
        // The first LayoutUpdated can arrive before the target is fully loaded (ActualWidth/Height
        // still zero); Loaded guarantees one more sync once the initial arrange has completed.
        target.Loaded += (_, _) => Sync();
        layer.Loaded += (_, _) => Sync();
    }

    /// <summary>Settle the frame at the target's current bounds without animating.</summary>
    public void Snap()
    {
        if (!hasRect)
        {
            Sync();
            return;
        }
        var target = targetRect;
        ClearGeometryAnimations();
        SnapTo(target, true);
    }

    public void Sync()
    {
        if (!target.IsLoaded || target.ActualWidth <= .5 || target.ActualHeight <= .5)
        {
            if (IsAnimating || bottomStoryboard != null || frame.Visibility == Visibility.Visible)
            {
                ClearGeometryAnimations();
                frame.Visibility = Visibility.Collapsed;
            }
            return;
        }
        var origin = target.TranslatePoint(new Point(0, 0), layer);
        var current = new Rect(origin.X, origin.Y, target.ActualWidth, target.ActualHeight);
        if (!hasRect || frame.Visibility != Visibility.Visible)
        {
            ClearGeometryAnimations();
            SnapTo(current, false);
            SnappedChanges++;
            return;
        }

        var sameWidth = Math.Abs(current.X - targetRect.X) < Epsilon &&
                        Math.Abs(current.Width - targetRect.Width) < Epsilon;
        var topMoved = Math.Abs(current.Y - targetRect.Y) > Epsilon;
        var heightChanged = Math.Abs(current.Height - targetRect.Height) > Epsilon;
        if (sameWidth && !topMoved && !heightChanged) return;

        // The native composer sits in a bottom Auto row in chat: growing moves Top up and Height
        // up by the same amount, so the bottom edge does not move. Detect that geometry explicitly
        // instead of mistaking the Top change for a slot move.
        var bottomFixed = sameWidth &&
                          Math.Abs((targetRect.Y + targetRect.Height) - (current.Y + current.Height)) <= BottomTolerance;

        if (!Motion.Enabled || !target.IsVisible || !sameWidth || !heightChanged || (topMoved && !bottomFixed))
        {
            ClearGeometryAnimations();
            SnapTo(current, true);
            SnappedChanges++;
            return;
        }

        if (bottomFixed)
        {
            AnimateBottomAnchored(current);
            return;
        }
        AnimateHeightOnly(current);
    }

    private void AnimateHeightOnly(Rect current)
    {
        var from = FrameHeight;
        ClearGeometryAnimations();
        if (Math.Abs(from - current.Height) <= Epsilon)
        {
            SnapTo(current, true);
            SnappedChanges++;
            return;
        }
        var version = ++geometryVersion;
        targetRect = current;
        Canvas.SetLeft(frame, current.X);
        Canvas.SetTop(frame, current.Y);
        frame.Width = current.Width;
        frame.Visibility = Visibility.Visible;
        // Set the resting base to the new bounds, then tween from the value currently on screen.
        // A newer native height reads that in-flight value, so quick line deletions reverse smoothly.
        frame.Height = current.Height;
        IsAnimating = true;
        AnimatedHeightChanges++;
        var tween = Motion.Tween(from, current.Height, Motion.Composer);
        tween.Completed += (_, _) =>
        {
            if (version != geometryVersion) return;
            frame.BeginAnimation(FrameworkElement.HeightProperty, null);
            frame.Height = targetRect.Height;
            IsAnimating = false;
        };
        frame.BeginAnimation(FrameworkElement.HeightProperty, tween);
    }

    /// <summary>
    /// Bottom-anchored growth/shrink: Top and Height are driven by one Storyboard with identical
    /// duration, easing and clock, so Top + Height (the bottom edge) is constant at every tick. The
    /// tween starts from the frame's currently visible Top and Height, which makes mid-flight
    /// reversal continue from the on-screen geometry.
    /// </summary>
    private void AnimateBottomAnchored(Rect current)
    {
        var fromTop = FrameTop;
        var fromHeight = FrameHeight;
        var fromBottom = fromTop + fromHeight;
        var targetBottom = current.Y + current.Height;
        ClearGeometryAnimations();
        if (Math.Abs(fromHeight - current.Height) <= Epsilon || Math.Abs(fromBottom - targetBottom) > 1.25)
        {
            // Nothing to grow, or the visible bottom was not actually anchored (e.g. the layout
            // changed bottom anchors while a top-fixed height tween was in flight): snap cleanly.
            SnapTo(current, true);
            SnappedChanges++;
            return;
        }

        var version = ++geometryVersion;
        targetRect = current;
        Canvas.SetLeft(frame, current.X);
        frame.Width = current.Width;
        frame.Visibility = Visibility.Visible;
        // Resting base equals the new native bounds; both animations use FillBehavior.Stop and
        // share the Storyboard clock, so there is no one-frame drift between Top and Height.
        frame.Height = current.Height;
        Canvas.SetTop(frame, current.Y);
        IsAnimating = true;
        AnimatedHeightChanges++;
        AnimatedBottomAnchoredChanges++;

        var topTween = Motion.Tween(fromTop, current.Y, Motion.Composer);
        var heightTween = Motion.Tween(fromHeight, current.Height, Motion.Composer);
        var board = new Storyboard();
        board.Children.Add(topTween);
        board.Children.Add(heightTween);
        Storyboard.SetTarget(topTween, frame);
        Storyboard.SetTargetProperty(topTween, new PropertyPath("(Canvas.Top)"));
        Storyboard.SetTarget(heightTween, frame);
        Storyboard.SetTargetProperty(heightTween, new PropertyPath(FrameworkElement.HeightProperty));
        bottomStoryboard = board;
        board.Completed += (_, _) =>
        {
            if (version != geometryVersion) return;
            bottomStoryboard = null;
            frame.BeginAnimation(Canvas.TopProperty, null);
            frame.BeginAnimation(FrameworkElement.HeightProperty, null);
            Canvas.SetTop(frame, targetRect.Y);
            frame.Height = targetRect.Height;
            IsAnimating = false;
        };
        board.Begin(frame, true);
    }

    private void ClearGeometryAnimations()
    {
        geometryVersion++;
        if (bottomStoryboard is { } board)
        {
            bottomStoryboard = null;
            try { board.Stop(frame); } catch (InvalidOperationException) { }
            try { board.Remove(frame); } catch (InvalidOperationException) { }
        }
        frame.BeginAnimation(Canvas.TopProperty, null);
        frame.BeginAnimation(FrameworkElement.HeightProperty, null);
        IsAnimating = false;
    }

    private void SnapTo(Rect rect, bool hadPrevious)
    {
        geometryVersion++;
        if (bottomStoryboard is { } board)
        {
            bottomStoryboard = null;
            try { board.Stop(frame); } catch (InvalidOperationException) { }
            try { board.Remove(frame); } catch (InvalidOperationException) { }
        }
        frame.BeginAnimation(Canvas.TopProperty, null);
        frame.BeginAnimation(FrameworkElement.HeightProperty, null);
        targetRect = rect;
        hasRect = hadPrevious || rect.Width > 0;
        Canvas.SetLeft(frame, rect.X);
        Canvas.SetTop(frame, rect.Y);
        frame.Width = rect.Width;
        frame.Height = rect.Height;
        frame.Visibility = Visibility.Visible;
        IsAnimating = false;
    }
}
