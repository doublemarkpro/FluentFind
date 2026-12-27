using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FluentFind;

// The dialog edits an immutable draft. Closing the window mid-preview must
// never persist an unsaved choice or change the disk/shortcut configuration.
internal sealed record Appearance(string Theme = "Default",
    string IconStyle = "System", bool Highlight = true,
    int RowContrast = 0, bool CategoryIcons = true, string Scheme = "Classic",
    string CustomColor = "#0067B9", int SearchHeight = Appearance.DefaultSearchHeight,
    int CategoryHeight = Appearance.DefaultCategoryHeight, int HeaderHeight = Appearance.DefaultHeaderHeight,
    int RowHeight = Appearance.DefaultRowHeight, bool SyncAppIcon = false)
{
    public const int MinSearchHeight = 32, DefaultSearchHeight = 45, MaxSearchHeight = 72;
    public const int MinCategoryHeight = 28, DefaultCategoryHeight = 47, MaxCategoryHeight = 60;
    public const int MinHeaderHeight = 24, DefaultHeaderHeight = 33, MaxHeaderHeight = 56;
    public const int MinRowHeight = 22, DefaultRowHeight = 32, MaxRowHeight = 60;
    public static readonly (string Id, string Name)[] Themes =
        [("Default", "跟随系统"), ("Light", "浅色"), ("Dark", "深色")];
    public static readonly (string Id, string Name, int Height)[] Densities =
        [("Compact", "紧凑", 26), ("Standard", "标准", DefaultRowHeight), ("Roomy", "宽松", 40)];
    public static readonly (string Id, string Name)[] Icons =
        [("System", "系统图标"), ("Fluent", "彩色标签"), ("None", "不显示")];
    public static readonly string[] Contrasts = ["关闭", "轻柔", "适中", "明显"];
    public bool Stripe => RowContrast > 0;
    // Older builds can still open the nearest preset. The exact height wins on load.
    public string Density => Densities.MinBy(d => Math.Abs(d.Height - RowHeight)).Id;
    public int IconSize => Math.Clamp(RowHeight / 2 + 2, 16, 32);
    public bool SameExceptHeights(Appearance other) =>
        (this with { SearchHeight = other.SearchHeight, CategoryHeight = other.CategoryHeight,
            HeaderHeight = other.HeaderHeight, RowHeight = other.RowHeight }) == other;

    // A single selection drives the window, input, list and accent. Keep the
    // last custom seed even when another preset is currently selected.
    public string Accent => Scheme switch
    {
        "Custom" => CustomColor, "System" => "System", _ => ThemeScheme.Find(Scheme).Accent
    };
    public static string? NormalizeColor(string? value)
    {
        var hex = value.AsSpan().Trim();
        if (hex.StartsWith("#")) hex = hex[1..];
        return hex.Length == 6 && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb)
            ? $"#{rgb:X6}" : null;
    }
    public Appearance WithColor(string hex)
    {
        string color = NormalizeColor(hex) ?? throw new ArgumentException("需要六位十六进制颜色。", nameof(hex));
        return this with { Scheme = "Custom", CustomColor = color, RowContrast = Scheme == "Custom" ? RowContrast : 2 };
    }
    public Appearance WithScheme(string id)
    {
        if (id is "Custom" or "System") return this with { Scheme = id, RowContrast = 2 };
        var scheme = ThemeScheme.Find(id);
        return this with { Scheme = scheme.Id, RowContrast = scheme.RowContrast };
    }

    public static Appearance Load(Preferences p)
    {
        var color = NormalizeColor(p.CustomColor);
        // Older versions stored the theme and accent independently. Preserve
        // the chosen accent by selecting its corresponding unified preset.
        string scheme = p.Scheme switch
        {
            "Custom" => color == null ? "Classic" : "Custom",
            "System" => "System",
            _ when p.Accent == "System" => "System",
            _ => Array.Find(ThemeScheme.All, s => s.Accent == p.Accent)?.Id ?? ThemeScheme.Find(p.Scheme).Id
        };
        int defaultContrast = scheme is "System" or "Custom" ? 2 : ThemeScheme.Find(scheme).RowContrast;
        int contrast = p.RowContrast ?? (p.Stripe ? 1 : defaultContrast);
        int rowHeight = p.RowHeight ?? Array.Find(Densities, d => d.Id == p.Density).Height;
        if (p.RowHeight == null && rowHeight == 0) rowHeight = p.Compact ? 26 : DefaultRowHeight;
        return new(
            Themes.Any(t => t.Id == p.Theme) ? p.Theme : "Default",
            Icons.Any(t => t.Id == p.IconStyle) ? p.IconStyle : "System",
            p.Highlight, contrast is >= 0 and <= 3 ? contrast : defaultContrast, p.CategoryIcons, scheme,
            color ?? "#0067B9",
            p.SearchHeight is >= MinSearchHeight and <= MaxSearchHeight ? p.SearchHeight : DefaultSearchHeight,
            p.CategoryHeight is >= MinCategoryHeight and <= MaxCategoryHeight ? p.CategoryHeight : DefaultCategoryHeight,
            p.HeaderHeight is >= MinHeaderHeight and <= MaxHeaderHeight ? p.HeaderHeight : DefaultHeaderHeight,
            rowHeight is >= MinRowHeight and <= MaxRowHeight ? rowHeight : DefaultRowHeight,
            p.SyncAppIcon);
    }

    public void Store(Preferences p)
    {
        p.Theme = Theme;
        p.Accent = Accent;
        p.CustomColor = CustomColor;
        p.SyncAppIcon = SyncAppIcon;
        p.SearchHeight = SearchHeight;
        p.CategoryHeight = CategoryHeight;
        p.HeaderHeight = HeaderHeight;
        p.RowHeight = RowHeight;
        p.Density = Density;
        p.Compact = p.Density == "Compact";
        p.IconStyle = IconStyle;
        p.Highlight = Highlight;
        p.Stripe = Stripe;
        p.RowContrast = RowContrast;
        p.Scheme = Scheme;
        p.CategoryIcons = CategoryIcons;
    }
}

internal sealed class Palette
{
    public static readonly (string Id, string Name, uint Light, uint Dark)[] Choices = [
        ("Blue", "海蓝", 0x0067B9, 0x80C8FF),
        ("Azure", "天青", 0x006D91, 0x63D6FF),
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
    public SolidColorBrush Text { get; } = new();
    public SolidColorBrush Detail { get; } = new();
    public SolidColorBrush Match { get; } = new();
    public SolidColorBrush Selection { get; } = new();
    public SolidColorBrush Hover { get; } = new();
    public SolidColorBrush RowSelection { get; } = new();
    public SolidColorBrush RowHover { get; } = new();
    public SolidColorBrush Stripe { get; } = new();
    public SolidColorBrush Paper { get; } = new();
    public SolidColorBrush Frame { get; } = new();
    public SolidColorBrush Clear { get; } = new(Colors.Transparent);

    public static Color Rgb(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    public static Color Tint(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    public static Color Mix(Color a, Color b, double fraction)
    {
        byte Channel(byte from, byte to) => (byte)Math.Round(from + (to - from) * fraction);
        return Color.FromArgb(255, Channel(a.R,b.R), Channel(a.G,b.G), Channel(a.B,b.B));
    }
    public static Color Alternate(Surfaces surface, int level) =>
        Mix(Rgb(surface.Paper), Rgb(surface.Alternate), level / 3d);

    // Evaluate contrast when a palette changes, never when scrolling. Keep
    // the hue of a custom highlight as close as possible to the chosen hue.
    static double Luminance(Color c)
    {
        static double Linear(double s) => s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4);
        return .2126 * Linear(c.R / 255d) + .7152 * Linear(c.G / 255d) + .0722 * Linear(c.B / 255d);
    }
    static Color Legible(Color ink, double background, bool dark)
    {
        var endpoint = dark ? Colors.White : Colors.Black;
        for (int step = 0; step < 20; step++)
        {
            var sample = step == 0 ? ink : Mix(ink, endpoint, step * .05);
            double ratio = (Luminance(sample) + .05) / (background + .05);
            if (dark ? ratio >= 4.5 : ratio <= 1 / 4.5) return sample;
        }
        return endpoint;
    }
    public static uint ToRgb(Color color) => (uint)(color.R << 16 | color.G << 8 | color.B);

    public uint Seed(string id)
    {
        if (id == "System") return ToRgb(SystemColors.GetColorValue(UIColorType.Accent));
        if (id.StartsWith('#')) return uint.Parse(id.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Choices.First(c => c.Id == id).Light;
    }

    public ThemeScheme Resolve(Appearance style) => style.Scheme is "System" or "Custom"
        ? ThemeScheme.Generate(Seed(style.Accent)) : ThemeScheme.Find(style.Scheme);

    public Color AccentFor(string id, bool dark)
    {
        if (HighContrast) return SystemColors.UIElementColor(UIElementType.WindowText);
        if (id == "System" || id.StartsWith('#')) return Rgb(ThemeScheme.AccentFor(Seed(id), dark));
        var swatch = Choices.First(c => c.Id == id);
        return Rgb(dark ? swatch.Dark : swatch.Light);
    }

    public readonly record struct RowColors(Color Paper, Color Stripe, Color Hover, Color Selection,
        Color Text, Color Detail, Color Match);

    public static RowColors ForRows(Surfaces surface, Color accent, int contrast, bool dark)
    {
        var paper = Rgb(surface.Paper);
        var stripe = Alternate(surface, contrast);
        var hover = Mix(paper, accent, .115);
        var selection = Mix(paper, accent, .22);
        var worst = Luminance(paper);
        double WorstOf(Color color) => dark ? Math.Max(worst, Luminance(color)) : Math.Min(worst, Luminance(color));
        worst = WorstOf(stripe);
        worst = WorstOf(hover);
        worst = WorstOf(selection);
        return new(paper, stripe, hover, selection, Legible(Rgb(surface.Text), worst, dark),
            Legible(Rgb(surface.Detail), worst, dark), Legible(accent, worst, dark));
    }

    public void Update(Appearance style, ThemeScheme scheme, bool dark)
    {
        var surface = scheme.For(dark);
        var accent = AccentFor(style.Accent, dark);
        Accent.Color = accent;
        Ink.Color = HighContrast ? accent : Rgb(surface.Detail);
        Selection.Color = Tint(accent, dark ? (byte)48 : (byte)25);
        Hover.Color = Tint(Ink.Color, dark ? (byte)23 : (byte)15);
        if (HighContrast)
        {
            Frame.Color = Stripe.Color = Colors.Transparent;
            Paper.Color = SystemColors.UIElementColor(UIElementType.Window);
            Text.Color = Detail.Color = Match.Color = accent;
            RowHover.Color = Hover.Color;
            RowSelection.Color = Selection.Color;
            return;
        }
        Frame.Color = scheme.Id == "Classic" ? Colors.Transparent : Rgb(surface.Frame);
        var rows = ForRows(surface, accent, style.RowContrast, dark);
        Paper.Color = rows.Paper;
        Stripe.Color = rows.Stripe;
        RowHover.Color = rows.Hover;
        RowSelection.Color = rows.Selection;
        Text.Color = rows.Text;
        Detail.Color = rows.Detail;
        Match.Color = rows.Match;
    }
}

public sealed partial class MainWindow
{
    readonly Palette _colors = new();
    Appearance _appearance = new();
    event Action? PaletteChanged;

    void ApplyAppearance(Appearance style)
    {
        var before = _appearance;
        _appearance = style;
        SearchFrame.Height = style.SearchHeight;
        Search.Padding = new Thickness(0, (style.SearchHeight - 24) / 2, 6, 0);
        CategoryBar.Height = style.CategoryHeight;
        HeaderBar.Height = style.HeaderHeight;
        // Bars resize the viewport automatically. Row height changes the
        // number of visible rows even when the viewport itself stays put.
        if (_started && before.SameExceptHeights(style))
        {
            if (before.RowHeight != style.RowHeight) LayoutRows();
            return;
        }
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
        var scheme = _colors.Resolve(_appearance);
        _colors.Update(_appearance, scheme, dark);
        RefreshAppIcon();
        FrameTint.Background = _colors.Frame;
        SearchSymbol.Foreground = FocusLine.Background = _colors.Accent;
        // WinUI uses white text for selections in either appearance mode.
        if (_colors.HighContrast) Search.ClearValue(TextBox.SelectionHighlightColorProperty);
        else Search.SelectionHighlightColor = new SolidColorBrush(_colors.AccentFor(_appearance.Accent, false));
        StyleCategories();
        // Update shared resources in place so already-realized ToggleButton
        // visual states repaint even when the light/dark mode hasn't changed.
        foreach (string key in new[] { "Light", "Default" })
        {
            var resources = (ResourceDictionary)Root.Resources.ThemeDictionaries[key];
            bool night = key == "Default";
            var surface = scheme.For(night);
            ((SolidColorBrush)resources["ResultSurface"]).Color = Palette.Rgb(surface.Paper);
            ((SolidColorBrush)resources["HeaderSurface"]).Color = Palette.Rgb(surface.Header);
            ((SolidColorBrush)resources["ActiveInput"]).Color = Palette.Rgb(surface.Input);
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
        foreach (var (_, name, height) in Appearance.Densities)
            Choice(name, _appearance.RowHeight == height, _appearance with { RowHeight = height });
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (id, name) in Appearance.Icons)
            Choice(name == "不显示" ? "隐藏图标" : name, _appearance.IconStyle == id, _appearance with { IconStyle = id });
        menu.Items.Add(new MenuFlyoutSeparator());
        // Mixing icons and toggles reserves two leading columns on every row.
        var columns = new MenuFlyoutItem { Text = "管理列…" };
        columns.Click += (_, _) => OpenColumnSettings();
        menu.Items.Add(columns);
        var more = new MenuFlyoutItem { Text = "个性化设置…" };
        more.Click += SettingsClicked;
        menu.Items.Add(more);
        menu.ShowAt(ViewButton);
    }
}
