using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace FluentFind;

public sealed partial class SettingsPanel : UserControl
{
    readonly Dictionary<string, CheckBox> _locations = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Button> _themes = [], _swatches = [], _density = [];
    readonly List<(Border Slot, string Name, bool Folder)> _examples = [];
    Palette _palette = null!;
    ContentDialog _dialog = null!;
    Action<Appearance> _preview = null!;
    string[] _drives = [];
    bool _refreshing;
    internal bool IndexEdited { get; private set; }

    internal Appearance Draft { get; private set; } = new();
    internal bool EnableFast => Fast.IsChecked == true;
    internal bool EnableShortcut => Shortcut.IsChecked == true;
    internal string[] SelectedRoots()
    {
        var roots = _locations.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
        roots = roots.Where(s => !roots.Any(p => p.Length < s.Length &&
            s.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToArray();
        return !EnableFast && roots.SequenceEqual(_drives, StringComparer.OrdinalIgnoreCase) ? [] : roots;
    }

    public SettingsPanel() => InitializeComponent();

    internal void Configure(ContentDialog dialog, Preferences prefs, Appearance initial, Palette palette,
        Action<Appearance> preview, string[] drives, Func<Task<string?>> pick, bool index)
    {
        _dialog = dialog;
        _palette = palette;
        _preview = preview;
        _drives = drives;
        TabLine.Background = palette.Accent;
        BuildChoices();
        IconPicker.ItemsSource = Appearance.Icons.Select(x => x.Name).ToArray();
        IconPicker.SelectionChanged += (_,_) =>
        {
            if (!_refreshing && IconPicker.SelectedIndex is int i && i >= 0)
                Change(Draft with { IconStyle = Appearance.Icons[i].Id });
        };
        Highlight.Click += (_,_) => Change(Draft with { Highlight = Highlight.IsChecked == true });
        Stripe.Click += (_,_) => Change(Draft with { Stripe = Stripe.IsChecked == true });
        CategoryIcons.Click += (_,_) => Change(Draft with { CategoryIcons = CategoryIcons.IsChecked == true });
        Fast.IsChecked = prefs.Ntfs;
        Shortcut.IsChecked = prefs.Shortcut;
        Shortcut.IsEnabled = !prefs.Temporary;
        Fast.Click += (_,_) => { IndexEdited = true; ExplainMode(); };
        ExplainMode();
        foreach (var drive in drives)
            AddLocation(drive, prefs.Roots.Length == 0 || prefs.Roots.Contains(drive, StringComparer.OrdinalIgnoreCase));
        foreach (var root in prefs.Roots) AddLocation(root, true);
        AddFolder.Click += async (_,_) =>
        {
            try
            {
                AddFolder.IsEnabled = false;
                if (await pick() is string path) { IndexEdited = true; AddLocation(path, true); }
            }
            catch (Exception ex) { App.Log(ex); ShowError("无法打开文件夹选择器。"); }
            finally { AddFolder.IsEnabled = true; }
        };
        Change(initial, preview: false);
        SwitchTab(index);
    }

    void ExplainMode()
    {
        ErrorMessage.Visibility = Visibility.Collapsed;
        ModeNote.Text = EnableFast ?
            "仅支持完整 NTFS 卷。启动或重建时需要管理员授权，索引可能包含受限目录的文件名。无 USN 日志的卷将使用目录监控。" :
            "扫描当前账户可访问的目录。若只想索引某个文件夹，请取消勾选它所在的整盘。";
    }

    void AddLocation(string path, bool check)
    {
        ErrorMessage.Visibility = Visibility.Collapsed;
        if (_locations.TryGetValue(path, out var old)) { old.IsChecked = true; return; }
        var box = new CheckBox { IsChecked = check, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.Click += (_,_) => { IndexEdited = true; ErrorMessage.Visibility = Visibility.Collapsed; };
        AutomationProperties.SetName(box, path);
        _locations.Add(path, box);
        if (!_drives.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            box.Content = new TextBlock { Text = path, MaxWidth = 385, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(box, path);
            Folders.Children.Add(box);
            return;
        }
        box.Content = path;
        int number = Drives.Children.Count;
        if (number % 4 == 0) Drives.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tile = new Border { CornerRadius = new(6), Padding = new(10,3,2,3), Child = box,
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"] };
        Grid.SetColumn(tile, number % 4);
        Grid.SetRow(tile, number / 4);
        Drives.Children.Add(tile);
    }

    void ShowError(string message)
    {
        SwitchTab(true);
        ErrorMessage.Text = message;
        ErrorMessage.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() => ErrorMessage.StartBringIntoView());
    }

    internal bool ValidIndex()
    {
        var roots = _locations.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
        static bool IsNtfs(string drive)
        {
            try { return new DriveInfo(drive).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
        if (roots.Length == 0) ShowError("请至少选择一个索引位置。");
        else if (EnableFast && roots.Any(path => !_drives.Contains(path, StringComparer.OrdinalIgnoreCase) || !IsNtfs(path)))
            ShowError("请只选 NTFS 盘符，或关闭快速索引。");
        else return true;
        return false;
    }

    static Button Choice(string label, object content, Action select)
    {
        var b = new Button
        {
            Content = content, Padding = new(0), CornerRadius = new(7),
            BorderThickness = new(1), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, MinHeight = 0,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(b, label);
        b.Click += (_,_) => select();
        return b;
    }

    // Small vector previews deliberately use the same accent as the live
    // search view. The split thumbnail denotes the system-controlled theme.
    Grid ThemePreview(string id, string label)
    {
        var grid = new Grid { Padding = new(5), RowSpacing = 4 };
        grid.RowDefinitions.Add(new() { Height = new GridLength(61) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var window = new Grid { CornerRadius = new(4) };
        Brush Fill(uint light, uint dark)
        {
            if (id != "Default") return new SolidColorBrush(Palette.Rgb(id == "Dark" ? dark : light));
            return new LinearGradientBrush { StartPoint = new Point(0,0), EndPoint = new Point(1,0),
                GradientStops = { new GradientStop { Offset = .5, Color = Palette.Rgb(light) },
                                  new GradientStop { Offset = .5, Color = Palette.Rgb(dark) } } };
        }
        window.Background = Fill(0xE7EDF5,0x20242D);
        var surface = new Grid { Margin = new(9,8,9,-4), CornerRadius = new(4),
            Background = Fill(0xFFFFFF,0x353B48) };
        var search = new Border { Margin = new(6,6,6,0), VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new(2), Height = 12, Background = Fill(0xEDF2F8,0x454D5E),
            Child = new FontIcon { Glyph = "\uE721", FontSize = 8, Margin = new(4,0,0,0),
                HorizontalAlignment = HorizontalAlignment.Left, Foreground = _palette.Accent } };
        surface.Children.Add(search);
        for (int n = 0; n < 3; n++)
        {
            var line = new Grid { Height = 5, VerticalAlignment = VerticalAlignment.Top, Margin = new(7,23+n*10,7,0) };
            line.Children.Add(new Border { Width = 6, CornerRadius = new(1), HorizontalAlignment = HorizontalAlignment.Left,
                Background = n == 0 ? _palette.Accent : Fill(0xBDCADB,0x8592A7) });
            line.Children.Add(new Border { Height = 3, Margin = new(11,0,n == 1 ? 30 : n == 2 ? 19 : 6,0),
                CornerRadius = new(1.5), Background = n == 0 ? _palette.Accent : Fill(0xD5DFEB,0x657189) });
            surface.Children.Add(line);
        }
        window.Children.Add(surface);
        grid.Children.Add(window);
        var caption = new TextBlock { Text = label, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetRow(caption,1);
        grid.Children.Add(caption);
        return grid;
    }

    void BuildChoices()
    {
        foreach (var (id, name) in Appearance.Themes)
        {
            var b = Choice(name, ThemePreview(id,name), () => Change(Draft with { Theme = id }));
            Grid.SetColumn(b, Themes.Children.Count);
            Themes.Children.Add(b);
            _themes.Add(id,b);
        }
        foreach (var (id, name, _, _) in Palette.Choices)
        {
            var dot = new Border { CornerRadius = new(13), Width = 26, Height = 26,
                Child = new FontIcon { Glyph = "\uE73E", FontSize = 13 } };
            var b = Choice(name, dot, () => Change(Draft with { Accent = id }));
            b.Width = b.Height = 36;
            b.CornerRadius = new(18);
            b.HorizontalAlignment = HorizontalAlignment.Center;
            ToolTipService.SetToolTip(b, name);
            Grid.SetColumn(b, Swatches.Children.Count);
            Swatches.Children.Add(b);
            _swatches.Add(id,b);
        }
        foreach (var (id, name) in Appearance.Densities)
        {
            var b = Choice(name, name, () => Change(Draft with { Density = id }));
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.Width = 62;
            b.Height = 32;
            b.FontSize = 13;
            DensityChoices.Children.Add(b);
            _density.Add(id,b);
        }
        foreach (var (name, folder) in new[] { ("文件夹",true), ("设计.PcbDoc",false), ("原理图.SchDoc",false), ("说明.pdf",false) })
        {
            var slot = new Border();
            ToolTipService.SetToolTip(slot, name);
            _examples.Add((slot,name,folder));
            IconSample.Children.Add(slot);
        }
    }

    internal void CancelIconRequests()
    {
        foreach (var example in _examples) ShellIcons.Cancel(example.Slot);
    }

    void Change(Appearance value, bool preview = true)
    {
        if (preview && value == Draft) return;
        Draft = value;
        if (preview) _preview(value);
        _refreshing = true;
        try
        {
            IconPicker.SelectedIndex = Array.FindIndex(Appearance.Icons, t => t.Id == value.IconStyle);
            Highlight.IsChecked = value.Highlight;
            Stripe.IsChecked = value.Stripe;
            CategoryIcons.IsChecked = value.CategoryIcons;
            HeightHint.Text = $"{value.RowHeight} px";
            IconSample.Visibility = value.IconStyle == "None" ? Visibility.Collapsed : Visibility.Visible;
            foreach (var (slot, name, folder) in _examples)
            {
                slot.Width = slot.Height = value.IconSize;
                ShellIcons.Set(slot, name, folder, value.IconStyle);
            }
            if (!preview) RefreshPalette();
        }
        finally { _refreshing = false; }
    }

    internal void RefreshPalette()
    {
        bool dark = _dialog.RequestedTheme == ElementTheme.Dark;
        void Mark(Button button, bool active)
        {
            button.BorderBrush = active ? _palette.Accent : _palette.Hover;
            button.Background = active ? _palette.Selection : _palette.Clear;
            button.Foreground = active ? _palette.Accent : _palette.Ink;
            AutomationProperties.SetItemStatus(button, active ? "已选择" : "");
        }
        foreach (var (id, b) in _themes) Mark(b, Draft.Theme == id);
        foreach (var (id, b) in _density) Mark(b, Draft.Density == id);
        foreach (var (id, b) in _swatches)
        {
            bool active = Draft.Accent == id;
            Mark(b, active);
            if (!active) b.BorderBrush = _palette.Clear;
            var dot = (Border)b.Content;
            dot.Background = new SolidColorBrush(_palette.AccentFor(id,dark));
            var glyph = (FontIcon)dot.Child;
            glyph.Foreground = new SolidColorBrush(dark ? Colors.Black : Colors.White);
            glyph.Glyph = active ? "\uE73E" : id == "System" ? "\uE770" : "";
        }
        AccentName.Text = Palette.Choices.First(t => Draft.Accent == t.Id).Name;
    }

    void ShowLook(object sender, RoutedEventArgs e) => SwitchTab(false);
    void ShowIndex(object sender, RoutedEventArgs e) => SwitchTab(true);
    void Restore(object sender, RoutedEventArgs e) => Change(new Appearance());
    void SwitchTab(bool index)
    {
        Look.Visibility = RestoreButton.Visibility = index ? Visibility.Collapsed : Visibility.Visible;
        IndexOptions.Visibility = index ? Visibility.Visible : Visibility.Collapsed;
        _dialog.SecondaryButtonText = index ? "重建索引" : "";
        Grid.SetColumn(TabLine, index ? 1 : 0);
        LookTab.Foreground = index ? _palette.Ink : _palette.Accent;
        IndexTab.Foreground = index ? _palette.Accent : _palette.Ink;
        AutomationProperties.SetItemStatus(LookTab, index ? "" : "已选择");
        AutomationProperties.SetItemStatus(IndexTab, index ? "已选择" : "");
        Body.ChangeView(null,0,null,true);
    }
}
