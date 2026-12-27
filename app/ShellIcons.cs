using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

namespace FluentFind;

/// <summary>File type icons shared by the results list and appearance preview.</summary>
internal static class ShellIcons
{
    // Only the XAML thread touches the controls, cache and waiting list.
    // A null extension identifies a directory. An empty one is a plain file.
    readonly record struct Key(string? Extension, bool Small, int Pixels);
    const int Capacity = 256;
    static readonly Dictionary<Key, WriteableBitmap?> Cache = [];
    static readonly Queue<Key> Order = new();
    static readonly Dictionary<Border, Key> Waiting = [];
    static readonly ConditionalWeakTable<Border, Visuals> Rows = new();
    static bool _reading;

    sealed class Visuals
    {
        Viewbox? _vector;
        Image? _image;

        public void Vector(Border slot, string name, bool folder)
        {
            if (_vector is null)
                _vector = new Viewbox { Child = FileGlyph.Create(name, folder), Stretch = Stretch.Uniform };
            else
                FileGlyph.Update(_vector.Child, name, folder);
            if (slot.Child != _vector) slot.Child = _vector;
        }

        public void Bitmap(Border slot, WriteableBitmap bitmap)
        {
            _image ??= new Image { Stretch = Stretch.Uniform, IsHitTestVisible = false };
            if (_image.Source != bitmap) _image.Source = bitmap;
            if (slot.Child != _image) slot.Child = _image;
        }
    }

    public static void Cancel(Border slot) => Waiting.Remove(slot);

    public static void Set(Border slot, string name, bool folder, string mode)
    {
        Waiting.Remove(slot);
        if (mode == "None") return;
        var row = Rows.GetOrCreateValue(slot);
        if (mode == "Fluent")
        {
            row.Vector(slot, name, folder);
            return;
        }

        var extension = Path.GetExtension(name.AsSpan());
        string? type = folder ? null : extension.Length is > 1 and <= 64
            ? extension.ToString().ToLowerInvariant() : "";
        double scale = slot.XamlRoot?.RasterizationScale ?? GetDpiForSystem() / 96d;
        int small = GetSystemMetrics(SM_CXSMICON);
        bool useSmall = (double.IsFinite(slot.Width) ? slot.Width : 16) * scale <= small;
        var key = new Key(type, useSmall, Math.Clamp(useSmall ? small : GetSystemMetrics(SM_CXICON), 16, 96));
        if (Cache.TryGetValue(key, out var bitmap))
        {
            if (bitmap is not null) row.Bitmap(slot, bitmap);
            else row.Vector(slot, name, folder);
            return;
        }

        // Show a correct placeholder immediately. Rebinding a recycled slot
        // supersedes its previous request, even during a long scrollbar drag.
        row.Vector(slot, name, folder);
        Waiting[slot] = key;
        ReadNext();
    }

    static void ReadNext()
    {
        if (_reading || Waiting.Count == 0) return;
        _reading = true;
        var (slot, key) = Waiting.First();
        var dispatcher = slot.DispatcherQueue;
        // Only one Shell request is in flight. All visible slots with the same
        // key share it, and obsolete requests never enter the thread pool.
        _ = Task.Run(() =>
        {
            byte[]? pixels = null;
            try { pixels = Extract(key); }
            catch (Exception error) { App.Log(error); }
            dispatcher.TryEnqueue(() => Complete(key, pixels));
        });
    }

    static void Complete(Key key, byte[]? pixels)
    {
        try
        {
            var slots = Waiting.Where(pair => pair.Value == key).Select(pair => pair.Key).ToArray();
            foreach (var slot in slots) Waiting.Remove(slot);
            WriteableBitmap? bitmap = null;
            if (pixels is not null)
            {
                bitmap = new WriteableBitmap(key.Pixels, key.Pixels);
                pixels.CopyTo(0, bitmap.PixelBuffer, 0, key.Pixels * key.Pixels * 4);
                bitmap.Invalidate();
            }
            if (Cache.Count == Capacity) Cache.Remove(Order.Dequeue());
            Cache.Add(key, bitmap);
            Order.Enqueue(key);
            if (bitmap is not null)
                foreach (var slot in slots) Rows.GetOrCreateValue(slot).Bitmap(slot, bitmap);
        }
        catch (Exception error) { App.Log(error); }
        finally
        {
            _reading = false;
            ReadNext();
        }
    }

    static byte[]? Extract(Key key)
    {
        if (CoInitializeEx(0, COINIT_MULTITHREADED) < 0) return null;
        ShellFileInfo info = default;
        try
        {
            // Only a synthetic name and its attributes reach the Shell. No
            // file content, network path, executable or thumbnail is opened.
            uint attributes = key.Extension is null ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            uint flags = SHGFI_ICON | SHGFI_USEFILEATTRIBUTES | (key.Small ? SHGFI_SMALLICON : 0u);
            if (SHGetFileInfoW("item" + key.Extension, attributes, out info,
                (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == 0 || info.Icon == 0) return null;
            return Draw(info.Icon, key.Pixels);
        }
        finally
        {
            if (info.Icon != 0) DestroyIcon(info.Icon);
            CoUninitialize();
        }
    }

    // Draw over black and white in one top-down DIB. Black gives premultiplied
    // BGR and the difference gives transparency, including legacy AND masks.
    static byte[]? Draw(nint icon, int size)
    {
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) return null;
        nint dib = 0, previous = 0;
        try
        {
            var header = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = size, Height = -2 * size,
                Planes = 1, BitsPerPixel = 32
            };
            dib = CreateDIBSection(dc, in header, 0, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return null;
            previous = SelectObject(dc, dib);
            if (previous == 0) return null;
            int bytes = size * size * 4;
            var buffer = new byte[bytes * 2];
            Array.Fill(buffer, byte.MaxValue, bytes, bytes);
            Marshal.Copy(buffer, 0, bits, buffer.Length);
            if (!DrawIconEx(dc, 0, 0, icon, size, size, 0, 0, DI_NORMAL) ||
                !DrawIconEx(dc, 0, size, icon, size, size, 0, 0, DI_NORMAL) || !GdiFlush())
                return null;
            Marshal.Copy(bits, buffer, 0, buffer.Length);
            for (int i = 0; i < bytes; i += 4)
                buffer[i + 3] = (byte)Math.Min(255, 255 + buffer[i] - buffer[bytes + i]);
            return buffer;
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (dib != 0) DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    const int SM_CXICON = 11, SM_CXSMICON = 49;
    const uint COINIT_MULTITHREADED = 0, DI_NORMAL = 3;
    const uint SHGFI_ICON = 0x100, SHGFI_USEFILEATTRIBUTES = 0x10, SHGFI_SMALLICON = 1;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string? TypeName;
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
    }

    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved, uint mode);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nuint SHGetFileInfoW(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] static extern bool DrawIconEx(nint dc, int x, int y, nint icon,
        int width, int height, uint frame, nint background, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, in BitmapHeader header,
        uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
}
