using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// The notification-area icon: a presence for the running GUI with Show / Close all / Exit. It lives
/// exactly as long as the GUI (closing the window still exits), so it is a way to reach the window
/// and to end things, not a background host. Owns a thread with a hidden window and a message loop,
/// because the shell delivers the icon's mouse messages to a window of the process that is pumping. That window also
/// hears the screen being locked and unlocked (<see cref="SessionLock"/>).
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint WM_USER = 0x0400, WM_CALLBACK = WM_USER + 1, WM_CLOSE = 0x0010, WM_NULL = 0;
    private const uint WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint TPM_RETURNCMD = 0x0100, TPM_RIGHTBUTTON = 0x0002, MF_STRING = 0, MF_SEPARATOR = 0x800;
    private const int IdShow = 1, IdCloseAll = 2, IdExit = 3;

    private readonly Action _show;
    private readonly Action<AppCommand> _command;
    private readonly Action<bool> _screenLocked;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WndProc? _proc; // kept alive: native code holds the pointer
    private nint _hwnd;
    private uint _taskbarCreated;
    private NotifyIconData _data;

    /// <param name="screenLocked">Told on the tray's own thread: at each change, and at the start when the screen is already locked.</param>
    public TrayIcon(string tooltip, Action show, Action<AppCommand> command, Action<bool> screenLocked)
    {
        _screenLocked = screenLocked;
        _show = show;
        _command = command;
        _data.Tip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        _thread = new Thread(Loop) { IsBackground = true, Name = "tray-icon" };
        _thread.SetApartmentState(ApartmentState.STA);
        // Not waited for: the constructor runs on the UI thread before the window is shown, and
        // nothing here needs the icon to exist yet. Dispose waits for it instead.
        _thread.Start();
    }

    private void Loop()
    {
        try
        {
            _proc = Handle;
            var cls = new WndClass
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "BeagleTerm.TrayWindow." + Environment.ProcessId,
            };
            RegisterClass(ref cls);
            _hwnd = CreateWindowEx(0, cls.lpszClassName, "BeagleTerm tray", 0, 0, 0, 0, 0, 0, 0, cls.hInstance, 0);
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            AddIcon();
            FollowScreenLock();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TrayIcon] could not start: {ex.Message}");
            _ready.Set();
            return;
        }
        _ready.Set();

        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private void AddIcon()
    {
        _data.Size = (uint)Marshal.SizeOf<NotifyIconData>();
        _data.Hwnd = _hwnd;
        _data.Id = 1;
        _data.Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _data.CallbackMessage = WM_CALLBACK;
        _data.Icon = LoadAppIcon();
        Shell_NotifyIcon(NIM_ADD, ref _data);
    }

    /// <summary>Asks to be told first and reads second, so a change in between is not missed: its message is still in the queue.</summary>
    private void FollowScreenLock()
    {
        if (!SessionLock.Follow(_hwnd))
        {
            DiagnosticLog.Log($"[TrayIcon] Windows will not say when the screen is locked (error {Marshal.GetLastPInvokeError()})");
            return;
        }
        if (SessionLock.Read() == true) _screenLocked(true);
    }

    private static nint LoadAppIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "beagle-term.ico");
        if (File.Exists(path))
        {
            // IMAGE_ICON, small-icon size, LR_LOADFROMFILE
            var icon = LoadImage(0, path, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x10);
            if (icon != 0) return icon;
        }
        return LoadIcon(0, 32512 /* IDI_APPLICATION */);
    }

    private readonly CallbackGuard _windowGuard = new("tray icon message", m => DiagnosticLog.Log(m));

    // A native window procedure: what escapes it ends the app.
    private nint Handle(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        nint result = 0;
        _windowGuard.Invoke(() => result = Answer(hwnd, msg, wParam, lParam));
        return result;
    }

    private nint Answer(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_CALLBACK)
        {
            var mouse = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouse == WM_LBUTTONDBLCLK) _show();
            else if (mouse is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu();
            return 0;
        }
        if (_taskbarCreated != 0 && msg == _taskbarCreated)
        {
            AddIcon(); // explorer restarted and lost the icon
            return 0;
        }
        if (msg == SessionLock.WM_WTSSESSION_CHANGE)
        {
            // A remote desktop that connects or leaves may change it too: then Windows is asked.
            if ((SessionLock.Change(wParam) ?? SessionLock.Read()) is { } locked) _screenLocked(locked);
            return 0;
        }
        if (msg == WM_CLOSE)
        {
            SessionLock.Unfollow(hwnd);
            Shell_NotifyIcon(NIM_DELETE, ref _data);
            DestroyWindow(hwnd);
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, IdShow, "Show BeagleTerm");
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        AppendMenu(menu, MF_STRING, IdCloseAll, "Close all (stop every session)");
        AppendMenu(menu, MF_STRING, IdExit, "Exit (sessions keep running)");
        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd); // else the menu does not dismiss when focus moves
        var choice = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _hwnd, 0);
        PostMessage(_hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);
        switch (choice)
        {
            case IdShow: _show(); break;
            case IdCloseAll: _command(AppCommand.CloseAll); break;
            case IdExit: _command(AppCommand.Exit); break;
        }
    }

    public void Dispose()
    {
        _ready.Wait(TimeSpan.FromSeconds(2));
        if (_hwnd != 0) PostMessage(_hwnd, WM_CLOSE, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    // ---- Win32 -----------------------------------------------------------------------------

    private delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Hwnd;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public Point pt;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImage(nint inst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern nint LoadIcon(nint inst, nint name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
}
