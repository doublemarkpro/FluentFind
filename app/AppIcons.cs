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
    ShortcutIconMonitor? _shortcutIcons;

    // External shortcuts must reflect saved preferences, never a dialog preview.
    void SyncShortcutIcons()
    {
        if (_closed || _prefs.Temporary || Environment.ProcessPath is not string exe) return;
        if (_shortcutIcons == null)
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) return;
            var cache = Path.Combine(local, "FluentFind", "ShortcutIcons");
            if (!_prefs.SyncAppIcon && !Directory.Exists(cache)) return;
            var paths = new ShortcutIconSync(exe,
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Path.Join(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned"), cache);
            var queue = DispatcherQueue;
            _shortcutIcons = new ShortcutIconMonitor(paths, () => queue.TryEnqueue(() =>
            {
                if (!_closed && !_inTray) Notify("部分快捷方式图标未能同步。请检查文件权限，重新保存设置后再试。");
            }));
        }
        var saved = Appearance.Load(_prefs);
        _shortcutIcons.Request(saved.SyncAppIcon ? _colors.Seed(saved.Accent) : null);
    }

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
