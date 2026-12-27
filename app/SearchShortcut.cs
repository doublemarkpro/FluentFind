using System.Runtime.InteropServices;
namespace FluentFind;

// All calls run on the owning window's thread. Two IDs let us reserve a
// replacement before giving up the current chord. Probes use a third ID.
internal sealed class SearchShortcut(nint hwnd, Action show) : IDisposable
{
    const uint HotkeyMessage = 0x0312, NonClientDestroy = 0x0082, NoRepeat = 0x4000;
    const int FirstId = 0x4F46, SecondId = FirstId + 1, ProbeId = FirstId + 2;
    const int AlreadyRegistered = 1409;
    delegate nint SubclassProc(nint h, uint message, nuint w, nint l, nuint id, nuint data);
    SubclassProc? _procedure;
    int _activeId;
    internal KeyChord? Active { get; private set; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(nint h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(nint h, int id);
    [DllImport("comctl32.dll")]
    static extern bool SetWindowSubclass(nint h, SubclassProc handler, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    static extern bool RemoveWindowSubclass(nint h, SubclassProc handler, nuint id);
    [DllImport("comctl32.dll")]
    static extern nint DefSubclassProc(nint h, uint message, nuint w, nint l);

    nint Process(nint h, uint message, nuint w, nint l, nuint id, nuint data)
    {
        // A queued WM_HOTKEY may predate a switch, even if its ID was reused.
        if (message == HotkeyMessage && w == (nuint)_activeId && Active is { } chord &&
            ((uint)l >> 16) == chord.Key && ((uint)l & 0xF) == chord.Modifiers)
        {
            show();
            return 0;
        }
        if (message == NonClientDestroy) Dispose();
        return DefSubclassProc(h,message,w,l);
    }

    string? Register(int id, KeyChord chord)
    {
        if (hwnd == 0) return $"无法注册 {chord}，窗口不可用。";
        if (RegisterHotKey(hwnd, id, chord.Modifiers | NoRepeat, chord.Key)) return null;
        return Marshal.GetLastWin32Error() switch
        {
            AlreadyRegistered => $"快捷键 {chord} 已被占用，请换一个组合。",
            5 => $"系统不允许注册快捷键 {chord}，请换一个组合。",
            var code => $"快捷键 {chord} 当前不可用（Windows 错误 {code}）。"
        };
    }

    internal string? Probe(KeyChord chord)
    {
        if (Active == chord) return null;
        if (Register(ProbeId, chord) is { } error) return error;
        return UnregisterHotKey(hwnd, ProbeId) ? null : $"无法释放测试快捷键 {chord}。";
    }

    internal string? Apply(KeyChord? chord)
    {
        if (Active == chord) return null;
        if (chord is not { } next)
        {
            if (!UnregisterHotKey(hwnd, _activeId)) return $"无法停用快捷键 {Active}。";
            Detach();
            return null;
        }

        int nextId = _activeId == FirstId ? SecondId : FirstId;
        if (Register(nextId, next) is { } error) return error;
        if (_procedure == null)
        {
            SubclassProc proc = Process;
            if (!SetWindowSubclass(hwnd, proc, FirstId, 0))
            {
                UnregisterHotKey(hwnd, nextId);
                return $"无法让当前窗口接收快捷键 {next}。";
            }
            _procedure = proc;
        }
        if (Active != null && !UnregisterHotKey(hwnd, _activeId))
        {
            UnregisterHotKey(hwnd, nextId);
            return $"无法停用 {Active}，未切换到 {next}。";
        }
        _activeId = nextId;
        Active = next;
        return null;
    }

    void Detach()
    {
        Active = null;
        if (_procedure != null && RemoveWindowSubclass(hwnd, _procedure, FirstId))
            _procedure = null;
    }

    public void Dispose()
    {
        if (Active != null) UnregisterHotKey(hwnd, _activeId);
        Detach();
    }
}
