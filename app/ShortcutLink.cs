using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace FluentFind;

// Use on the caller's STA. Read the stored path without resolving, locating
// or launching the target. Edit the loaded object so all other fields survive.
internal sealed class ShortcutLink : IDisposable
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, nint findData, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int count);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int count);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
    }

    static readonly object CommitLock = new();
    readonly string _path;
    IShellLinkW? _link;
    byte[] _revision;
    public string Target { get; }
    public string IconPath { get; private set; }
    public int IconIndex { get; private set; }

    public ShortcutLink(string path)
    {
        _path = Path.GetFullPath(path);
        if (!Path.GetExtension(_path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("需要 Windows 快捷方式文件。", nameof(path));
        using var original = File.OpenRead(_path);
        _revision = SHA256.HashData(original);
        _link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)_link).Load(_path, 0x40); // STGM_READ | STGM_SHARE_DENY_NONE
            var buffer = new StringBuilder(32768);
            _link.GetPath(buffer, buffer.Capacity, 0, 4); // SLGP_RAWPATH
            Target = buffer.ToString();
            buffer.Clear();
            _link.GetIconLocation(buffer, buffer.Capacity, out int index);
            IconPath = buffer.ToString();
            IconIndex = index;
        }
        catch { Dispose(); throw; }
    }

    public void SetIcon(string path, int index)
    {
        ObjectDisposedException.ThrowIf(_link == null, this);
        ArgumentNullException.ThrowIfNull(path);
        if (path.Contains('\0')) throw new ArgumentException("图标路径无效。", nameof(path));
        if (path.Length == 0) index = 0;
        if (path == IconPath && index == IconIndex) return;

        // Save a copy in the same folder to preserve relative target paths.
        // Keep the original intact until Shell can read back the exact edit.
        string temp = Path.Join(Path.GetDirectoryName(_path), $".ff-{Guid.NewGuid():N}.lnk");
        using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        bool replaced = false;
        try
        {
            _link.SetIconLocation(path, index);
            ((IPersistFile)_link).Save(temp, false);
            using var saved = new ShortcutLink(temp);
            if (!Target.Equals(saved.Target, StringComparison.OrdinalIgnoreCase) ||
                !path.Equals(saved.IconPath, StringComparison.OrdinalIgnoreCase) || index != saved.IconIndex)
                throw new InvalidDataException("快捷方式校验失败，已保留原文件。");

            // Serialize our own writers. Deny external in-place writes while
            // checking the revision, but allow ReplaceFile to exchange names.
            lock (CommitLock)
            {
                using var current = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!_revision.AsSpan().SequenceEqual(SHA256.HashData(current)))
                    throw new IOException("快捷方式已被其他程序修改，未覆盖。");
                File.Replace(temp, _path, null);
                replaced = true;
            }
            _revision = saved._revision;
            IconPath = saved.IconPath;
            IconIndex = saved.IconIndex;
        }
        finally { if (!replaced) File.Delete(temp); }
    }

    public void Dispose()
    {
        if (_link != null) Marshal.FinalReleaseComObject(_link);
        _link = null;
    }
}
