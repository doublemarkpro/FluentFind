using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace FluentFind;

/// <summary>Small vector icons for the recycled results list. Use on the XAML thread.</summary>
public static class FileGlyph
{
    // Keep the visual tree local to each row. Only the brushes and factories are shared;
    // no disk access, Shell extraction, XAML parsing or image decoding on scroll.
    public static UIElement Create(string name, bool folder)
    {
        var label = new TextBlock
        {
            FontFamily = Typeface,
            FontSize = 6.5,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            IsTextScaleFactorEnabled = false,
            CharacterSpacing = -14,
            Foreground = White,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        var badge = new Border
        {
            Width = 16, Height = 8, CornerRadius = new CornerRadius(1.6), Child = label
        };
        Canvas.SetTop(badge, 8);
        var icon = new Canvas
        {
            Width = 18, Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children = { Layer(), Layer(), Layer(), badge, Layer() }
        };
        Update(icon, name, folder);
        return icon;
    }

    /// <summary>Rebind a glyph returned by Create without replacing visual elements.</summary>
    public static void Update(UIElement icon, string name, bool folder)
    {
        var canvas = (Canvas)icon;
        string key = folder ? "folder" : Classify(name);
        if (canvas.Tag as string == key) return;
        bool wasFolder = canvas.Tag as string == "folder";
        var children = canvas.Children;
        var badge = (Border)children[3];
        var mark = (ShapePath)children[4];

        if (canvas.Tag is not string || wasFolder != folder)
        {
            Paint((ShapePath)children[0], folder ? Back : Paper, folder ? Amber : Ivory,
                  folder ? FolderEdge : PaperEdge);
            Paint((ShapePath)children[1], folder ? Insert : Fold, folder ? Cream : FoldShade);
            Paint((ShapePath)children[2], folder ? Flap : Rule, folder ? Honey : Ink);
        }
        canvas.Tag = key;
        if (folder || key == "")
        {
            badge.Visibility = Visibility.Collapsed;
            mark.Visibility = folder ? Visibility.Collapsed : Visibility.Visible;
            if (!folder) Paint(mark, Lines, Ink);
            return;
        }

        var (color, symbol) = Style(key);
        badge.Background = color;
        badge.Visibility = Visibility.Visible;
        ((TextBlock)badge.Child).Text = symbol is null ? key : "";
        mark.Visibility = symbol is null ? Visibility.Collapsed : Visibility.Visible;
        if (symbol is not null) Paint(mark, symbol, White);
    }

    static string Classify(string name)
    {
        var ext = System.IO.Path.GetExtension(name.AsSpan());
        if (ext.Length is < 2 or > 12) return "";
        Span<char> lower = stackalloc char[12];
        int length = ext.ToLowerInvariant(lower);
        if (length <= 0) return "";
        ReadOnlySpan<char> suffix = lower[..length];
        return suffix switch
        {
            ".pdf" => "PDF",
            ".doc" or ".docx" or ".docm" => "DOC",
            ".rtf" => "RTF",
            ".odt" => "ODT",
            ".wps" => "WPS",
            ".xls" or ".xlsx" or ".xlsm" => "XLS",
            ".ods" => "ODS",
            ".et" => "ET",
            ".csv" => "CSV",
            ".ppt" or ".pptx" => "PPT",
            ".odp" => "ODP",
            ".dps" => "DPS",
            ".txt" => "TXT",
            ".md" => "MD",
            ".exe" => "EXE",
            ".com" or ".msi" or ".msix" or ".appx" or ".msixbundle" => "app",
            ".dll" => "DLL",
            ".sys" => "SYS",
            ".ini" or ".cfg" or ".conf" or ".config" => "CFG",
            ".log" => "LOG",
            ".pcbdoc" or ".pcblib" or ".kicad_pcb" => "PCB",
            ".schdoc" or ".schlib" or ".kicad_sch" => "SCH",
            ".zip" => "ZIP",
            ".tar" => "TAR",
            ".gz" => "GZ",
            ".xz" => "XZ",
            ".bz2" => "BZ2",
            ".tgz" => "TGZ",
            ".zst" => "ZST",
            ".rar" => "RAR",
            ".7z" => "7Z",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".bmp" or ".ico"
                or ".webp" or ".avif" or ".heic" or ".tif" or ".tiff" or ".psd" => "image",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" => "video",
            ".wav" or ".mp3" or ".m4a" or ".ogg" or ".flac" or ".aac" or ".opus" => "audio",
            ".cs" or ".csx" => "C#",
            ".py" or ".pyw" => "PY",
            ".rs" => "RS",
            ".js" or ".jsx" or ".mjs" => "JS",
            ".ts" or ".tsx" => "TS",
            ".c" or ".cpp" or ".cc" or ".h" or ".hpp" or ".html" or ".xaml" or ".json"
                or ".xml" or ".css" or ".go" or ".java" or ".ps1" or ".cmd" or ".bat" => "code",
            _ => ""
        };
    }

    static (Brush Color, Func<Geometry>? Symbol) Style(string key) => key switch
    {
        "PDF" => (Crimson, null),
        "XLS" or "CSV" or "ODS" or "ET" => (Green, null),
        "PPT" or "ODP" or "DPS" or "RS" => (Orange, null),
        "ZIP" or "RAR" or "7Z" or "TAR" or "GZ" or "XZ" or "BZ2" or "TGZ" or "ZST" or "JS" => (Ochre, null),
        "SYS" or "DLL" or "TXT" or "MD" or "CFG" or "LOG" => (Slate, null),
        "C#" => (Purple, null),
        "PCB" => (Circuit, null),
        "SCH" => (Schematic, null),
        "app" => (Blue, Window),
        "code" => (Indigo, Brackets),
        "image" => (Teal, Landscape),
        "video" => (Purple, Play),
        "audio" => (Rose, Note),
        _ => (Blue, null)
    };

    static ShapePath Layer() => new()
    {
        Width = 18, Height = 18, Stretch = Stretch.None, StrokeThickness = 0.8,
        StrokeLineJoin = PenLineJoin.Round
    };

    static void Paint(ShapePath layer, Func<Geometry> data, Brush fill, Brush? stroke = null)
    {
        // Each PathGeometry may have only one XAML parent.
        if (layer.Tag is not Dictionary<Func<Geometry>,Geometry> cache)
            layer.Tag = cache = new();
        if (!cache.TryGetValue(data, out var shape)) cache[data] = shape = data();
        layer.Data = shape;
        layer.Fill = fill;
        layer.Stroke = stroke;
    }

    static Color Rgb(uint c) => Color.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c);
    static Brush Solid(uint c) => new SolidColorBrush(Rgb(c));
    static Brush Wash(uint top, uint bottom) => new LinearGradientBrush
    {
        StartPoint = new Point(0.25, 0), EndPoint = new Point(0.55, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop { Offset = 0, Color = Rgb(top) },
            new GradientStop { Offset = 1, Color = Rgb(bottom) }
        }
    };

    static readonly FontFamily Typeface = new("Segoe UI");
    static readonly Brush White = Solid(0xFFFFFF), PaperEdge = Solid(0x91A2B8), Ink = Solid(0x97ABC0),
        Ivory = Wash(0xFFFFFF, 0xE4EBF4), FoldShade = Wash(0xC7D6E7, 0x9AADCA),
        FolderEdge = Solid(0xD99322), Amber = Wash(0xFFCE56, 0xDA8C16),
        Cream = Wash(0xFFF7DD, 0xFFE09C), Honey = Wash(0xFFE287, 0xFFB528),
        Blue = Wash(0x3885E1, 0x1761BA), Indigo = Wash(0x4A73C5, 0x345399),
        Crimson = Wash(0xEA534A, 0xBF272F), Green = Wash(0x249C6D, 0x10784B),
        Orange = Wash(0xEA733D, 0xC24722), Ochre = Wash(0xD89826, 0xAF6A12),
        Slate = Wash(0x778A9F, 0x4D627C), Purple = Wash(0x9161D9, 0x7042B4),
        Teal = Wash(0x20A9A2, 0x087D80), Rose = Wash(0xDE6092, 0xBA2963),
        Circuit = Wash(0x248A75, 0x075D53), Schematic = Wash(0xC69224, 0x906410);

    static LineSegment L(double x, double y) => new() { Point = new Point(x, y) };
    static QuadraticBezierSegment Q(double cx, double cy, double x, double y) =>
        new() { Point1 = new Point(cx, cy), Point2 = new Point(x, y) };

    static PathFigure Figure(double x, double y, params PathSegment[] parts)
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(x, y), IsClosed = true, IsFilled = true,
            Segments = new PathSegmentCollection()
        };
        foreach (var part in parts) figure.Segments.Add(part);
        return figure;
    }

    static Geometry Shape(params PathFigure[] parts)
    {
        var figures = new PathFigureCollection();
        foreach (var part in parts) figures.Add(part);
        return new PathGeometry { Figures = figures };
    }

    static PathFigure Bar(double x, double y, double w, double h) =>
        Figure(x, y, L(x + w, y), L(x + w, y + h), L(x, y + h));

    // Inked edges keep the paper readable on white, the bright face on charcoal.
    static readonly Func<Geometry> Paper = () => Shape(Figure(4.5, 0.6, L(10.8, 0.6), L(15.5, 5.3),
        L(15.5, 15.9), Q(15.5, 17.5, 14, 17.5), L(4.5, 17.5), Q(3, 17.5, 3, 16),
        L(3, 2.1), Q(3, 0.6, 4.5, 0.6)));
    static readonly Func<Geometry> Fold = () => Shape(Figure(10.5, 0.9, L(15.2, 5.6),
        L(12, 5.6), Q(10.5, 5.6, 10.5, 4.1)));
    static readonly Func<Geometry> Rule = () => Shape(Bar(5, 5.2, 4, 1));
    static readonly Func<Geometry> Lines = () => Shape(Bar(5, 8, 8, 1), Bar(5, 10.6, 8, 1), Bar(5, 13.2, 5, 1));

    static readonly Func<Geometry> Back = () => Shape(Figure(0.5, 3.8, Q(0.5, 2, 2.2, 2), L(6.2, 2),
        Q(6.9, 2, 7.4, 2.5), L(8.9, 4), L(15.8, 4), Q(17.5, 4, 17.5, 5.7),
        L(17.5, 14.2), Q(17.5, 16, 15.7, 16), L(2.2, 16), Q(0.5, 16, 0.5, 14.2)));
    static readonly Func<Geometry> Insert = () => Shape(Figure(1.8, 5.8, Q(1.8, 5, 2.6, 5), L(15.4, 5),
        Q(16.2, 5, 16.2, 5.8), L(16.2, 10), L(1.8, 10)));
    static readonly Func<Geometry> Flap = () => Shape(Figure(0.3, 8, Q(0.3, 6.8, 1.6, 6.8), L(7, 6.8),
        L(8.1, 5.8), Q(8.5, 5.5, 9.2, 5.5), L(16.4, 5.5), Q(17.7, 5.5, 17.7, 6.8),
        L(17.7, 14.2), Q(17.7, 16, 15.8, 16), L(2.2, 16), Q(0.3, 16, 0.3, 14.2)));

    static readonly Func<Geometry> Play = () => Shape(Figure(6.4, 9.4, L(11, 12), L(6.4, 14.6)));
    static readonly Func<Geometry> Window = () => Shape(Bar(5, 9.5, 2.7, 2.2), Bar(8.3, 9.5, 2.7, 2.2),
        Bar(5, 12.3, 2.7, 2.2), Bar(8.3, 12.3, 2.7, 2.2));
    static readonly Func<Geometry> Landscape = () => Shape(Figure(2.2, 14.3, L(6.2, 10.2), L(9.2, 13.2),
        L(11.2, 11.3), L(14, 14.3)), Figure(9.7, 9.2, Q(11.6, 10.2, 9.7, 11.2),
        Q(7.8, 10.2, 9.7, 9.2)));
    static readonly Func<Geometry> Note = () => Shape(Figure(7.4, 9.6, L(11.4, 9), L(11.4, 10.4),
        L(8.6, 10.9), L(8.6, 13.5), Q(8.6, 15.4, 6.2, 14.9), Q(4.6, 14.4, 5.6, 13.1),
        Q(6.2, 12.4, 7.4, 12.6)));
    static readonly Func<Geometry> Brackets = () => Shape(Figure(6.4, 9.4, L(7.2, 10.3), L(5.2, 12),
        L(7.2, 13.7), L(6.4, 14.6), L(3.2, 12)), Figure(9.6, 9.4, L(8.8, 10.3),
        L(10.8, 12), L(8.8, 13.7), L(9.6, 14.6), L(12.8, 12)));
}

