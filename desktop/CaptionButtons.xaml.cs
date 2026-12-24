using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace FinEduApp;

public partial class CaptionButtons : UserControl
{
    private const int WM_NCHITTEST = 0x84, WM_NCMOUSEMOVE = 0xA0, WM_NCMOUSELEAVE = 0x2A2;
    private const int WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONDBLCLK = 0xA3, WM_CANCELMODE = 0x1F;
    private const int WM_MOUSEMOVE = 0x200, WM_LBUTTONUP = 0x202, WM_CAPTURECHANGED = 0x215;
    private const int HTMAXBUTTON = 9, HTRIGHT = 11, HTTOP = 12, HTTOPRIGHT = 14;
    private HwndSource? source;
    private bool hovering;
    private bool pressing;

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetCapture();
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseTracking
    {
        public int Size, Flags;
        public nint Window;
        public int HoverTime;
    }

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref MouseTracking request);
    private Window OwnerWindow => Window.GetWindow(this);

    public CaptionButtons() => InitializeComponent();

    private void Attach(object sender, RoutedEventArgs e)
    {
        var window = OwnerWindow;
        if (window.ResizeMode == ResizeMode.NoResize)
        {
            Minimize.Visibility = Maximize.Visibility = Visibility.Collapsed;
            return;
        }
        source = (HwndSource)PresentationSource.FromVisual(window);
        source.AddHook(HitTest);
    }

    private void Detach(object sender, RoutedEventArgs e)
    {
        if (pressing) EndPress();
        source?.RemoveHook(HitTest);
        source = null;
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(OwnerWindow);
    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(OwnerWindow);
    private void ToggleSize(object sender, RoutedEventArgs e) => ToggleSize();
    private void ToggleSize()
    {
        if (OwnerWindow.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(OwnerWindow);
        else SystemCommands.MaximizeWindow(OwnerWindow);
    }

    private void EndPress()
    {
        pressing = hovering = false;
        Maximize.ClearValue(BackgroundProperty);
        if (GetCapture() == source?.Handle) ReleaseCapture();
    }

    // HTMAXBUTTON enables Snap Layouts but bypasses WPF Button.Click. Capture
    // the press so the release arrives in client coordinates, even outside.
    private nint HitTest(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        try
        {
            return HitTestCore(hwnd, msg, wParam, lParam, ref handled);
        }
        catch
        {
            // This runs inside a Win32 window-message hook: an unhandled WPF resource or layout
            // exception escapes through DispatchMessage and terminates the whole process.
            EndPress();
            return 0;
        }
    }

    private Brush CaptionBrush(string key, string hex) =>
        TryFindResource(key) as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private nint HitTestCore(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if ((msg is WM_NCLBUTTONDOWN or WM_NCLBUTTONDBLCLK) && wParam == HTMAXBUTTON)
        {
            handled = true;
            SetCapture(hwnd);
            pressing = GetCapture() == hwnd;
            if (pressing) Maximize.Background = CaptionBrush("CaptionPressed", "#D6EDE7");
            return 0;
        }
        if (pressing && msg is WM_CAPTURECHANGED or WM_CANCELMODE)
        {
            EndPress();
            return 0;
        }
        if (pressing && msg is WM_MOUSEMOVE or WM_LBUTTONUP)
        {
            handled = true;
            var client = new Point((short)lParam.ToInt64(), (short)(lParam.ToInt64() >> 16));
            var logical = source!.CompositionTarget.TransformFromDevice.Transform(client);
            var local = OwnerWindow.TranslatePoint(logical, Maximize);
            bool inside = new Rect(Maximize.RenderSize).Contains(local);
            if (msg == WM_LBUTTONUP)
            {
                EndPress();
                if (inside) ToggleSize();
            }
            else Maximize.Background = inside ? CaptionBrush("CaptionPressed", "#D6EDE7") : Brushes.Transparent;
            return 0;
        }
        if (msg == WM_NCHITTEST && Maximize.IsVisible)
        {
            var screen = new Point((short)lParam.ToInt64(), (short)(lParam.ToInt64() >> 16));
            var point = PointFromScreen(screen);
            if (point.X < 0 || point.X >= ActualWidth || point.Y < 0 || point.Y >= ActualHeight) return 0;
            var window = OwnerWindow;
            if (window.WindowState == WindowState.Normal)
            {
                // Interactive chrome otherwise overrides the frame at the top-right corner.
                var border = WindowChrome.GetWindowChrome(window).ResizeBorderThickness;
                bool top = point.Y < border.Top, right = point.X >= ActualWidth - border.Right;
                if (top || right)
                {
                    handled = true;
                    return top ? (right ? HTTOPRIGHT : HTTOP) : HTRIGHT;
                }
            }
            if (new Rect(Maximize.RenderSize).Contains(Maximize.PointFromScreen(screen)))
            {
                handled = true;
                return HTMAXBUTTON;
            }
        }
        else if (!pressing && msg is WM_NCMOUSEMOVE or WM_NCMOUSELEAVE)
        {
            bool over = msg == WM_NCMOUSEMOVE && wParam == HTMAXBUTTON;
            if (over == hovering) return 0;
            hovering = over;
            if (over)
            {
                const int TME_LEAVE = 2, TME_NONCLIENT = 16;
                var request = new MouseTracking { Size = Marshal.SizeOf<MouseTracking>(),
                    Flags = TME_LEAVE | TME_NONCLIENT, Window = hwnd };
                TrackMouseEvent(ref request);
                Maximize.Background = CaptionBrush("Line", "#DCE5E6");
            }
            else Maximize.ClearValue(BackgroundProperty);
        }
        return 0;
    }
}
