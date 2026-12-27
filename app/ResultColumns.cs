using System.Text.Json;
namespace FluentFind;

internal sealed record ResultColumn(string Id, string Title, int Preferred, int Minimum, bool Flexible = false)
{
    public static readonly ResultColumn[] All =
    [
        new("name", "名称", 240, 105, true), new("path", "路径", 300, 95, true),
        new("size", "大小", 104, 82), new("modified", "修改日期", 158, 98),
        new("extension", "扩展名", 98, 84), new("type", "类型", 116, 74),
        new("fullpath", "完整路径", 380, 115, true), new("stem", "主文件名", 200, 100, true),
        new("bytes", "大小（字节）", 136, 123), new("created", "创建日期", 158, 98),
        new("accessed", "访问日期", 158, 98), new("attributes", "属性", 100, 68)
    ];
    public bool Detail => Id is "created" or "accessed" or "attributes";
    public bool Numeric => Id is "size" or "bytes";

    public string Format(Item item)
    {
        int dot = (Id is "extension" or "type" or "stem") && !item.Folder ? item.Name.LastIndexOf('.') : -1;
        bool suffix = dot > 0 && dot < item.Name.Length - 1;
        return Id switch
        {
            "name" => item.Name, "path" => item.Dir, "size" => item.DisplaySize, "modified" => item.Date,
            "extension" => suffix ? item.Name[(dot+1)..] : "",
            "type" => item.Folder ? "文件夹" : suffix ? item.Name[(dot+1)..].ToUpperInvariant() + " 文件" : "文件",
            "fullpath" => item.FullPath, "stem" => suffix ? item.Name[..dot] : item.Name,
            "bytes" => item.Folder ? "" : item.Size.ToString("N0"),
            _ => ""
        };
    }
}

// A layout is a snapshot. Previewing a change never mutates saved preferences.
internal sealed class ColumnLayout
{
    sealed record Saved(string[]? Visible, Dictionary<string,double>? Widths);
    public static readonly ColumnLayout Default = new(ResultColumn.All[..4], new(), 0.43);
    public ResultColumn[] Visible { get; }
    readonly Dictionary<string,double> _widths;
    readonly double _ratio;

    ColumnLayout(ResultColumn[] visible, Dictionary<string,double> widths, double ratio)
    {
        Visible = visible;
        _widths = widths;
        _ratio = ratio;
    }

    public static ColumnLayout Load(Preferences p)
    {
        Saved? saved = null;
        try { saved = p.Columns?.Deserialize<Saved>(); }
        catch (JsonException) { }
        var visible = (saved?.Visible ?? []).Distinct()
            .Select(id => Array.Find(ResultColumn.All, c => c.Id == id)).OfType<ResultColumn>().ToArray();
        var widths = new Dictionary<string,double>();
        foreach (var c in ResultColumn.All)
            if (saved?.Widths?.TryGetValue(c.Id, out double w) == true && w >= c.Minimum && w <= 2048)
                widths[c.Id] = Math.Round(w);
        return new(visible.Length == 0 ? Default.Visible : visible, widths,
            p.Ratio is >= 0.2 and <= 0.78 ? p.Ratio : 0.43);
    }
    public void Store(Preferences p)
    {
        p.Columns = JsonSerializer.SerializeToElement(new Saved(Visible.Select(c => c.Id).ToArray(), _widths));
        p.Ratio = _ratio;
    }
    public ColumnLayout Toggle(ResultColumn c)
    {
        if (!Visible.Contains(c)) return new([.. Visible, c], _widths, _ratio);
        return Visible.Length == 1 ? this : new(Visible.Where(x => x != c).ToArray(), _widths, _ratio);
    }
    public ColumnLayout Move(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= Visible.Length || to >= Visible.Length) return this;
        var list = Visible.ToList();
        list.RemoveAt(from);
        list.Insert(to, Visible[from]);
        return new(list.ToArray(), _widths, _ratio);
    }
    public ColumnLayout Resize(ResultColumn c, double width)
    {
        var widths = new Dictionary<string,double>(_widths);
        if (double.IsFinite(width)) widths[c.Id] = Math.Clamp(Math.Round(width), c.Minimum, 2048);
        else widths.Remove(c.Id);
        return new(Visible, widths, _ratio);
    }
    public string ResolveSort(string id) => Visible.Any(c => !c.Detail && c.Id == id) ? id :
        Visible.FirstOrDefault(c => !c.Detail)?.Id ?? "name";

    public double[] Measure(double available)
    {
        var result = new double[Visible.Length];
        var weights = new double[Visible.Length];
        double totalWeight = 0, remaining = double.IsFinite(available) ? Math.Floor(Math.Max(0, available)) : 0;
        for (int i = 0; i < Visible.Length; i++)
        {
            var c = Visible[i];
            if (_widths.TryGetValue(c.Id, out double width)) result[i] = width;
            else if (!c.Flexible) result[i] = c.Preferred;
            else
            {
                weights[i] = c.Id switch { "name" => _ratio, "path" => 1 - _ratio, _ => 0.5 };
                totalWeight += weights[i];
            }
            remaining -= result[i];
        }
        // Reserve minimums first so squeezing the window never hides a selected column.
        while (totalWeight > 0.001)
        {
            int clamped = -1;
            for (int i = 0; i < weights.Length; i++)
                if (weights[i] > 0 && remaining * weights[i] / totalWeight < Visible[i].Minimum)
                { clamped = i; break; }
            if (clamped < 0) break;
            remaining -= result[clamped] = Visible[clamped].Minimum;
            totalWeight -= weights[clamped];
            weights[clamped] = 0;
        }
        for (int i = 0; i < Visible.Length; i++)
        {
            if (weights[i] == 0) continue;
            remaining -= result[i] = Math.Round(remaining * weights[i] / totalWeight);
            totalWeight -= weights[i];
        }
        if (remaining > 0) result[^1] += remaining;
        return result;
    }
}
