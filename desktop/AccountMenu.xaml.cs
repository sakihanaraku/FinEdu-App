using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// Account menu anchored to the sidebar's account button: 设置 / 退出登录.
/// The popup keeps the same open/close rhythm as <see cref="ModelMenu"/> and dismisses on
/// outside press, Escape, window deactivation or window move/resize.
/// </summary>
public partial class AccountMenu : UserControl
{
    private const double SurfaceWidth = 212;

    internal event Action? SettingsRequested;
    internal event Action? LogoutRequested;

    private Window? owner;
    private FrameworkElement? anchor;
    private bool closing;
    private int motionVersion;

    internal bool IsOpen => Menu.IsOpen;

    public AccountMenu()
    {
        InitializeComponent();
        Loaded += (_, _) => HookWindow();
        Unloaded += (_, _) => UnhookWindow();
    }

    internal void Toggle(FrameworkElement target)
    {
        if (Menu.IsOpen)
        {
            if (closing) Reopen();
            else Close();
            return;
        }
        Open(target);
    }

    internal void Open(FrameworkElement target)
    {
        anchor = target;
        Menu.PlacementTarget = target;
        closing = false;
        motionVersion++;
        Position();
        Menu.IsOpen = true;
    }

    internal void Close(bool animate = true)
    {
        if (!Menu.IsOpen || closing) return;
        if (!animate || !Motion.Enabled || !Surface.IsLoaded)
        {
            FinishClose();
            return;
        }
        closing = true;
        var version = ++motionVersion;
        var fade = Motion.Tween(Surface.Opacity, 0, Motion.Menu);
        fade.FillBehavior = FillBehavior.HoldEnd;
        fade.Completed += (_, _) =>
        {
            if (version == motionVersion) FinishClose();
        };
        Surface.BeginAnimation(OpacityProperty, fade);
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            var sx = Motion.Tween(scale.ScaleX, .985, Motion.Menu);
            var sy = Motion.Tween(scale.ScaleY, .985, Motion.Menu);
            sx.FillBehavior = FillBehavior.HoldEnd;
            sy.FillBehavior = FillBehavior.HoldEnd;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
        }
    }

    private void FinishClose()
    {
        closing = false;
        motionVersion++;
        Menu.IsOpen = false;
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
        }
    }

    private void Reopen()
    {
        if (!Menu.IsOpen) return;
        closing = false;
        motionVersion++;
        if (!Motion.Enabled)
        {
            Surface.BeginAnimation(OpacityProperty, null);
            Surface.Opacity = 1;
            if (Surface.RenderTransform is ScaleTransform resting)
            {
                resting.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                resting.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                resting.ScaleX = resting.ScaleY = 1;
            }
            return;
        }
        var fade = Motion.Tween(Surface.Opacity, 1, Motion.Menu);
        fade.Completed += (_, _) =>
        {
            if (Surface.RenderTransform is ScaleTransform done)
            {
                done.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                done.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                done.ScaleX = done.ScaleY = 1;
            }
        };
        Surface.BeginAnimation(OpacityProperty, fade);
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Motion.Tween(scale.ScaleX, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Tween(scale.ScaleY, 1, Motion.Menu));
        }
    }

    private void MenuOpened(object? sender, EventArgs e)
    {
        closing = false;
        motionVersion++;
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        var scale = new ScaleTransform(1, 1);
        Surface.RenderTransformOrigin = new Point(.12, 1);
        Surface.RenderTransform = scale;
        if (Motion.Enabled)
        {
            Surface.BeginAnimation(OpacityProperty, Motion.Tween(0, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Motion.Tween(.965, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Tween(.965, 1, Motion.Menu));
        }
        // Focus the surface rather than a row so a mouse-opened menu shows no preselected row;
        // Tab then walks the rows and Escape still closes from anywhere inside the popup.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => Surface.Focus()));
    }

    private void Position()
    {
        var window = Window.GetWindow(this);
        if (window == null || anchor == null) return;
        var pos = anchor.TranslatePoint(new Point(0, 0), window);
        // Placement=Top anchors the popup at the anchor's left edge (the 12px shadow margin is
        // part of the placement), so the surface already starts at pos.X + HorizontalOffset.
        var desiredLeft = Math.Clamp(pos.X, 8, Math.Max(8, window.ActualWidth - SurfaceWidth - 8));
        Menu.HorizontalOffset = desiredLeft - pos.X;
        Menu.VerticalOffset = -6;
    }

    private void HookWindow()
    {
        if (owner != null || Window.GetWindow(this) is not { } window) return;
        owner = window;
        owner.PreviewMouseDown += WindowPreviewMouseDown;
        owner.Deactivated += WindowDeactivated;
        owner.LocationChanged += WindowMoved;
        owner.SizeChanged += WindowMoved;
    }

    private void UnhookWindow()
    {
        if (owner == null) return;
        owner.PreviewMouseDown -= WindowPreviewMouseDown;
        owner.Deactivated -= WindowDeactivated;
        owner.LocationChanged -= WindowMoved;
        owner.SizeChanged -= WindowMoved;
        owner = null;
    }

    private void WindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!Menu.IsOpen) return;
        // The account button toggles the menu itself.
        if (anchor != null && anchor.IsMouseOver) return;
        // Presses inside the popup can be tunneled through the owner window; keep them open.
        if (IsWithinMenu(e.OriginalSource as DependencyObject)) return;
        Close();
    }

    private bool IsWithinMenu(DependencyObject? source)
    {
        for (var node = source; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, Menu.Child)) return true;
        }
        return false;
    }

    private void WindowDeactivated(object? sender, EventArgs e)
    {
        if (Menu.IsOpen) Close(animate: false);
    }

    private void WindowMoved(object? sender, EventArgs e)
    {
        if (Menu.IsOpen) Close(animate: false);
    }

    private void MenuPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void PickSettings(object sender, RoutedEventArgs e)
    {
        FinishClose();
        SettingsRequested?.Invoke();
    }

    private void PickLogout(object sender, RoutedEventArgs e)
    {
        FinishClose();
        LogoutRequested?.Invoke();
    }
}
