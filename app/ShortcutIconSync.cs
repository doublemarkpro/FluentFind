using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FluentFind;

// Runs on a background STA. Only edit icon locations owned by this copy of
// FluentFind. Keep the shell's AppUserModelID, pin state and launch details.
internal sealed class ShortcutIconSync
{
    readonly string _exe, _asset, _desktop, _programs, _pinned, _cache;
    public int Failures { get; private set; }

    public ShortcutIconSync(string executable, string desktop, string programs, string userPinned, string cacheRoot)
    {
        _exe = Path.GetFullPath(executable);
        _asset = Path.Join(Path.GetDirectoryName(_exe), "Assets", "FluentFind.ico");
        _desktop = desktop;
        _programs = programs;
        _pinned = userPinned;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(_exe.ToUpperInvariant()));
        _cache = Path.Combine(cacheRoot, Convert.ToHexString(key.AsSpan(0, 10)));
    }

    const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern void SHChangeNotify(int change, uint flags, string path, nint unused);
    static void Refresh(string path) => SHChangeNotify(0x2000, 0x2005, path, 0); // UPDATEITEM, PATHW | FLUSHNOWAIT

    static bool PathEquals(string raw, string expected)
    {
        string expanded = Environment.ExpandEnvironmentVariables(raw);
        return Path.IsPathFullyQualified(expanded) && Path.GetFullPath(expanded).Equals(expected, IgnoreCase);
    }

    // Include the previous icon source in the filename. This also works for
    // a shortcut copied or pinned from the Start menu after a color change.
    string? Managed(string path)
    {
        if (!string.Equals(Path.GetDirectoryName(path), _cache, IgnoreCase)) return null;
        string file = Path.GetFileName(path);
        if (file.Length != 12 || file[1] != '-' || !file.EndsWith(".ico", IgnoreCase) ||
            !uint.TryParse(file.AsSpan(2, 6), NumberStyles.AllowHexSpecifier, null, out _)) return null;
        return file[0] switch { 'd' => "", 'e' => _exe, 'a' => _asset, _ => null };
    }

    string? Original(ShortcutLink link)
    {
        if (link.IconPath.Length == 0) return "";
        if (PathEquals(link.IconPath, _exe)) return _exe;
        if (PathEquals(link.IconPath, _asset)) return _asset;
        return Managed(link.IconPath);
    }

    // Explorer caches icons by location. Change the resource name with the
    // color and publish the complete ICO before any shortcut points at it.
    bool Publish(string path, byte[] data)
    {
        if (!CacheLocationSafe())
            throw new IOException("图标缓存目录不能是链接。");
        Directory.CreateDirectory(_cache);
        var file = new FileInfo(path);
        if (file.LinkTarget != null) throw new IOException("图标文件不能是链接。");
        if (file.Exists && file.Length == data.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(data))
            return false;
        var temp = Path.Join(_cache, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream) stream.Write(data);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        Refresh(path);
        return true;
    }

    static bool LocalFolder(string dir) => Path.IsPathFullyQualified(dir) &&
        !dir.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(dir) && new DirectoryInfo(dir).LinkTarget == null;

    bool CacheLocationSafe()
    {
        var folder = new DirectoryInfo(_cache);
        return folder.LinkTarget == null && folder.Parent?.LinkTarget == null &&
            folder.Parent?.Parent?.LinkTarget == null;
    }

    public IEnumerable<(string Folder, string Filter, bool Recursive)> WatchLocations()
    {
        if (LocalFolder(_desktop)) yield return (_desktop, "*.lnk", false);
        if (LocalFolder(_programs)) yield return (_programs, "FluentFind.lnk", false);
        if (LocalFolder(_pinned)) yield return (_pinned, "*.lnk", true);
    }

    public int Apply(uint? seed)
    {
        Failures = 0;
        int changed = 0;
        byte[]? artwork = null;
        var published = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        void Update(string path)
        {
            bool owned = false;
            try
            {
                var file = new FileInfo(path);
                if (file.Name.StartsWith(".ff-", IgnoreCase) || !file.Exists ||
                    (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                    file.Length is <= 0 or > 1048576) return;
                using var link = new ShortcutLink(path);
                if (!PathEquals(link.Target, _exe) || link.IconIndex != 0) return;
                var original = seed.HasValue ? Original(link) : Managed(link.IconPath);
                if (original == null) return;
                owned = true;
                string desired = original;
                bool repaired = false;
                if (seed.HasValue)
                {
                    char kind = original == "" ? 'd' : original == _exe ? 'e' : 'a';
                    desired = Path.Join(_cache, $"{kind}-{seed.Value & 0xffffff:X6}.ico");
                    if (!published.TryGetValue(desired, out repaired))
                        published.Add(desired, repaired = Publish(desired, artwork ??= ShortcutIconFile.Encode(seed.Value)));
                }
                if (!desired.Equals(link.IconPath, IgnoreCase))
                {
                    link.SetIcon(desired, 0);
                    changed++;
                }
                else if (!repaired) return;
                Refresh(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                COMException or ArgumentException or NotSupportedException)
            {
                // Unrelated stale and unreadable shell links are common.
                if (owned) Failures++;
            }
        }
        void Scan(string directory, string filter = "*.lnk")
        {
            try
            {
                if (!LocalFolder(directory)) return;
                foreach (var path in Directory.EnumerateFiles(directory, filter)) Update(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failures++; }
        }
        Scan(_desktop);
        Scan(_programs, "FluentFind.lnk");
        if (LocalFolder(_pinned))
        {
            Scan(Path.Combine(_pinned, "TaskBar"));
            var implicitPins = Path.Combine(_pinned, "ImplicitAppShortcuts");
            if (LocalFolder(implicitPins))
                foreach (string group in Directory.EnumerateDirectories(implicitPins)) Scan(group);
        }
        if (changed > 0) Refresh(_exe);
        if (Failures == 0 && changed > 0) TrimCache(published);
        return changed;
    }

    void TrimCache(Dictionary<string, bool> current)
    {
        if (!LocalFolder(_cache) || !CacheLocationSafe()) return;
        // Retain a few previous colors for outstanding Shell icon requests.
        var old = new DirectoryInfo(_cache).EnumerateFiles("*.ico")
            .Where(f => Managed(f.FullName) != null && f.LinkTarget == null && !current.ContainsKey(f.FullName))
            .OrderByDescending(f => f.LastWriteTimeUtc).Skip(6);
        foreach (var file in old)
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
