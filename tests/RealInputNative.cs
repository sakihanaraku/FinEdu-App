using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FinEduTests;

/// <summary>
/// Stage 10A addendum (m01947): real Win32 input injected ONLY into the isolated, freshly
/// created synthetic FinEdu test window owned by this process. Cursor is restored afterwards.
/// Used by QuoteChecks --real-input and ExcerptChecks --real-input.
/// </summary>
internal static class RealInputNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public INPUTUNION U; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Finds a visible #32770 dialog owned by the CURRENT process and owned by the given window.
    /// Non-current-process windows are discarded before any class/title is read.
    /// </summary>
    public static IntPtr FindOwnedDialog(int pid, IntPtr owner, string expectedTitle, out string diag)
    {
        IntPtr found = IntPtr.Zero;
        var seen = new List<string>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var wpid);
            if (wpid != pid || !IsWindowVisible(h)) return true; // never inspect other processes' windows
            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != "#32770") return true;
            var own = GetWindow(h, 4); // GW_OWNER
            var title = new StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            seen.Add("hwnd=" + h + " ownerMatch=" + (own == owner) + " titleMatch=" + (title.ToString() == expectedTitle));
            if (own == owner && (expectedTitle.Length == 0 || title.ToString() == expectedTitle)) found = h;
            return true;
        }, IntPtr.Zero);
        diag = string.Join("; ", seen);
        return found;
    }

    public static bool CloseOwnedDialog(IntPtr hwnd) => PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
    public static void FocusDialog(IntPtr hwnd) { ShowWindow(hwnd, 5); SetForegroundWindow(hwnd); }
    public static bool IsForeground(IntPtr hwnd) => GetForegroundWindow() == hwnd;
    public static bool IsVisibleWindow(IntPtr hwnd) => IsWindowVisible(hwnd);

    private const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, WHEEL = 0x0800;
    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    public static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    public static Point Center(FrameworkElement e) => e.PointToScreen(new Point(e.ActualWidth / 2, e.ActualHeight / 2));

    public static void LeftClick(Point screen)
    {
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        Thread.Sleep(50);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    public static void LeftDrag(Point from, Point to, int steps = 24)
    {
        SetCursorPos((int)Math.Round(from.X), (int)Math.Round(from.Y));
        Thread.Sleep(80);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(100);
        for (int i = 1; i <= steps; i++)
        {
            var x = from.X + (to.X - from.X) * i / steps;
            var y = from.Y + (to.Y - from.Y) * i / steps;
            SetCursorPos((int)Math.Round(x), (int)Math.Round(y));
            Thread.Sleep(22);
        }
        Thread.Sleep(120);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    public static void Wheel(Point at, int delta)
    {
        SetCursorPos((int)Math.Round(at.X), (int)Math.Round(at.Y));
        Thread.Sleep(80);
        mouse_event(WHEEL, 0, 0, unchecked((uint)delta), UIntPtr.Zero);
    }

    private static INPUT Kb(ushort vk, ushort scan, uint flags) => new INPUT { type = 1, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };

    public static void Vk(ushort vk, bool up)
    {
        var scan = (ushort)MapVirtualKey(vk, 0);
        var a = new[] { Kb(vk, scan, up ? KEYEVENTF_KEYUP : 0u) };
        if (SendInput(1, a, Marshal.SizeOf<INPUT>()) != 1) throw new InvalidOperationException("SendInput(VK) blocked");
    }

    public static void TypeUnicode(string text)
    {
        foreach (var ch in text)
        {
            var down = new[] { Kb(0, ch, KEYEVENTF_UNICODE) };
            var up = new[] { Kb(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP) };
            if (SendInput(1, down, Marshal.SizeOf<INPUT>()) != 1 || SendInput(1, up, Marshal.SizeOf<INPUT>()) != 1)
                throw new InvalidOperationException("SendInput(Unicode) blocked");
            Thread.Sleep(18);
        }
    }

    public static (int X, int Y) SaveCursor() { GetCursorPos(out var p); return (p.X, p.Y); }
    public static void RestoreCursor((int X, int Y) p) => SetCursorPos(p.X, p.Y);

    public static void Focus(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        ShowWindow(hwnd, 5);
        SetForegroundWindow(hwnd);
        window.Activate();
        Pump(350);
    }

    public static void MakeVisibleOnScreen(Window window)
    {
        var area = SystemParameters.WorkArea;
        window.WindowState = WindowState.Normal;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = area.Left + 16;
        window.Top = area.Top + 12;
        window.Width = Math.Max(1100, area.Width - 32);
        window.Height = Math.Max(720, area.Height - 24);
        window.Topmost = true;
        window.ShowInTaskbar = false;
        window.ShowActivated = true;
        window.Opacity = 1;
        window.Show();
        Focus(window);
        window.UpdateLayout();
        Pump(400);
        Focus(window);
        Pump(250);
    }

    public static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    public static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in Descendants<T>(c)) yield return x;
        }
    }
}
