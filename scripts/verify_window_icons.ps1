#requires -Version 7.7
# pwsh -NoProfile -File scripts\verify_window_icons.ps1
# Only a private hidden HWND and memory DC are used. No WinUI startup.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$icons = Get-Content -LiteralPath "$PSScriptRoot\..\app\WindowIcons.cs" -Raw -Encoding utf8
$art = Get-Content -LiteralPath "$PSScriptRoot\..\app\AppIconArtwork.cs" -Raw -Encoding utf8
$test = @'
public static class WindowIconVerification
{
    const uint GetIcon = 0x7F, SetIcon = 0x80;

    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo
    {
        public int Icon;
        public uint HotX, HotY;
        public nint Mask, Color;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Bitmap
    {
        public int Type, Width, Height, Stride;
        public ushort Planes, Bits;
        public nint Pixels;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Header
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPels, YPels;
        public uint Used, Important;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint CreateWindowExW(uint ex, string type, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int metric, uint dpi);
    [DllImport("user32.dll")] static extern bool GetIconInfo(nint icon, out IconInfo info);
    [DllImport("user32.dll")] static extern nint CopyIcon(nint icon);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] static extern uint GetGuiResources(nint process, uint flags);
    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern int GetObjectW(nint bitmap, int size, out Bitmap info);
    [DllImport("gdi32.dll")] static extern int GetDIBits(nint dc, nint bitmap, uint first, uint count,
        [Out] byte[] pixels, ref Header header, uint usage);

    static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
    static (uint Gdi, uint User) Handles() =>
        (GetGuiResources(GetCurrentProcess(), 0), GetGuiResources(GetCurrentProcess(), 1));

    static bool Alive(nint icon)
    {
        nint copy = CopyIcon(icon);
        if (copy == 0) return false;
        Check(DestroyIcon(copy), "Failed to free test copy");
        return true;
    }

    static void VerifyBitmap(nint dc, nint icon, int edge, uint? seed, int dominant)
    {
        Check(GetIconInfo(icon, out var info), "WM_GETICON returned an invalid handle");
        try
        {
            Check(info.Icon != 0 && GetObjectW(info.Color, Marshal.SizeOf<Bitmap>(), out var bitmap) != 0 &&
                bitmap.Width == edge && bitmap.Height == edge && bitmap.Bits == 32, $"Expected {edge}px BGRA icon");
            Check(GetObjectW(info.Mask, Marshal.SizeOf<Bitmap>(), out var mask) != 0 &&
                mask.Width == edge && mask.Height == edge && mask.Bits == 1, "Wrong AND mask");
            var header = new Header { Size = (uint)Marshal.SizeOf<Header>(), Width = edge, Height = -edge, Planes = 1, Bits = 32 };
            byte[] pixels = new byte[edge * edge * 4];
            Check(GetDIBits(dc, info.Color, 0, (uint)edge, pixels, ref header, 0) == edge, "Could not read the HICON bitmap");
            Check(pixels.AsSpan().SequenceEqual(AppIconArtwork.Render(edge, seed)), $"Wrong bitmap at {edge}px");

            // Sample the unobstructed folder face inside the lens. Channel order
            // is B,G,R,A. Also verify silhouette coverage without using Render.
            int center = 4 * (edge * (edge * 17 / 32) + edge * 7 / 16);
            for (int channel = 0; channel < 3; channel++)
                if (dominant < 0) Check(pixels[center + channel] == pixels[center], "Gray seed introduced a color cast");
                else if (channel != dominant) Check(pixels[center + dominant] > pixels[center + channel], "Wrong theme color");
            int white = 0, opaque = 0, soft = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i+3];
                Check(pixels[i] <= a && pixels[i+1] <= a && pixels[i+2] <= a, "Expected premultiplied BGRA");
                if (a == 255) opaque++;
                else if (a != 0) soft++;
                if (pixels[i] == 255 && pixels[i+1] == 255 && pixels[i+2] == 255) white++;
            }
            Check(white > 0 && soft > 0 && pixels[edge * 4 - 1] == 0 && opaque > edge * edge * .70,
                "Missing white lens, transparent corner or full-size folder");
        }
        finally
        {
            // GetIconInfo returns two new bitmaps. WM_GETICON only borrows its HICON.
            if (info.Color != 0) DeleteObject(info.Color);
            if (info.Mask != 0) DeleteObject(info.Mask);
        }
    }

    public static void Run()
    {
        nint hwnd = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Check(hwnd != 0, "Could not create the hidden test window");
        nint dc = CreateCompatibleDC(0);
        try
        {
            Check(dc != 0 && WindowIcons.Create(0, null) == 0 && WindowIcons.Create(513, null) == 0, "Edge validation");
            nint Get(nuint kind) => SendMessageW(hwnd, GetIcon, kind, 0);
            using var icons = new WindowIcons(hwnd);
            void Apply(uint dpi, uint? seed, int channel)
            {
                var small = Get(0);
                var large = Get(1);
                Check(icons.Apply(dpi, seed), "WM_SETICON failed");
                Check(Get(0) != Get(1) && Get(0) != small && Get(1) != large, "Both slots must be updated");
                VerifyBitmap(dc, Get(0), GetSystemMetricsForDpi(49, dpi), seed, channel);
                VerifyBitmap(dc, Get(1), GetSystemMetricsForDpi(11, dpi), seed, channel);
                Check((small == 0 || !Alive(small)) && (large == 0 || !Alive(large)), "Replaced HICON leaked");
            }

            Apply(96, null, 0);
            Apply(192, 0xDA3751, 2);
            icons.Dispose();
            var baseline = Handles();
            Apply(96, null, 0);
            var active = Handles();
            // Windows can account for backing bitmaps as GDI resources for
            // as long as an icon is alive. Compare like-for-like below.
            Check(baseline.Gdi > 0 && baseline.User > 0 && active.User == baseline.User + 2,
                $"Expected exactly two live HICONs, GDI/USER {baseline} -> {active}");
            uint[] resolutions = [96, 120, 144, 192, 240];
            (uint? Seed, int Channel)[] themes = [(null,0), (0xDA3751,2), (0x29B376,1), (0x255EF0,0), (0,-1), (0xFFFFFF,-1)];
            const int rounds = 120;
            for (int i = 0; i < rounds; i++)
            {
                var theme = themes[i % themes.Length];
                Apply(resolutions[i % resolutions.Length], theme.Seed, theme.Channel);
            }
            var after = Handles();
            Check(after == active, $"GDI/USER drifted from {active} to {after}");
            nint lastSmall = Get(0), lastLarge = Get(1);
            icons.Dispose();
            icons.Dispose();
            Check(Get(0) == 0 && Get(1) == 0 && !Alive(lastSmall) && !Alive(lastLarge) && Handles() == baseline,
                "Dispose left icons attached or leaked handles");

            // Framework-owned replacements must survive the window icon manager.
            Apply(144, 0x29B376, 1);
            nint foreign = WindowIcons.Create(24, null);
            Check(foreign != 0, "Could not make a replacement icon");
            try
            {
                SendMessageW(hwnd, SetIcon, 0, foreign);
                icons.Dispose();
                Check(Get(0) == foreign && Alive(foreign) && Get(1) == 0, "Destroyed another owner's icon");
            }
            finally
            {
                SendMessageW(hwnd, SetIcon, 0, 0);
                DestroyIcon(foreign);
            }
            Check(Handles() == baseline, "Ownership test leaked GDI or USER objects");
            Console.WriteLine($"PASS  {rounds} small/large icon changes, {resolutions.Length} DPIs, {themes.Length} themes. " +
                $"GDI/USER {baseline} -> {active} -> {after} -> {Handles()} after disposal.");
        }
        finally
        {
            if (dc != 0) DeleteDC(dc);
            DestroyWindow(hwnd);
        }
    }
}
'@
# Merge the two file-scoped namespaces for a single in-memory compilation.
$artBody = ($art -split 'namespace FluentFind;', 2)[1]
Add-Type -TypeDefinition ("#nullable enable`nusing System.Numerics;`n" + $icons + "`n" + $artBody + "`n" + $test) -CompilerOptions /optimize+
[FluentFind.WindowIconVerification]::Run()
