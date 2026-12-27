#requires -Version 7.7
# pwsh -NoProfile -File scripts\verify_columns.ps1
# Compile the column model, actual Item formatting and relevant preference
# fields in memory. No engine, WinUI, registry or on-disk settings access.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$columns = Get-Content -LiteralPath "$PSScriptRoot\..\app\ResultColumns.cs" -Raw -Encoding utf8
$engine = Get-Content -LiteralPath "$PSScriptRoot\..\app\EngineClient.cs" -Raw -Encoding utf8
$item = [regex]::Match($engine, '(?ms)^internal sealed record Item\(.*?^}\r?$').Value
$fields = [regex]::Matches($engine, '(?m)^ +public (double Ratio|JsonElement\? Columns|bool MatchCase) \{.*$')
if (!$item -or $fields.Count -ne 3) { throw 'Expected Item and column preference properties in EngineClient.cs' }
$prelude = @'
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
'@
$test = @'
public static class ColumnVerification
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static ResultColumn Column(string id) => ResultColumn.All.Single(c => c.Id == id);
    static string Order(ColumnLayout layout) => string.Join(",", layout.Visible.Select(c => c.Id));
    static ColumnLayout Load(string json) => ColumnLayout.Load(new Preferences { Columns = JsonSerializer.Deserialize<JsonElement>(json) });

    static void Settings()
    {
        const string defaults = "name,path,size,modified";
        Check(Order(ColumnLayout.Default) == defaults, "Default order");
        foreach (var json in new[] {
            "null", "[]", "42", "{}", """{"Visible":[]}""", """{"Visible":[null,"unknown"]}""",
            """{"Visible":"name"}""", """{"Visible":[false]}""", """{"Widths":{"name":"bad"}}"""
        })
            Check(Order(Load(json)) == defaults, "Malformed column preferences: " + json);

        var sanitized = Load("""{"Visible":["size","?","path",null,"size","name"],"Widths":{"name":2049,"path":-1,"size":99,"?":150}}""");
        Check(Order(sanitized) == "size,path,name" && sanitized.Measure(0).SequenceEqual(new double[]{99,95,105}),
            "Unknown IDs, duplicates or width bounds");
        var fractional = Load("""{"Visible":["name","size","path"],"Widths":{"size":120.4}}""");
        Check(fractional.Measure(1000).SequenceEqual(new double[]{378,120,502}), "Fractional saved width");
        foreach (double invalid in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity })
            Check(fractional.Measure(invalid).SequenceEqual(fractional.Measure(0)), "Non-finite available width");
        foreach (double ratio in new[] { 0.2, 0.43, 0.62, 0.78, 0.19, 0.79, double.NaN, double.PositiveInfinity })
        {
            var old = ColumnLayout.Load(new Preferences { Ratio = ratio });
            double name = ratio is >= 0.2 and <= 0.78 ? Math.Round(1000 * ratio) : 430;
            Check(Order(old) == defaults && old.Measure(1262.75).SequenceEqual(new[] { name, 1000 - name, 104, 158 }),
                "Legacy name/path ratio " + ratio);
        }

        var saved = new Preferences { Ratio = 0.62, MatchCase = true };
        ColumnLayout.Load(saved).Resize(Column("size"), 166).Store(saved);
        var before = JsonSerializer.Serialize(saved);
        var original = ColumnLayout.Load(saved);
        var preview = original.Toggle(Column("name")).Toggle(Column("extension")).Move(3, 0)
            .Resize(Column("extension"), 121.7).Resize(Column("path"), 8000).Resize(Column("modified"), 0);
        Check(Order(preview) == "extension,path,size,modified" &&
            preview.Measure(0).SequenceEqual(new double[]{122,2048,166,98}), "Reorder, toggle, resize or clamp");
        Check(Order(preview.Move(0, 3)) == "path,size,modified,extension" && Order(preview.Move(-1, 2).Move(2, 4)) == Order(preview),
            "Invalid or reverse move");
        Check(preview.Resize(Column("path"), double.NaN).Measure(0)[1] == Column("path").Minimum, "Reset width");

        // Cancel is implemented by discarding the preview. Neither the live
        // snapshot nor serialized preferences should have changed.
        Check(Order(original) == defaults && original.Measure(1324)[0] == 620 &&
            JsonSerializer.Serialize(saved) == before && ColumnLayout.Default.Measure(0)[2] == 104, "Preview leaked");
        preview.Toggle(Column("size")).Store(saved);
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(saved))!;
        var reopened = ColumnLayout.Load(restored).Toggle(Column("size"));
        Check(Order(reopened) == "extension,path,modified,size" && reopened.Measure(0).SequenceEqual(new double[]{122,2048,98,166})
            && restored.MatchCase && restored.Ratio == 0.62, "Hidden width, order or unrelated setting lost");
        var single = Load("""{"Visible":["attributes"]}""");
        Check(Order(single.Toggle(Column("attributes"))) == "attributes", "Removed the final column");
    }

    static void Text()
    {
        var file = new Item("电路.rev2.PcbDoc", @"C:\项目 A", 1536, 1700000000, false);
        var date = DateTimeOffset.FromUnixTimeSeconds(file.Modified).ToLocalTime().ToString("yyyy/MM/dd  HH:mm");
        Check(Column("name").Format(file) == file.Name && Column("path").Format(file) == file.Dir &&
            Column("fullpath").Format(file) == @"C:\项目 A\电路.rev2.PcbDoc" && Column("modified").Format(file) == date &&
            Column("extension").Format(file) == "PcbDoc" && Column("stem").Format(file) == "电路.rev2" &&
            Column("type").Format(file) == "PCBDOC 文件", "File text");
        foreach (var name in new[] { "README", ".gitignore", "trailing." })
        {
            var plain = file with { Name = name };
            Check(Column("extension").Format(plain) == "" && Column("type").Format(plain) == "文件" &&
                Column("stem").Format(plain) == name, name);
        }
        var folder = file with { Name = "目录.v2", Folder = true, Modified = 0 };
        Check(Column("type").Format(folder) == "文件夹" && Column("stem").Format(folder) == folder.Name &&
            new[] { "extension","size","bytes","modified" }.All(id => Column(id).Format(folder) == ""), "Directory text");
        foreach (var (size, label) in new (long, string)[] {
            (0,"0 B"), (1023,$"{1023:N0} B"), (1024,"1 KB"), (1536,$"{1.5:0.#} KB"), (1L<<20,"1 MB"),
            (1L<<30,"1 GB"), (1L<<40,"1 TB"), (1L<<50,"1 PB")
        })
        {
            var sample = file with { Size = size };
            Check(Column("size").Format(sample) == label && Column("bytes").Format(sample) == size.ToString("N0"),
                "Byte count " + size);
        }
        foreach (var column in ResultColumn.All)
        {
            Check(column.Numeric == (column.Id is "bytes" or "size"), "Numeric column " + column.Id);
            Check(column.Detail == (column.Id is "created" or "accessed" or "attributes") &&
                (!column.Detail || column.Format(file) == ""), "Deferred metadata " + column.Id);
        }
    }

    static void Layouts()
    {
        var columns = ResultColumn.All;
        Check(columns.Length == 12 && columns.Select(c => c.Id).Distinct().Count() == 12, "Expected 12 distinct columns");
        // Enumerate every nonempty selection, including details-only layouts.
        for (int mask = 1; mask < 1 << columns.Length; mask++)
        {
            var chosen = columns.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            var layout = ColumnLayout.Load(new Preferences {
                Columns = JsonSerializer.SerializeToElement(new { Visible = chosen.Select(c => c.Id) })
            });
            Check(layout.Visible.SequenceEqual(chosen), "Selection " + mask);
            string fallback = chosen.FirstOrDefault(c => !c.Detail)?.Id ?? "name";
            Check(layout.ResolveSort("missing") == fallback, "Unknown sort column");
            foreach (var c in columns)
                Check(layout.ResolveSort(c.Id) == (!c.Detail && chosen.Contains(c) ? c.Id : fallback), "Sort fallback " + c.Id);
            double required = chosen.Sum(c => c.Flexible ? c.Minimum : c.Preferred);
            foreach (double available in new[] { -1, 0, 1, 80, required - 1, required, 916.75, 1920, 4096 })
            {
                var sizes = layout.Measure(available);
                Check(sizes.Length == chosen.Length && sizes.Select((w, i) => double.IsFinite(w) && w >= chosen[i].Minimum).All(ok => ok)
                    && sizes.Sum() == Math.Max(required, Math.Floor(available)), $"Layout {mask}, width {available}");
            }
        }
        var wide = ColumnLayout.Default;
        foreach (var c in columns)
        {
            if (!wide.Visible.Contains(c)) wide = wide.Toggle(c);
            wide = wide.Resize(c, 2048);
        }
        Check(wide.Measure(240).Sum() == 12 * 2048 && wide.Measure(240).All(w => w == 2048), "Wide scrollable layout");
    }

    public static void Run()
    {
        Settings();
        Text();
        Layouts();
        Console.WriteLine("PASS  Settings, cancel, order, widths, legacy ratio, formatting, sorting and all 4095 column selections.");
    }
}
'@
$preferences = "internal sealed class Preferences {`n$($fields.Value -join "`n")`n}"
Add-Type -TypeDefinition (($prelude, $columns, $item, $preferences, $test) -join "`n")
[FluentFind.ColumnVerification]::Run()
