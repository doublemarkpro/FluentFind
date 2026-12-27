#requires -Version 7.7
# pwsh -NoProfile -File scripts\verify_tray.ps1
# Run in an interactive Windows session. Only our hidden test window owns
# the temporary notification icon. No app startup, input or settings access.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath "$PSScriptRoot\..\app\TrayIcon.cs" -Raw -Encoding utf8
$icon = (Resolve-Path -LiteralPath "$PSScriptRoot\..\app\Assets\FluentFind.ico").Path
$test = @'
public static class TrayVerification
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint ex, string type, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint msg, nuint w, nint l);

    // NOTIFYICONDATAW v1 is sufficient for queries and deletion by HWND + ID.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? Tip;
    }
    [DllImport("shell32.dll")]
    static extern bool Shell_NotifyIconW(uint message, ref IconData data);

    static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    public static void Run(string icon)
    {
        nint hwnd = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Check(hwnd != 0, "Could not create a hidden test window");
        var data = new IconData { Size = (uint)Marshal.SizeOf<IconData>(), Window = hwnd, Id = 1 };
        // NIM_MODIFY with no flags changes no fields. A collapsed Windows 11
        // overflow area can hide the rectangle of a correctly registered icon.
        bool Present() => Shell_NotifyIconW(1, ref data);
        bool Remove() => Shell_NotifyIconW(2, ref data);
        try
        {
            uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            Check(taskbarCreated != 0 && !Present(), "Invalid test window or registration probe");
            int opens = 0, callbacks = 0;
            void Unexpected() => callbacks++;
            using var tray = new TrayIcon(hwnd, icon, () => opens++, Unexpected, Unexpected, Unexpected);
            Check(tray.Ensure(null) && Present(), "Initial registration failed. Is Explorer running?");
            Check(tray.Ensure("Ctrl+Alt+Space") && Present(), "Shortcut refresh failed");
            Check(tray.Ensure("Ctrl+Alt+Space") && Present(), "Repeated Ensure failed");
            Check(tray.Ensure(null) && Present(), "Removing shortcut failed");

            // Deliver the v4 callback payload only to our own HWND. Do not
            // synthesize input or request a context menu.
            const uint select = 0x400, keySelect = 0x401;
            void Deliver(uint code, uint id = 1) =>
                SendMessageW(hwnd, 0x8000 + 0x464, 0, (nint)((id << 16) | code));
            Deliver(select, 2);
            Check(opens == 0, "Wrong icon ID dispatched");
            Deliver(select);
            Check(opens == 1, "NIN_SELECT did not open exactly once");
            Deliver(keySelect);
            Check(opens == 2, "NIN_KEYSELECT did not open exactly once");

            // Simulate lost registration without restarting Explorer or
            // broadcasting a message to other applications.
            Check(Remove() && !Present(), "Could not simulate loss of our icon");
            SendMessageW(hwnd, taskbarCreated, 0, 0);
            Check(Present(), "TaskbarCreated did not restore the icon");
            Deliver(select);
            Check(opens == 3 && callbacks == 0, "Recovery broke callback dispatch");
            tray.Dispose();
            Check(!Present(), "Dispose left the icon registered");
            tray.Dispose();
            SendMessageW(hwnd, taskbarCreated, 0, 0);
            Deliver(keySelect);
            Check(!Present() && opens == 3 && callbacks == 0, "Registration or callback after disposal");
        }
        finally
        {
            Remove();
            DestroyWindow(hwnd);
        }
        Console.WriteLine("PASS  Tray registration, refresh, repeated Ensure, v4 callbacks, TaskbarCreated recovery and disposal.");
    }
}
'@
Add-Type -TypeDefinition ("#nullable enable`nusing System;`n" + $source + "`n" + $test)
[FluentFind.TrayVerification]::Run($icon)
