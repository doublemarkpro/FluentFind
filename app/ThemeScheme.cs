namespace FluentFind;

// Each scheme has a matched day/night pair. The row endpoints are explicit
// so changing the accent never makes the alternate rows illegible.
internal readonly record struct Surfaces(
    uint Frame, uint Input, uint Header, uint Paper, uint Alternate, uint Text, uint Detail);

internal sealed record ThemeScheme(string Id, string Name, string Accent, int RowContrast,
    Surfaces Light, Surfaces Dark)
{
    public static readonly ThemeScheme[] All =
    [
        new("Classic", "经典", "Blue", 0,
            new(0xF4F5F7, 0xFFFFFF, 0xF7F8FA, 0xFFFFFF, 0xE6E9EE, 0x1A1B1D, 0x535A65),
            new(0x202124, 0x303134, 0x292B2F, 0x232428, 0x3B3E45, 0xF5F6F8, 0xC4C8D0)),
        new("Ocean", "海风", "Azure", 2,
            new(0xD8ECF9, 0xF9FDFF, 0xE0F0FC, 0xF7FCFF, 0xD1E8F8, 0x102D43, 0x38576C),
            new(0x0D2035, 0x1C3851, 0x172F49, 0x0F2238, 0x203F5C, 0xE5F6FF, 0xB1CDE2)),
        new("Jade", "青瓷", "Teal", 1,
            new(0xD7F0EB, 0xF8FFFC, 0xE0F3EF, 0xF6FDFB, 0xCCEAE3, 0x113732, 0x385C57),
            new(0x102827, 0x22413E, 0x1A3534, 0x102523, 0x204440, 0xE0F8F4, 0xAFD2CA)),
        new("Forest", "松林", "Green", 3,
            new(0xDFEBD9, 0xFBFFF8, 0xE6F0E0, 0xFAFDF7, 0xDBE8D3, 0x20351E, 0x435D40),
            new(0x18291C, 0x2A4230, 0x253A2B, 0x16261B, 0x2B4733, 0xECF8E8, 0xBCD2B8)),
        new("Parchment", "暖砂", "Amber", 2,
            new(0xF4E6CB, 0xFFFCF5, 0xF7EEDC, 0xFFFBF2, 0xF0DFC2, 0x3D2C1D, 0x67513B),
            new(0x30251D, 0x49382A, 0x3C2E22, 0x282019, 0x463627, 0xFFF2DB, 0xDFC8AA)),
        new("Blossom", "樱花", "Rose", 1,
            new(0xF9DFE7, 0xFFFAFC, 0xFBE9EF, 0xFFFAFC, 0xF6DDE6, 0x41232F, 0x704656),
            new(0x331D2B, 0x4A2E3E, 0x3D2634, 0x2A1A25, 0x493042, 0xFFEAF3, 0xE0BDCD)),
        new("Lilac", "紫藤", "Violet", 2,
            new(0xE8E0FA, 0xFCFAFF, 0xF0EBFB, 0xFCFAFF, 0xE2DAF5, 0x2D2342, 0x594C70),
            new(0x251D3C, 0x3B3154, 0x302746, 0x201A31, 0x3D3157, 0xF4EBFF, 0xD0C4E8)),
        new("Graphite", "石墨", "Slate", 3,
            new(0xE0E3E8, 0xFDFEFF, 0xE9ECF0, 0xF9FAFC, 0xDADFE5, 0x1E242C, 0x424D5B),
            new(0x101113, 0x27292D, 0x202226, 0x131417, 0x2F3239, 0xF5F5F6, 0xC1C4CB))
    ];

    public static ThemeScheme Find(string? id) => Array.Find(All, s => s.Id == id) ?? All[0];
    public Surfaces For(bool dark) => dark ? Dark : Light;

    static uint Pack(double r, double g, double b) =>
        (uint)Math.Round(r) << 16 | (uint)Math.Round(g) << 8 | (uint)Math.Round(b);

    // Transfer the hue to a new neutral level. Limit each channel's offset
    // to the tint amount, without amplifying small differences in near-grays.
    readonly struct Tint
    {
        readonly double _r, _g, _b;

        public Tint(uint rgb)
        {
            int r = (byte)(rgb >> 16), g = (byte)(rgb >> 8), b = (byte)rgb;
            double center = .2126 * r + .7152 * g + .0722 * b;
            double span = Math.Max(96, Math.Max(Math.Max(r, Math.Max(g, b)) - center, center - Math.Min(r, Math.Min(g, b))));
            _r = (r - center) / span;
            _g = (g - center) / span;
            _b = (b - center) / span;
        }

        public uint At(int level, int amount) =>
            Pack(level + _r * amount, level + _g * amount, level + _b * amount);

        public uint Alternate(bool dark) => dark ? At(59, 24) : At(223, 28);
    }

    public static ThemeScheme Generate(uint rgb)
    {
        rgb &= 0xFFFFFF;
        var tint = new Tint(rgb);
        return new("Custom", "自定义", $"#{rgb:X6}", 2,
            new(tint.At(231, 22), tint.At(252, 3), tint.At(237, 16), tint.At(250, 5),
                tint.Alternate(false), tint.At(38, 20), tint.At(80, 18)),
            new(tint.At(31, 17), tint.At(52, 24), tint.At(42, 20), tint.At(34, 16),
                tint.Alternate(true), tint.At(241, 14), tint.At(201, 21)));
    }

    static double Luminance(uint rgb)
    {
        static double Linear(double c) => c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        return .2126 * Linear((byte)(rgb >> 16) / 255d) + .7152 * Linear((byte)(rgb >> 8) / 255d) +
            .0722 * Linear((byte)rgb / 255d);
    }

    public static uint AccentFor(uint rgb, bool dark)
    {
        rgb &= 0xFFFFFF;
        // Every channel of Alternate is darker (light mode) or lighter
        // (dark mode) than the other generated surfaces. Test that endpoint.
        double background = Luminance(new Tint(rgb).Alternate(dark)) + .05;
        bool Readable(uint color) => dark ? Luminance(color) + .05 >= 4.5 * background
                                          : (Luminance(color) + .05) * 4.5 <= background;
        if (Readable(rgb)) return rgb;

        // Find the smallest blend toward black or white that reaches 4.5:1
        // after rounding to displayable sRGB bytes.
        uint Blend(int step)
        {
            double Channel(byte c) => c + ((dark ? 255 : 0) - c) * step / 255d;
            return Pack(Channel((byte)(rgb >> 16)), Channel((byte)(rgb >> 8)), Channel((byte)rgb));
        }
        int low = 1, high = 255;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (Readable(Blend(mid))) high = mid;
            else low = mid + 1;
        }
        return Blend(low);
    }
}
