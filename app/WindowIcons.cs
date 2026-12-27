using System;
using System.Runtime.InteropServices;

namespace FluentFind;

// Only the running window changes color. Keep the installed EXE/ICO immutable
// so the updater can validate its baseline and different users can choose colors.
internal sealed class WindowIcons(nint hwnd) : IDisposable
{
    const uint SetIcon = 0x80, GetIcon = 0x7f;
    nint _small, _large;

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPels, YPels;
        public uint Used, Important;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo
    {
        public int IsIcon;
        public uint HotX, HotY;
        public nint Mask, Color;
    }

    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage,
        out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint CreateBitmap(int width, int height, uint planes, uint depth, byte[] bits);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint message, nuint wParam, nint lParam);

    // Caller owns the returned HICON. CreateIconIndirect copies both bitmaps.
    public static nint Create(int edge, uint? seed)
    {
        if (edge is <= 0 or > 512) return 0;
        byte[] pixels = AppIconArtwork.Render(edge, seed);
        var header = new BitmapHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = edge, Height = -edge, Planes = 1, Bits = 32
        };
        var info = new IconInfo { IsIcon = 1 };
        try
        {
            info.Color = CreateDIBSection(0, ref header, 0, out nint bits, 0, 0);
            if (info.Color == 0 || bits == 0) return 0;
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            int stride = (edge + 15) / 16 * 2;
            var mask = new byte[stride * edge];
            for (int y = 0; y < edge; y++)
            for (int x = 0; x < edge; x++)
                if (pixels[(y * edge + x) * 4 + 3] == 0)
                    mask[y * stride + x / 8] |= (byte)(128 >> (x % 8));
            info.Mask = CreateBitmap(edge, edge, 1, 1, mask);
            return info.Mask == 0 ? 0 : CreateIconIndirect(ref info);
        }
        finally
        {
            if (info.Mask != 0) DeleteObject(info.Mask);
            if (info.Color != 0) DeleteObject(info.Color);
        }
    }

    public bool Apply(uint dpi, uint? seed)
    {
        var small = Create(GetSystemMetricsForDpi(49, dpi), seed); // SM_CXSMICON
        if (small == 0) return false;
        var large = Create(GetSystemMetricsForDpi(11, dpi), seed); // SM_CXICON
        if (large == 0) { DestroyIcon(small); return false; }
        SendMessageW(hwnd, SetIcon, 0, small);
        SendMessageW(hwnd, SetIcon, 1, large);
        // Ignore the returned handles, which can belong to the framework.
        if (_small != 0) DestroyIcon(_small);
        if (_large != 0) DestroyIcon(_large);
        _small = small;
        _large = large;
        return true;
    }

    public void Dispose()
    {
        void Release(ref nint icon, nuint kind)
        {
            if (icon == 0) return;
            if (SendMessageW(hwnd, GetIcon, kind, 0) == icon) SendMessageW(hwnd, SetIcon, kind, 0);
            DestroyIcon(icon);
            icon = 0;
        }
        Release(ref _small, 0);
        Release(ref _large, 1);
    }
}
