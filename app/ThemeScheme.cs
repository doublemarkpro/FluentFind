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
}
