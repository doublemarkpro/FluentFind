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
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint LoadImageW(nint instance, string path, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern nint CopyIcon(nint icon);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);

    static bool Alive(nint icon)
    {
        nint copy = CopyIcon(icon);
        if (copy == 0) return false;
        Check(DestroyIcon(copy), "Could not release test copy");
        return true;
    }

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
            int renders = 0, pixels = 0;
            nint current = 0;
            nint Theme(int size)
            {
                renders++;
                pixels = size;
                current = LoadImageW(0, icon, 1, size, size, 0x10);
                return current;
            }
            using var tray = new TrayIcon(hwnd, icon, () => opens++, Unexpected, Unexpected, Unexpected);
            // A hidden login startup can set the theme before its first Ensure.
            tray.SetIconSource(Theme);
            Check(renders == 0 && !Present(), "Theme changes must not enable a disabled tray");
            Check(tray.Ensure(null) && Present(), "Initial registration failed. Is Explorer running?");
            Check(renders == 1 && Alive(current) && pixels == GetSystemMetricsForDpi(49, GetDpiForSystem()),
                "Missing initial themed icon or incorrect pixel size");
            Check(tray.Ensure("Ctrl+Alt+Space") && Present(), "Shortcut refresh failed");
            Check(tray.Ensure("Ctrl+Alt+Space") && Present(), "Repeated Ensure failed");
            Check(tray.Ensure(null) && Present(), "Removing shortcut failed");
            Check(renders == 1, "Shortcut changes replaced the icon unnecessarily");
            nint old = current;
            tray.SetIconSource(Theme);
            Check(Present() && renders == 2 && Alive(current) && !Alive(old), "Theme replacement leaked a handle");
            tray.SetIconSource(null);
            Check(Present() && !Alive(current), "Switching to file icon failed");
            tray.SetIconSource(Theme);
            tray.SetIconSource(_ => 0);
            Check(Present() && !Alive(current), "Empty callback result did not fall back to file");
            tray.SetIconSource(_ => throw new InvalidOperationException("test renderer failure"));
            Check(Present(), "Renderer exception removed the tray icon");
            tray.SetIconSource(Theme);
            Check(Alive(current), "Could not restore the theme after fallback");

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
            old = current;
            Check(Remove() && !Present(), "Could not simulate loss of our icon");
            SendMessageW(hwnd, taskbarCreated, 0, 0);
            Check(Present() && Alive(current) && !Alive(old), "TaskbarCreated did not restore the themed icon");
            Deliver(select);
            Check(opens == 3 && callbacks == 0, "Recovery broke callback dispatch");
            tray.Dispose();
            Check(!Present() && !Alive(current), "Dispose left the icon registered or leaked the HICON");
            Check(tray.Ensure(null) && Present() && Alive(current), "Re-enable did not reuse the theme source");
            tray.Dispose();
            tray.Dispose();
            SendMessageW(hwnd, taskbarCreated, 0, 0);
            Deliver(keySelect);
            Check(!Present() && !Alive(current) && opens == 3 && callbacks == 0, "Registration or callback after disposal");

            using var noFile = new TrayIcon(hwnd, icon + ".missing", Unexpected, Unexpected, Unexpected, Unexpected);
            Check(!noFile.Ensure(null) && !Present(), "Registered without a usable icon");
            noFile.SetIconSource(Theme);
            Check(noFile.Ensure(null) && Alive(current), "Themed icon depended on the fallback file");
            noFile.SetIconSource(_ => 0);
            Check(Present() && Alive(current) && callbacks == 0, "Double failure discarded the previous icon");
            noFile.Dispose();
            Check(!Present() && !Alive(current), "Fallback cleanup failed");
        }
        finally
        {
            Remove();
            DestroyWindow(hwnd);
        }
        Console.WriteLine("PASS  Tray sizing, theme changes, fallback, registration, v4 callbacks, TaskbarCreated, re-enable and HICON cleanup.");
    }
}
'@
Add-Type -TypeDefinition ("#nullable enable`nusing System;`n" + $source + "`n" + $test)
[FluentFind.TrayVerification]::Run($icon)
