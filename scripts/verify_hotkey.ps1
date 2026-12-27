#requires -Version 7.4
# pwsh -NoProfile -File scripts\verify_hotkey.ps1
# Compile the registration code in memory. Two message-only windows exercise
# real Win32 contention without displaying UI or generating keyboard input.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath "$PSScriptRoot\..\app\SearchShortcut.cs" -Raw -Encoding utf8
$test = @'
internal readonly record struct KeyChord(uint Modifiers, uint Key)
{
    public override string ToString() => $"Ctrl+Alt+Shift+F{Key - 0x6F}";
}

public static class HotkeyVerification
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowExW(uint ex, string type, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(nint handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint handle, int id);
    [DllImport("user32.dll")] static extern nint SendMessageW(nint handle, uint msg, nuint id, nint data);

    static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
    static nint Window() => CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
    static bool Free(nint peer, KeyChord chord)
    {
        if (!RegisterHotKey(peer, 1, chord.Modifiers, chord.Key))
        {
            Check(Marshal.GetLastWin32Error() == 1409, $"Unexpected registration error for {chord}");
            return false;
        }
        Check(UnregisterHotKey(peer, 1), $"Could not release {chord}");
        return true;
    }
    static void Occupied(string? error, KeyChord chord) =>
        Check(error != null && error.Contains(chord.ToString()) && error.Contains("占用"),
            $"Missing conflict message for {chord}");

    public static void Run()
    {
        nint owner = Window(), peer = Window();
        try
        {
            Check(owner != 0 && peer != 0, "Could not create message-only windows");
            // Never take over an existing binding. Prefer F24 down to F13.
            var keys = new KeyChord[2];
            int count = 0;
            for (uint vk = 0x87; vk >= 0x7C && count < keys.Length; vk--)
            {
                var key = new KeyChord(7, vk);
                if (Free(peer, key)) keys[count++] = key;
            }
            Check(count == 2, "Need two free Ctrl+Alt+Shift+F13..F24 combinations");
            var a = keys[0];
            var b = keys[1];
            using var invalid = new SearchShortcut(0, () => {});
            Check(invalid.Probe(a) is { } reason && reason.Contains(a.ToString()) &&
                reason.Contains("不可用") && invalid.Apply(a) != null && invalid.Active == null, "Unavailable window");
            int calls = 0;
            using var shortcut = new SearchShortcut(owner, () => calls++);
            // Only deliver WM_HOTKEY to our own hidden test window. Delayed
            // messages for an old ID or chord must never invoke the callback.
            void Deliver(nuint id, KeyChord key) =>
                SendMessageW(owner, 0x0312, id, (nint)((key.Key << 16) | key.Modifiers));
            Check(shortcut.Probe(a) == null && shortcut.Active == null && Free(peer, a), "Probe leaked");
            Check(shortcut.Apply(a) == null && shortcut.Active == a && !Free(peer, a), "Initial registration");
            Deliver(0x4F46, a);
            Check(calls == 1, "Registered hotkey not dispatched");
            Check(shortcut.Probe(a) == null && shortcut.Apply(a) == null, "Self-conflict");
            Check(shortcut.Probe(b) == null && Free(peer, b) && !Free(peer, a), "Probe disturbed active key");

            Check(RegisterHotKey(peer, 2, b.Modifiers, b.Key), "Could not simulate contention");
            try
            {
                Occupied(shortcut.Probe(b), b);
                Occupied(shortcut.Apply(b), b);
                Check(shortcut.Active == a && !Free(peer, a), "Failed switch lost original key");
            }
            finally { UnregisterHotKey(peer, 2); }

            Check(shortcut.Apply(b) == null && shortcut.Active == b && Free(peer, a) && !Free(peer, b), "Replacement");
            Deliver(0x4F46, a);
            Deliver(0x4F47, a);
            Check(calls == 1, "Stale hotkey dispatched");
            Deliver(0x4F47, b);
            Check(calls == 2, "Replacement hotkey not dispatched");
            Check(shortcut.Apply(null) == null && shortcut.Apply(null) == null &&
                shortcut.Active == null && Free(peer, b), "Disable");
            Deliver(0x4F47, b);
            Check(calls == 2, "Disabled hotkey dispatched");
            Check(shortcut.Apply(a) == null && !Free(peer, a), "Re-enable");
            shortcut.Dispose();
            shortcut.Dispose();
            Check(shortcut.Active == null && Free(peer, a) && Free(peer, b), "Dispose leaked a key");
            Console.WriteLine("PASS  Unavailable window, probe, self-conflict, dispatch, rollback, replacement, disable, re-enable and disposal.");
        }
        finally
        {
            if (peer != 0) DestroyWindow(peer);
            if (owner != 0) DestroyWindow(owner);
        }
    }
}
'@
Add-Type -TypeDefinition ("#nullable enable`nusing System;`n" + $source + "`n" + $test)
[FluentFind.HotkeyVerification]::Run()
