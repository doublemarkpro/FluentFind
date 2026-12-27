using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentFind;

public sealed partial class SettingsPanel : UserControl
{
    readonly Dictionary<string, CheckBox> _locations = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Button> _themes = [], _schemes = [], _swatches = [], _density = [];
    readonly List<Button> _contrasts = [];
    (bool Dark, bool HighContrast)? _previewMode;
    readonly List<(Border Slot, string Name, bool Folder)> _examples = [];
    Palette _palette = null!;
    ContentDialog _dialog = null!;
    Action<Appearance> _preview = null!;
    string[] _drives = [];
    bool _refreshing;
    internal bool IndexEdited { get; private set; }

    internal Appearance Draft { get; private set; } = new();
    internal bool EnableFast => Fast.IsChecked == true;
    internal string[] SelectedRoots()
    {
        var roots = _locations.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
        roots = roots.Where(s => !roots.Any(p => p.Length < s.Length &&
            s.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToArray();
        return !EnableFast && roots.SequenceEqual(_drives, StringComparer.OrdinalIgnoreCase) ? [] : roots;
    }

    public SettingsPanel()
    {
        InitializeComponent();
        SetTabHeader(LookTab, "\uE790", "个性化");
        SetTabHeader(IndexTab, "\uEDA2", "索引");
        SetTabHeader(KeysTab, "\uE765", "快捷键");
        SetTabHeader(UpdatesTab, "\uE72C", "更新");
    }

    static void SetTabHeader(Button button, string glyph, string label)
    {
        // A shared icon slot keeps the text aligned regardless of glyph metrics.
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 14, Width = 16, Height = 16,
                    VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = label, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center }
            }
        };
        AutomationProperties.SetName(button, label);
    }

    internal void Configure(ContentDialog dialog, Preferences prefs, Appearance initial, Palette palette,
        Action<Appearance> preview, string[] drives, Func<Task<string?>> pick, bool index, SearchShortcut shortcut)
    {
        _dialog = dialog;
        _palette = palette;
        _preview = preview;
        _drives = drives;
        TabLine.Background = palette.Accent;
        StripePreview.Background = palette.Paper;
        StripeBand.Background = palette.Stripe;
        BuildChoices();
        IconPicker.ItemsSource = Appearance.Icons.Select(x => x.Name).ToArray();
        IconPicker.SelectionChanged += (_,_) =>
        {
            if (!_refreshing && IconPicker.SelectedIndex is int i && i >= 0)
                Change(Draft with { IconStyle = Appearance.Icons[i].Id });
        };
        Highlight.Click += (_,_) => Change(Draft with { Highlight = Highlight.IsChecked == true });
        CategoryIcons.Click += (_,_) => Change(Draft with { CategoryIcons = CategoryIcons.IsChecked == true });
        Fast.IsChecked = prefs.Ntfs;
        ConfigureKeys(prefs, shortcut);
        ConfigureUpdates(prefs.Temporary);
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
        SwitchTab(index ? Tab.Index : Tab.Look);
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
        SwitchTab(Tab.Index);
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

    static Button Segment(string name, object content, double width, Action select)
    {
        var button = Choice(name, content, select);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Width = width;
        button.Height = 32;
        button.FontSize = 13;
        return button;
    }

    // Rebuild the small preview only when the display mode changes. Each
    // tile shows the scheme's own default accent and alternating row colors.
    Grid ThemePreview(ThemeScheme scheme, bool dark)
    {
        var colors = scheme.For(dark);
        var accent = _palette.AccentFor(scheme.Accent, dark);
        var highlight = new SolidColorBrush(accent);
        var ink = new SolidColorBrush(Palette.Tint(Palette.Rgb(colors.Text), 95));
        var grid = new Grid { Padding = new(4), RowSpacing = 3 };
        grid.RowDefinitions.Add(new() { Height = new GridLength(43) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var frame = new Grid { CornerRadius = new(4), Padding = new(6,5,6,0),
            Background = new SolidColorBrush(Palette.Mix(Palette.Rgb(colors.Frame), accent, .23)) };
        var window = new Grid { CornerRadius = new(3,3,0,0), Background = new SolidColorBrush(Palette.Rgb(colors.Paper)) };
        var search = new Border { Height = 11, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Palette.Rgb(colors.Input)), BorderThickness = new(0,0,0,1),
            BorderBrush = highlight, Child = new FontIcon { Glyph = "\uE721", FontSize = 7,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new(4,0,0,0), Foreground = highlight } };
        window.Children.Add(search);
        for (int n = 0; n < 3; n++)
        {
            var row = new Grid { Height = 9, Margin = new(0, 11 + n * 9, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            if (n == 1) row.Background = new SolidColorBrush(Palette.Alternate(colors, scheme.RowContrast));
            row.Children.Add(new Border { Width = 5, Height = 5, Margin = new(5,0,0,0),
                HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new(1), Background = highlight });
            row.Children.Add(new Border { Height = 2, Margin = new(14,0,n == 1 ? 32 : n == 2 ? 18 : 10,0),
                CornerRadius = new(1), Background = n == 0 ? highlight : ink });
            window.Children.Add(row);
        }
        frame.Children.Add(window);
        grid.Children.Add(frame);
        var caption = new TextBlock { Text = scheme.Name, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetRow(caption,1);
        grid.Children.Add(caption);
        return grid;
    }

    void BuildChoices()
    {
        foreach (var (id, name) in Appearance.Themes)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var glyph = id switch { "Light" => "\uE706", "Dark" => "\uE708", _ => "\uE7F4" };
            line.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var b = Segment(name, line, id == "Default" ? 104 : 80, () => Change(Draft with { Theme = id }));
            Themes.Children.Add(b);
            _themes.Add(id,b);
        }
        foreach (var scheme in ThemeScheme.All)
        {
            var accentName = Palette.Choices.First(c => c.Id == scheme.Accent).Name;
            string info = $"{scheme.Name} · {accentName} · 交替行{Appearance.Contrasts[scheme.RowContrast]}";
            var b = Choice(info, scheme.Name, () => Change(Draft.WithScheme(scheme.Id)));
            ToolTipService.SetToolTip(b, info);
            Grid.SetRow(b, Schemes.Children.Count / 4);
            Grid.SetColumn(b, Schemes.Children.Count % 4);
            Schemes.Children.Add(b);
            _schemes.Add(scheme.Id, b);
        }
        foreach (var level in Enumerable.Range(0, Appearance.Contrasts.Length))
        {
            string name = Appearance.Contrasts[level];
            var b = Segment("交替行对比度" + name, name, 64, () => Change(Draft with { RowContrast = level }));
            ContrastChoices.Children.Add(b);
            _contrasts.Add(b);
        }
        foreach (var (id, name, _, _) in Palette.Choices)
        {
            var dot = new Border { CornerRadius = new(12), Width = 24, Height = 24,
                Child = new FontIcon { Glyph = "\uE73E", FontSize = 13 } };
            var b = Choice(name, dot, () => Change(Draft with { Accent = id }));
            b.Width = b.Height = 34;
            b.CornerRadius = new(17);
            b.HorizontalAlignment = HorizontalAlignment.Center;
            ToolTipService.SetToolTip(b, name);
            Grid.SetColumn(b, Swatches.Children.Count);
            Swatches.Children.Add(b);
            _swatches.Add(id,b);
        }
        foreach (var (id, name) in Appearance.Densities)
        {
            var b = Segment(name, name, 64, () => Change(Draft with { Density = id }));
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
        var mode = (dark, _palette.HighContrast);
        foreach (var scheme in ThemeScheme.All)
        {
            var b = _schemes[scheme.Id];
            if (_previewMode != mode) b.Content = ThemePreview(scheme, dark);
            Mark(b, Draft.Scheme == scheme.Id);
        }
        _previewMode = mode;
        bool custom = Draft != Draft.WithScheme(Draft.Scheme);
        AccentName.Text = Palette.Choices.First(t => t.Id == Draft.Accent).Name;
        ResetColors.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        SchemeHint.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < _contrasts.Count; i++) Mark(_contrasts[i], i == Draft.RowContrast);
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
    }

    enum Tab { Look, Index, Keys, Updates }
    void ShowUpdates(object sender, RoutedEventArgs e) => SwitchTab(Tab.Updates);
    void ShowLook(object sender, RoutedEventArgs e) => SwitchTab(Tab.Look);
    void ShowIndex(object sender, RoutedEventArgs e) => SwitchTab(Tab.Index);
    void ShowKeys(object sender, RoutedEventArgs e) => SwitchTab(Tab.Keys);
    void Restore(object sender, RoutedEventArgs e)
    {
        if (KeysOptions.Visibility == Visibility.Visible) ResetKeys();
        else Change(new Appearance());
    }
    void RestoreScheme(object sender, RoutedEventArgs e) => Change(Draft.WithScheme(Draft.Scheme));
    void SwitchTab(Tab tab)
    {
        if (_editing != null) EndEdit();
        void Select(Button button, StackPanel body, Tab target)
        {
            bool active = tab == target;
            body.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            var header = (StackPanel)button.Content;
            var color = active ? _palette.Accent : _palette.Ink;
            ((FontIcon)header.Children[0]).Foreground = ((TextBlock)header.Children[1]).Foreground = color;
            AutomationProperties.SetItemStatus(button, active ? "已选择" : "");
        }
        Select(LookTab, Look, Tab.Look);
        Select(IndexTab, IndexOptions, Tab.Index);
        Select(KeysTab, KeysOptions, Tab.Keys);
        Select(UpdatesTab, UpdateOptions, Tab.Updates);
        RefreshInstallButton();
        RestoreButton.Visibility = tab is Tab.Index or Tab.Updates ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(RestoreButton, tab == Tab.Keys ? "恢复默认快捷键并关闭全局唤起" : "仅还原个性化选项");
        _dialog.SecondaryButtonText = tab == Tab.Index ? "重建索引" : "";
        Grid.SetColumn(TabLine, (int)tab);
        if (tab == Tab.Keys) CheckWake();
        Body.ChangeView(null,0,null,true);
    }
}
