using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace InputChecks;

/// <summary>
/// Stage 10A addendum (m01703): real OS-level input (SetCursorPos + mouse_event left button / wheel,
/// SendInput Unicode/VK keys) against a dedicated, Topmost, synthetic WPF window that belongs only
/// to this test process. Not a product window and no real data. The previous test matrix raised
/// in-process RoutedEvents / set properties; this check verifies the actual Win32 input path too.
/// Cursor and foreground window are restored afterwards.
/// </summary>
internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public INPUTUNION U; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    private const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, WHEEL = 0x0800, WHEELDELTA = 0x00200;
    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    private static void Pump(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static Point Center(FrameworkElement e) => e.PointToScreen(new Point(e.ActualWidth / 2, e.ActualHeight / 2));

    private static void LeftClick(Point screen)
    {
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        Thread.Sleep(40);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    private static void Wheel(int delta)
    {
        mouse_event(WHEEL, 0, 0, unchecked((uint)delta), UIntPtr.Zero);
    }

    private static INPUT Kb(ushort vk, ushort scan, uint flags) => new INPUT
    {
        type = 1, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private static void Vk(ushort vk, bool up)
    {
        var scan = (ushort)MapVirtualKey(vk, 0);
        var a = new[] { Kb(vk, scan, up ? KEYEVENTF_KEYUP : 0u) };
        if (SendInput(1, a, Marshal.SizeOf<INPUT>()) != 1) throw new InvalidOperationException("SendInput(VK) blocked");
    }

    private static void TypeUnicode(string text)
    {
        foreach (var ch in text)
        {
            var down = new[] { Kb(0, ch, KEYEVENTF_UNICODE) };
            var up = new[] { Kb(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP) };
            if (SendInput(1, down, Marshal.SizeOf<INPUT>()) != 1 || SendInput(1, up, Marshal.SizeOf<INPUT>()) != 1)
                throw new InvalidOperationException("SendInput(Unicode) blocked");
            Thread.Sleep(15);
        }
    }

    [STAThread]
    private static int Main()
    {
        var log = new List<string>();
        var fails = 0;
        void Check(bool ok, string msg)
        {
            log.Add((ok ? "PASS " : "FAIL ") + msg);
            if (!ok) fails++;
            Console.WriteLine(log[^1]);
        }

        GetCursorPos(out var oldCursor);
        var oldForeground = GetForegroundWindow();
        Window? win = null;
        try
        {
            var input = new TextBox { Height = 32, FontSize = 16, Text = "" };
            var button = new Button { Content = "FinEdu 输入核验：点击这里", Height = 38, FontSize = 14 };
            int clicks = 0;
            button.Click += (_, _) => clicks++;
            var label = new TextBlock { Text = "clicks=0", FontSize = 14 };
            button.Click += (_, _) => label.Text = "clicks=" + clicks;
            var stack = new StackPanel();
            for (int i = 0; i < 80; i++)
                stack.Children.Add(new TextBlock { Text = $"虚构滚动条目 {i:D2} —— 一次函数 y=kx+b 的图象与性质", FontSize = 14, Margin = new Thickness(2, 4, 2, 4) });
            var scroll = new ScrollViewer { Height = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack };
            var list = new ListBox { Height = 66, SelectionMode = SelectionMode.Multiple };
            list.Items.Add("虚构选项 A（选择取消测试）");
            list.Items.Add("虚构选项 B");
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock { Text = "隔离合成输入核验（不属于真实产品数据）", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
            panel.Children.Add(input);
            panel.Children.Add(button);
            panel.Children.Add(label);
            panel.Children.Add(new TextBlock { Text = "滚轮滚动区（虚构 80 条）", Margin = new Thickness(0, 8, 0, 2) });
            panel.Children.Add(scroll);
            panel.Children.Add(list);
            win = new Window
            {
                Title = "FinEdu Stage10 isolated synthetic input check",
                Width = 600, Height = 470, Left = 140, Top = 120,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Topmost = true, ShowInTaskbar = false, Content = panel,
            };
            win.Show();
            win.Activate();
            Pump(500);
            var hwnd = new WindowInteropHelper(win).Handle;
            ShowWindow(hwnd, 5);
            SetForegroundWindow(hwnd);
            Pump(300);
            Check(win.IsVisible && IsWindowVisible(hwnd), "isolated synthetic WPF window is visible");
            Check(GetForegroundWindow() == hwnd, "isolated test window is foreground for OS input");

            // 1) real left click into the TextBox -> keyboard focus.
            LeftClick(Center(input));
            Pump(250);
            Check(input.IsKeyboardFocused, "real left click focuses the TextBox");
            // 2) real Unicode keyboard typing.
            TypeUnicode("abc123");
            Pump(300);
            Check(input.Text == "abc123", "real keyboard typing produced TextBox.Text=abc123 (got '" + input.Text + "')");

            // 3) real left click on Button -> Click event.
            LeftClick(Center(button));
            Pump(300);
            Check(clicks == 1 && label.Text == "clicks=1", "real left click raised Button.Click exactly once (clicks=" + clicks + ")");

            // 4) click TextBox again, Ctrl+A selects all via real keyboard, Then Right collapses/cancels.
            LeftClick(Center(input));
            Pump(200);
            Vk(0x11, false); // Ctrl down
            Vk(0x41, false); // A down
            Vk(0x41, true);
            Vk(0x11, true);
            Pump(200);
            Check(input.SelectionLength == 6 && input.SelectedText == "abc123", "real Ctrl+A selected the typed text (len=" + input.SelectionLength + ")");
            Vk(0x27, false); // Right -> collapse selection
            Vk(0x27, true);
            Pump(200);
            Check(input.SelectionLength == 0 && input.CaretIndex == 6, "real Right key cancelled selection (len=" + input.SelectionLength + ", caret=" + input.CaretIndex + ")");

            // 5) real mouse wheel over the ScrollViewer scrolls it.
            var before = scroll.VerticalOffset;
            SetCursorPos((int)Math.Round(Center(scroll).X), (int)Math.Round(Center(scroll).Y));
            Pump(120);
            Wheel(-360);
            Pump(500);
            var after = scroll.VerticalOffset;
            Check(before == 0 && after > 0, "real mouse wheel scrolled ScrollViewer (offset " + before + " -> " + after + ")");

            // 6) real left click selects ListBox item; right-click elsewhere / left click second item changes selection; Esc style cancel via keyboard Ctrl+click? Use keyboard Home/End to collapse.
            var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            if (first == null) { list.UpdateLayout(); first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0); }
            LeftClick(Center(first));
            Pump(250);
            Check(list.SelectedIndex == 0, "real left click selected ListBox item 0 (SelectedIndex=" + list.SelectedIndex + ")");
            // real Ctrl+left click on the already selected item toggles/cancels ListBox selection.
            // (A plain click elsewhere does not clear a WPF ListBox selection by design.)
            Vk(0x11, false); // Ctrl down
            LeftClick(Center(first));
            Pump(250);
            Vk(0x11, true);
            Pump(200);
            Check(list.SelectedItems.Count == 0, "real Ctrl+left click on the selected ListBox item cancelled selection (SelectedItems.Count=" + list.SelectedItems.Count + ")");
        }
        catch (Exception ex)
        {
            log.Add("FAIL exception: " + ex.GetType().Name + ": " + ex.Message);
            fails++;
            Console.WriteLine(log[^1]);
        }
        finally
        {
            try { win?.Close(); } catch { }
            SetCursorPos(oldCursor.X, oldCursor.Y);
            if (oldForeground != IntPtr.Zero) { try { SetForegroundWindow(oldForeground); } catch { } }
        }
        log.Add("RESULT input_checks_failed=" + fails);
        Console.WriteLine(log[^1]);
        return fails == 0 ? 0 : 1;
    }
}
