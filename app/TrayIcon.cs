using System.Runtime.InteropServices;

namespace FluentFind;

// Owned by the main window's dispatcher. Keep the HWND alive while hidden
// so both taskbar recreation broadcasts and WM_HOTKEY still reach it.
internal sealed class TrayIcon(nint hwnd, string iconPath, Action open, Action settings,
    Action exit, Action unavailable) : IDisposable
{
    const uint Callback = 0x8000 + 0x464, IconId = 1, SubclassId = 0x4646;
    const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    const uint Message = 1, Icon = 2, Tip = 4, ShowTip = 0x80;
    const int Select = 0x400, KeySelect = 0x401, ContextMenu = 0x7B;
    const uint QueryEndSession = 0x11, EndSession = 0x16, NcDestroy = 0x82;
    static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    SubclassProc? _procedure;
    NotifyData _data;
    Func<int,nint>? _source;
    int _pixels;
    string? _shortcut;
    bool _added;
    internal bool EndingSession { get; private set; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint IconHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tooltip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    delegate nint SubclassProc(nint h, uint msg, nuint w, nint l, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint h, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint h, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint h, uint msg, nuint w, nint l);
    [DllImport("shell32.dll")] static extern bool Shell_NotifyIconW(uint operation, ref NotifyData data);
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref IconIdentifier icon, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint LoadImageW(nint instance, string path, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? label);
    [DllImport("user32.dll")] static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint param);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint h, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);

    // The factory transfers ownership of a fresh HICON. Keep the factory
    // across disable/re-enable, but never register a disabled tray icon.
    internal void SetIconSource(Func<int,nint>? source)
    {
        _source = source;
        _pixels = 0;
        if (_added && !Ensure(_shortcut)) unavailable();
    }

    nint CreateIcon(int pixels)
    {
        if (_source != null)
        {
            try
            {
                var icon = _source(pixels);
                if (icon != 0) return icon;
            }
            catch (Exception) { /* Keep the tray reachable if theme rendering fails. */ }
        }
        return LoadImageW(0, iconPath, 1, pixels, pixels, 0x10); // IMAGE_ICON, LR_LOADFROMFILE
    }

    public bool Ensure(string? shortcut)
    {
        if (hwnd == 0 || TaskbarCreated == 0) return false;
        if (_procedure == null)
        {
            SubclassProc proc = Process;
            if (!SetWindowSubclass(hwnd, proc, SubclassId, 0)) return false;
            _procedure = proc;
        }
        if (_data.IconHandle == 0)
            _data = new NotifyData { Size = (uint)Marshal.SizeOf<NotifyData>(), Window = hwnd, Id = IconId,
                Flags = Message | Icon | Tip | ShowTip, CallbackMessage = Callback };
        _shortcut = shortcut;
        _data.Tooltip = shortcut == null ? "FluentFind · 打开搜索" : $"FluentFind · 唤起搜索 ({shortcut})";
        // Use the system tray's small-icon metric, independent of the monitor
        // containing the search window. Keep the old HICON until Shell accepts its replacement.
        int pixels = GetSystemMetricsForDpi(49, GetDpiForSystem());
        if (pixels <= 0) pixels = 16;
        var previous = _data.IconHandle;
        nint next = _pixels != pixels ? CreateIcon(pixels) : 0;
        if (next != 0)
        {
            _data.IconHandle = next;
            if (Publish())
            {
                _pixels = pixels;
                if (previous != 0 && previous != next) DestroyIcon(previous);
                return true;
            }
            _data.IconHandle = previous;
            if (next != previous) DestroyIcon(next);
        }
        if (previous != 0 && Publish()) return true;
        Dispose();
        return false;
    }

    bool Publish()
    {
        if (_added && Shell_NotifyIconW(Modify, ref _data)) return true;
        if (!Shell_NotifyIconW(Add, ref _data)) return false;
        _data.Version = 4;
        _added = Shell_NotifyIconW(SetVersion, ref _data);
        if (!_added) Shell_NotifyIconW(Delete, ref _data);
        return _added;
    }

    nint Process(nint h, uint msg, nuint w, nint l, nuint id, nuint data)
    {
        if (msg == Callback && _added && (uint)l >> 16 == IconId)
        {
            switch ((ushort)l)
            {
                case Select: case KeySelect: open(); break;
                case ContextMenu: ShowMenu(); break;
            }
            return 0;
        }
        if (msg == TaskbarCreated && _added)
        {
            _pixels = 0;
            if (!Ensure(_shortcut)) unavailable();
        }
        if (msg == QueryEndSession) EndingSession = true;
        if (msg == EndSession) EndingSession = w != 0;
        if (msg == NcDestroy) Dispose();
        return DefSubclassProc(h, msg, w, l);
    }

    void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) { open(); return; }
        uint command;
        try
        {
            AppendMenuW(menu, 0, 1, _shortcut == null ? "打开搜索" : $"打开搜索\t{_shortcut}");
            AppendMenuW(menu, 0, 2, "设置…");
            AppendMenuW(menu, 0x800, 0, null);
            AppendMenuW(menu, 0, 3, "退出 FluentFind");
            // WM_CONTEXTMENU does not guarantee coordinates in wParam.
            // Resolve the actual icon, including the taskbar overflow flyout.
            var icon = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = hwnd, Id = IconId };
            Point anchor;
            if (Shell_NotifyIconGetRect(ref icon, out var rect) == 0 && rect.Right > rect.Left)
                anchor = new Point { X = (rect.Left + rect.Right) / 2, Y = rect.Top };
            else GetCursorPos(out anchor);
            SetForegroundWindow(hwnd);
            // TPM_RETURNCMD | TPM_RIGHTBUTTON. Post WM_NULL after dismissing
            // the menu so Windows handles the next notification click.
            command = TrackPopupMenuEx(menu, 0x102, anchor.X, anchor.Y, hwnd, 0);
            PostMessageW(hwnd, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }
        switch (command)
        {
            case 1: open(); break;
            case 2: settings(); break;
            case 3: exit(); break;
        }
    }

    public void Dispose()
    {
        if (_added) Shell_NotifyIconW(Delete, ref _data);
        _added = false;
        if (_data.IconHandle != 0) DestroyIcon(_data.IconHandle);
        _data = default;
        _pixels = 0;
        if (_procedure != null && RemoveWindowSubclass(hwnd, _procedure, SubclassId)) _procedure = null;
    }
}
