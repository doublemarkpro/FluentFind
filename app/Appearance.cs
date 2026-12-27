using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FluentFind;

// The dialog edits an immutable draft. Closing the window mid-preview must
// never persist an unsaved choice or change the disk/shortcut configuration.
internal sealed record Appearance(string Theme = "Default", string Accent = "Blue",
    string IconStyle = "System", string Density = "Standard", bool Highlight = true,
    bool Stripe = false, bool CategoryIcons = true)
{
    public static readonly (string Id, string Name)[] Themes =
        [("Default", "跟随系统"), ("Light", "浅色"), ("Dark", "深色")];
    public static readonly (string Id, string Name)[] Densities =
        [("Compact", "紧凑"), ("Standard", "标准"), ("Roomy", "宽松")];
    public static readonly (string Id, string Name)[] Icons =
        [("System", "系统图标"), ("Fluent", "彩色标签"), ("None", "不显示")];
    public int RowHeight => Density switch { "Compact" => 26, "Roomy" => 40, _ => 32 };
    public int IconSize => Density switch { "Compact" => 16, "Roomy" => 22, _ => 18 };

    public static Appearance Load(Preferences p) => new(
        Themes.Any(t => t.Id == p.Theme) ? p.Theme : "Default",
        Palette.Choices.Any(t => t.Id == p.Accent) ? p.Accent : "Blue",
        Icons.Any(t => t.Id == p.IconStyle) ? p.IconStyle : "System",
        Densities.Any(t => t.Id == p.Density) ? p.Density! : p.Compact ? "Compact" : "Standard",
        p.Highlight, p.Stripe, p.CategoryIcons);

    public void Store(Preferences p)
    {
        p.Theme = Theme;
        p.Accent = Accent;
        p.Density = Density;
        p.Compact = Density == "Compact";
        p.IconStyle = IconStyle;
        p.Highlight = Highlight;
        p.Stripe = Stripe;
        p.CategoryIcons = CategoryIcons;
    }
}

internal sealed class Palette
{
    public static readonly (string Id, string Name, uint Light, uint Dark)[] Choices = [
        ("Blue", "海蓝", 0x0067B9, 0x80C8FF),
        ("Teal", "青碧", 0x00776C, 0x58DECA),
        ("Green", "松绿", 0x32733E, 0x8EDB91),
        ("Amber", "琥珀", 0xA64F00, 0xFFB762),
        ("Rose", "玫瑰", 0xB32557, 0xFF90B7),
        ("Violet", "紫罗兰", 0x7140BB, 0xC3A1FF),
        ("Slate", "石墨", 0x485B74, 0xB6C8DE),
        ("System", "系统强调色", 0, 0)
    ];
    internal UISettings SystemColors { get; } = new();
    readonly AccessibilitySettings _accessibility = new();
    public bool HighContrast => _accessibility.HighContrast;
    public SolidColorBrush Accent { get; } = new();
    public SolidColorBrush Ink { get; } = new();
    public SolidColorBrush Selection { get; } = new();
    public SolidColorBrush Hover { get; } = new();
    public SolidColorBrush Stripe { get; } = new();
    public SolidColorBrush Clear { get; } = new(Colors.Transparent);

    public static Color Rgb(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    public static Color Tint(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    public Color AccentFor(string id, bool dark)
    {
        if (HighContrast) return SystemColors.UIElementColor(UIElementType.WindowText);
        if (id == "System")
            return SystemColors.GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1);
        var swatch = Choices.First(c => c.Id == id);
        return Rgb(dark ? swatch.Dark : swatch.Light);
    }

    public void Update(string id, bool dark)
    {
        var accent = AccentFor(id,dark);
        Accent.Color = accent;
        Ink.Color = HighContrast ? accent : Rgb(dark ? 0xD2D6E0u : 0x444E60u);
        Selection.Color = Tint(accent, dark ? (byte)48 : (byte)25);
        Hover.Color = Tint(Ink.Color, dark ? (byte)23 : (byte)15);
        Stripe.Color = Tint(Ink.Color, dark ? (byte)10 : (byte)7);
    }
}

public sealed partial class MainWindow
{
    readonly Palette _colors = new();
    Appearance _appearance = new();
    event Action? PaletteChanged;

    void ApplyAppearance(Appearance style)
    {
        _appearance = style;
        Root.RequestedTheme = style.Theme switch {
            "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default
        };
        RefreshColors();
        if (_started) LayoutRows();
    }

    void RefreshColors()
    {
        if (_closed) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        AppWindow.TitleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Palette.Tint(dark ? Colors.White : Colors.Black, 24);
        _colors.Update(_appearance.Accent, dark);
        SearchSymbol.Foreground = FocusLine.Background = _colors.Accent;
        StyleCategories();
        // Update shared resources in place so already-realized ToggleButton
        // visual states repaint even when the light/dark mode hasn't changed.
        foreach (string key in new[] { "Light", "Default" })
        {
            var resources = (ResourceDictionary)Root.Resources.ThemeDictionaries[key];
            bool night = key == "Default";
            var accent = _colors.AccentFor(_appearance.Accent, night);
            foreach (var name in new[] { "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver",
                "AccentButtonBackground", "CheckBoxCheckBackgroundFillChecked", "AccentFillColorDefaultBrush",
                "AccentFillColorSecondaryBrush", "CheckBoxCheckBackgroundFillCheckedPointerOver" })
                ((SolidColorBrush)resources[name]).Color = accent;
            ((SolidColorBrush)resources["ToggleButtonBackgroundChecked"]).Color =
                Palette.Tint(accent, night ? (byte)50 : (byte)26);
            ((SolidColorBrush)resources["ToggleButtonBackgroundCheckedPointerOver"]).Color =
                Palette.Tint(accent, night ? (byte)68 : (byte)42);
        }
        PaletteChanged?.Invoke();
    }

    void ViewClicked(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Choice(string text, bool selected, Appearance next)
        {
            var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = selected };
            item.Click += (_,_) =>
            {
                next.Store(_prefs);
                ApplyAppearance(next);
                SavePreferences();
                Search.Focus(FocusState.Programmatic);
            };
            menu.Items.Add(item);
        }
        foreach (var (id, name) in Appearance.Densities)
            Choice(name, _appearance.Density == id, _appearance with { Density = id });
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (id, name) in Appearance.Icons)
            Choice(name == "不显示" ? "隐藏图标" : name, _appearance.IconStyle == id, _appearance with { IconStyle = id });
        menu.Items.Add(new MenuFlyoutSeparator());
        // Mixing icons and toggles reserves two leading columns on every row.
        var more = new MenuFlyoutItem { Text = "个性化设置…" };
        more.Click += SettingsClicked;
        menu.Items.Add(more);
        menu.ShowAt(ViewButton);
    }
}
