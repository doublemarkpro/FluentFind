using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT.Interop;
namespace FluentFind;

internal static class IconPreview
{
    public static WriteableBitmap Draw(int edge, uint? seed)
    {
        var pixels = AppIconArtwork.Render(edge, seed);
        var bitmap = new WriteableBitmap(edge, edge);
        pixels.CopyTo(0, bitmap.PixelBuffer, 0, pixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }
}

public sealed partial class MainWindow
{
    readonly WindowIcons _windowIcons;
    (uint Dpi, uint? Seed)? _iconState;

    void RefreshAppIcon()
    {
        uint? seed = _appearance.SyncAppIcon ? _colors.Seed(_appearance.Accent) : null;
        uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        if (_iconState == (dpi, seed)) return;
        if (_iconState == null || _iconState.Value.Seed != seed)
            _tray.SetIconSource(seed == null ? null : edge => WindowIcons.Create(edge, seed));
        AppLogo.Source = IconPreview.Draw((int)Math.Clamp(Math.Round(18 * dpi / 96d), 16, 144), seed);
        if (_windowIcons.Apply(dpi, seed)) _iconState = (dpi, seed);
        else
        {
            _iconState = null;
            var fallback = Path.Join(AppContext.BaseDirectory, "Assets", "FluentFind.ico");
            if (File.Exists(fallback)) AppWindow.SetIcon(fallback);
        }
    }
}
