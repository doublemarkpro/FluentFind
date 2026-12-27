using System.Runtime.InteropServices;
namespace FluentFind;

// Registers only for the lifetime of this window. No logon task or hooks.
internal sealed class SearchShortcut(nint hwnd, Action show) : IDisposable
{
    const uint HotkeyMessage = 0x0312;
    const int Id = 0x4F46;
    const uint CtrlAltNoRepeat = 0x4003;
    const uint Space = 0x20;
    delegate nint SubclassProc(nint h, uint message, nuint w, nint l, nuint id, nuint data);
    SubclassProc? _procedure;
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
        if (message == HotkeyMessage && w == Id)
        {
            show();
            return 0;
        }
        return DefSubclassProc(h,message,w,l);
    }
    public bool Enable()
    {
        if (_procedure != null) return true;
        if (!RegisterHotKey(hwnd,Id,CtrlAltNoRepeat,Space)) return false;
        _procedure = Process;
        if (SetWindowSubclass(hwnd,_procedure,Id,0)) return true;
        UnregisterHotKey(hwnd,Id);
        _procedure = null;
        return false;
    }
    public void Dispose()
    {
        if (_procedure == null) return;
        UnregisterHotKey(hwnd,Id);
        RemoveWindowSubclass(hwnd,_procedure,Id);
        _procedure = null;
    }
}
