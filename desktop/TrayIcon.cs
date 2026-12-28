using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FinEduApp;

/// <summary>
/// Minimal notification-area icon built directly on Shell_NotifyIcon, so the app keeps its
/// existing WPF setup without adding WinForms. The hidden message-only window owns the icon
/// and survives while the main window is hidden to the tray.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int WmApp = 0x8000;
    internal const int CallbackMessage = WmApp + 0x31;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const uint NimAdd = 0x0;
    private const uint NimModify = 0x1;
    private const uint NimDelete = 0x2;
    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NifInfo = 0x10;
    private const uint NiifInfo = 0x1;
    private const uint NiifNoSound = 0x10;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNotify = 0x0000;
    private const uint MfString = 0x0;
    private const uint MfSeparator = 0x800;
    private const int IdShow = 1;
    private const int IdExit = 2;
    internal const int MenuShow = IdShow;
    internal const int MenuExit = IdExit;
    private const int IdiApplication = 32512;

    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    private readonly HwndSource source;
    private readonly IntPtr icon;
    private string lastTooltip = "FinEdu";
    private bool added;
    private bool disposed;
    private int registeredCount;
    private int balloonsRequested;
    private string lastBalloonText = string.Empty;

    public event Action? ShowRequested;
    public event Action? ExitRequested;

    internal IntPtr Handle => source.Handle;
    internal string Tooltip => lastTooltip;
    internal static uint TaskbarCreatedId => TaskbarCreatedMessage;
    internal int RegisteredCount => registeredCount;
    internal int BalloonsRequested => balloonsRequested;
    internal string LastBalloonText => lastBalloonText;

    public TrayIcon()
    {
        var parameters = new HwndSourceParameters("FinEduTrayWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE: message-only window
        };
        source = new HwndSource(parameters);
        source.AddHook(WndProc);
        icon = LoadIconW(IntPtr.Zero, new IntPtr(IdiApplication));
    }

    public bool Visible => added;

    public bool EnsureVisible(string tooltip)
    {
        if (disposed) return false;
        lastTooltip = Clean(tooltip, 127);
        var data = BuildData(NifMessage | NifIcon | NifTip);
        if (!added)
        {
            added = Shell_NotifyIconW(NimAdd, ref data);
            if (added) registeredCount++;
            return added;
        }
        return Shell_NotifyIconW(NimModify, ref data);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (disposed || !added) return;
        lastTooltip = Clean(tooltip, 127);
        var data = BuildData(NifTip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>One quiet balloon for a task that finished while the main window was away.</summary>
    public void Balloon(string title, string text)
    {
        if (disposed || !added) return;
        balloonsRequested++;
        lastBalloonText = Clean(text, 255);
        var data = BuildData(NifInfo | NifTip);
        data.szInfoTitle = Clean(title, 63);
        data.szInfo = Clean(text, 255);
        data.dwInfoFlags = NiifInfo | NiifNoSound;
        Shell_NotifyIconW(NimModify, ref data);
    }

    public void Hide()
    {
        if (disposed || !added) return;
        var data = BuildData(0);
        Shell_NotifyIconW(NimDelete, ref data);
        added = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        Hide();
        disposed = true;
        source.RemoveHook(WndProc);
        source.Dispose();
    }

    private NOTIFYICONDATAW BuildData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = source.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = icon,
        szTip = lastTooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            var notification = (int)(lParam.ToInt64() & 0xFFFF);
            if (notification == WmLButtonUp || notification == WmLButtonDblClk)
            {
                handled = true;
                ShowRequested?.Invoke();
            }
            else if (notification == WmRButtonUp || notification == WmContextMenu)
            {
                handled = true;
                ShowMenu(hwnd);
            }
            return IntPtr.Zero;
        }
        if (TaskbarCreatedMessage != 0 && (uint)msg == TaskbarCreatedMessage)
        {
            // Explorer restarted: its notification area forgot our icon, so register it again.
            ReRegister();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Called after the shell broadcasts TaskbarCreated. Adds the icon again; if the shell still keeps
    /// the old icon (a broadcast without a real restart) a modify is enough to stay registered.
    /// </summary>
    private void ReRegister()
    {
        if (disposed) return;
        var wasAdded = added;
        added = false;
        if (EnsureVisible(lastTooltip)) return;
        if (!wasAdded) return;
        var data = BuildData(NifMessage | NifIcon | NifTip);
        if (Shell_NotifyIconW(NimModify, ref data)) added = true;
    }

    private void ShowMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MfString, new IntPtr(IdShow), "显示主窗口");
            AppendMenuW(menu, MfSeparator, IntPtr.Zero, null);
            AppendMenuW(menu, MfString, new IntPtr(IdExit), "退出 FinEdu");
            GetCursorPos(out var point);
            SetForegroundWindow(hwnd);
            var command = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNotify, point.X, point.Y, hwnd, IntPtr.Zero);
            // Documented workaround: the next message lets the menu dismiss cleanly.
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            HandleMenuCommand((int)command);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>Runs one fixed tray-menu command (separated from TrackPopupMenuEx so it can be exercised directly).</summary>
    internal void HandleMenuCommand(int command)
    {
        if (command == IdShow) ShowRequested?.Invoke();
        else if (command == IdExit) ExitRequested?.Invoke();
    }

    private static string Clean(string? text, int max)
    {
        var value = (text ?? string.Empty).Replace('\0', ' ').Trim();
        return value.Length <= max ? value : value[..max];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr id, string? text);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
