using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
namespace FluentFind;

internal sealed record Item(string Name, string Dir, long Size, long Modified, bool Folder)
{
    public string FullPath => Path.Join(Dir, Name);
    public string DisplaySize => Folder ? "" : FormatSize(Size);
    public string Date => Modified is > 0 and < 253402214400 ?
        DateTimeOffset.FromUnixTimeSeconds(Modified).ToLocalTime().ToString("yyyy/MM/dd  HH:mm") : "";
    static string FormatSize(long size)
    {
        if (size < 1024) return $"{size:N0} B";
        double value = size;
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        foreach (var unit in units)
        {
            value /= 1024;
            if (value < 1024) return $"{value:0.#} {unit}";
        }
        return $"{size:N0} B";
    }
}

internal sealed class Reply
{
    public string Type { get; set; } = "";
    public string? State { get; set; }
    public string? Mode { get; set; }
    public int Journals { get; set; }
    public int Volumes { get; set; }
    public long BuildMs { get; set; }
    public int Changes { get; set; }
    public int ParentReads { get; set; }
    public string? Location { get; set; }
    public int Count { get; set; }
    public long Id { get; set; }
    public int Total { get; set; }
    public int Offset { get; set; }
    public double Ms { get; set; }
    public Item[] Items { get; set; } = [];
    public string? Message { get; set; }
}

// A separate per-user process owns the index. The pipe is private to the parent.
internal sealed class EngineClient(DispatcherQueue dispatcher, Action<Reply> receive) : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    Process? _child;
    volatile bool _closed;
    void ReplyOnUi(Reply reply) => dispatcher.TryEnqueue(() => { if (!_closed) receive(reply); });
    public void Start()
    {
        try
        {
            var utf8 = new UTF8Encoding(false);
            var psi = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "fluentfind-engine.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, StandardInputEncoding = utf8,
                RedirectStandardOutput = true, StandardOutputEncoding = utf8,
                WorkingDirectory = AppContext.BaseDirectory
            };
            _child = Process.Start(psi) ?? throw new IOException("无法启动索引进程");
            var child = _child;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_closed && await child.StandardOutput.ReadLineAsync() is { } line)
                    {
                        if (JsonSerializer.Deserialize<Reply>(line, Json) is { } msg) ReplyOnUi(msg);
                    }
                    if (!_closed) Fail("索引进程已退出，请重试。");
                }
                catch (Exception ex) { if (!_closed) { App.Log(ex); Fail(ex.Message); } }
            });
        }
        catch (Exception e) { App.Log(e); Fail("无法启动索引进程，请检查程序目录中的 fluentfind-engine.exe。"); }
    }
    public void Send(object command)
    {
        try
        {
            if (!_closed && _child != null)
                _child.StandardInput.WriteLine(JsonSerializer.Serialize(command, Json));
        }
        catch (Exception ex) { if (!_closed) Fail(ex.Message); }
    }
    void Fail(string reason) => ReplyOnUi(new Reply { Type = "error", Message = reason });
    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        try { _child?.StandardInput.WriteLine("{\"cmd\":\"quit\"}"); _child?.StandardInput.Close(); }
        catch (Exception) { /* Child may have closed its end first. */ }
        _child?.Dispose();
    }
}

internal sealed class Preferences
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Temporary { get; set; }
    public bool Pinyin { get; set; } = true;
    public bool MatchPath { get; set; }
    public bool MatchCase { get; set; }
    public bool Compact { get; set; }
    public string? Density { get; set; }
    public string IconStyle { get; set; } = "System";
    public string? Accent { get; set; }
    public string? CustomColor { get; set; }
    public bool SyncAppIcon { get; set; }
    public int SearchHeight { get; set; } = Appearance.DefaultSearchHeight;
    public int CategoryHeight { get; set; } = Appearance.DefaultCategoryHeight;
    public int HeaderHeight { get; set; } = Appearance.DefaultHeaderHeight;
    public int? RowHeight { get; set; } // Missing in settings that use Density or Compact.
    public bool Highlight { get; set; } = true;
    public bool Stripe { get; set; }
    public int? RowContrast { get; set; }
    public string Scheme { get; set; } = "Classic";
    public bool CategoryIcons { get; set; } = true;
    public bool Ntfs { get; set; }
    public bool Shortcut { get; set; }
    // Migrate existing hotkey users without changing exit behavior for others.
    public bool? CloseToTray { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool TrayEnabled => !Temporary && (CloseToTray ?? Shortcut);
    public JsonElement? Shortcuts { get; set; }
    public string Theme { get; set; } = "Default";
    public double Ratio { get; set; } = 0.43;
    public JsonElement? Columns { get; set; }
    public string[] Roots { get; set; } = [];
    static string FileName => Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentFind", "settings.json");
    public static Preferences Load()
    {
        try
        {
            if (File.Exists(FileName) && JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName)) is { Roots: not null } prefs)
                return prefs;
        }
        catch (Exception ex) { App.Log(ex); }
        return new();
    }
    public bool Save()
    {
        if (Temporary) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FileName + ".tmp", FileName, true);
            return true;
        }
        catch (Exception ex) { App.Log(ex); return false; }
    }
}
