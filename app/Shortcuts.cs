using System.Text.Json;
namespace FluentFind;

// Use Win32 modifier bits and virtual key codes, independent of the display
// language. Only the wake command owns a Windows registration.
internal readonly record struct KeyChord(uint Modifiers, uint Key)
{
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;
    // Fixed window command, deliberately outside the editable key list.
    public static readonly KeyChord Escape = new(0, 0x1B);
    public static readonly Dictionary<uint, string> Keys = BuildKeys();

    static Dictionary<uint, string> BuildKeys()
    {
        var keys = new Dictionary<uint, string> { [32] = "空格", [13] = "Enter" };
        for (uint k = 'A'; k <= 'Z'; k++) keys[k] = ((char)k).ToString();
        for (uint k = '0'; k <= '9'; k++) keys[k] = ((char)k).ToString();
        for (uint i = 1; i <= 24; i++) keys[111 + i] = $"F{i}";
        for (uint i = 0; i < 10; i++) keys[96 + i] = $"小键盘 {i}";
        foreach (var (key, label) in new Dictionary<uint,string>
        {
            [0xBA] = ";", [0xBB] = "=", [0xBC] = ",", [0xBD] = "-", [0xBE] = ".", [0xBF] = "/",
            [0xC0] = "`", [0xDB] = "[", [0xDC] = "\\", [0xDD] = "]", [0xDE] = "'"
        }) keys[key] = label;
        return keys;
    }

    public override string ToString() =>
        ((Modifiers & Ctrl) != 0 ? "Ctrl+" : "") + ((Modifiers & Alt) != 0 ? "Alt+" : "") +
        ((Modifiers & Shift) != 0 ? "Shift+" : "") + (Key == Escape.Key ? "Esc" : Keys.GetValueOrDefault(Key, "?"));

    public string? InvalidReason()
    {
        if ((Modifiers & ~(Ctrl | Alt | Shift)) != 0) return "Win 键组合由系统使用，请换一个组合。";
        if (Key == Escape.Key) return "Esc 已用于收起搜索窗口或取消操作，请换一个组合。";
        if (!Keys.ContainsKey(Key)) return "请选择字母、数字、功能键、标点、空格或 Enter。";
        if (Key == 0x7B || (Modifiers == Alt && Key is 0x73 or 32))
            return $"{this} 是系统保留快捷键，请换一个组合。";
        if (Key is < 112 or > 135 && (Modifiers & (Ctrl | Alt)) == 0)
            return "请同时按住 Ctrl 或 Alt，或单独使用功能键。";
        if (Modifiers == Ctrl && Key == 'L') return "Ctrl+L 已用于聚焦搜索框，请换一个组合。";
        if (Modifiers == Ctrl && Key is 'A' or 'C' or 'V' or 'X' or 'Y' or 'Z')
            return $"{this} 已用于文本编辑，请换一个组合。";
        return null;
    }
}

internal enum ShortcutAction { Wake, Focus, Locate, CopyPath, Refresh, Help, Settings }
internal sealed record ShortcutCommand(ShortcutAction Action, string Label, KeyChord Default);

internal sealed class ShortcutMap
{
    public static readonly ShortcutCommand[] Commands =
    [
        new(ShortcutAction.Wake, "全局唤起搜索", new(KeyChord.Ctrl | KeyChord.Alt, 32)),
        new(ShortcutAction.Focus, "聚焦搜索框", new(KeyChord.Ctrl, 'F')),
        new(ShortcutAction.Locate, "打开所在位置", new(KeyChord.Ctrl, 13)),
        new(ShortcutAction.CopyPath, "复制完整路径", new(KeyChord.Ctrl | KeyChord.Shift, 'C')),
        new(ShortcutAction.Refresh, "刷新结果", new(0, 0x74)),
        new(ShortcutAction.Help, "搜索帮助", new(0, 0x70)),
        new(ShortcutAction.Settings, "打开设置", new(KeyChord.Ctrl, 0xBC))
    ];
    readonly Dictionary<ShortcutAction, KeyChord> _keys = Commands.ToDictionary(c => c.Action, c => c.Default);
    public bool Enabled { get; set; }
    public KeyChord? Global => Enabled ? this[ShortcutAction.Wake] : null;
    public KeyChord this[ShortcutAction action] { get => _keys[action]; set => _keys[action] = value; }

    public ShortcutAction? Match(KeyChord chord)
    {
        foreach (var (action, key) in _keys)
            if (action != ShortcutAction.Wake && key == chord) return action;
        return null;
    }

    public string? Conflict(ShortcutAction action, KeyChord chord)
    {
        if (chord.InvalidReason() is string error) return error;
        foreach (var other in Commands)
        {
            if (other.Action == action || (other.Action == ShortcutAction.Wake && !Enabled)) continue;
            if (this[other.Action] == chord) return $"{chord} 已用于“{other.Label}”，请换一个组合。";
        }
        return null;
    }

    public static ShortcutMap Load(Preferences prefs)
    {
        var map = new ShortcutMap { Enabled = prefs.Shortcut };
        if (prefs.Shortcuts is not { } data) return map;
        Dictionary<string, KeyChord>? saved;
        try { saved = data.Deserialize<Dictionary<string, KeyChord>>(); }
        catch (JsonException) { return new(); }
        if (saved == null) return map;
        // Load as a group so that two commands can exchange their defaults.
        foreach (var c in Commands)
            if (saved.TryGetValue(c.Action.ToString(), out var chord)) map[c.Action] = chord;
        if (Commands.Any(c => map[c.Action].InvalidReason() != null ||
            ((c.Action != ShortcutAction.Wake || map.Enabled) && map.Conflict(c.Action, map[c.Action]) != null)))
            return new ShortcutMap();
        return map;
    }

    public void Store(Preferences prefs)
    {
        prefs.Shortcut = Enabled;
        prefs.Shortcuts = JsonSerializer.SerializeToElement(_keys.ToDictionary(p => p.Key.ToString(), p => p.Value));
    }
}
