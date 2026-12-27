using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentFind;

public sealed partial class SettingsPanel : UserControl
{
    readonly Dictionary<string, CheckBox> _locations = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Button> _themes = [], _schemes = [];
    readonly List<Button> _contrasts = [];
    readonly Dictionary<string, (bool Dark, bool HighContrast, string Accent, int Contrast)> _previews = [];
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
        SetTabHeader(ColumnsTab, "\uE8FD", "列表");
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
        ConfigureHeight(SearchHeightSlider, SearchHeightInput, Appearance.MinSearchHeight, Appearance.MaxSearchHeight,
            () => Draft.SearchHeight, px => Draft with { SearchHeight = px });
        ConfigureHeight(CategoryHeightSlider, CategoryHeightInput, Appearance.MinCategoryHeight, Appearance.MaxCategoryHeight,
            () => Draft.CategoryHeight, px => Draft with { CategoryHeight = px });
        ConfigureHeight(HeaderHeightSlider, HeaderHeightInput, Appearance.MinHeaderHeight, Appearance.MaxHeaderHeight,
            () => Draft.HeaderHeight, px => Draft with { HeaderHeight = px });
        ConfigureHeight(RowHeightSlider, RowHeightInput, Appearance.MinRowHeight, Appearance.MaxRowHeight,
            () => Draft.RowHeight, px => Draft with { RowHeight = px });
        IconPicker.ItemsSource = Appearance.Icons.Select(x => x.Name).ToArray();
        IconPicker.SelectionChanged += (_,_) =>
        {
            if (!_refreshing && IconPicker.SelectedIndex is int i && i >= 0)
                Change(Draft with { IconStyle = Appearance.Icons[i].Id });
        };
        Highlight.Click += (_,_) => Change(Draft with { Highlight = Highlight.IsChecked == true });
        SyncIcon.Click += (_,_) => Change(Draft with { SyncAppIcon = SyncIcon.IsChecked == true });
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

    void ConfigureHeight(Slider slider, NumberBox input, int min, int max, Func<int> current, Func<int, Appearance> change)
    {
        slider.Minimum = input.Minimum = min;
        slider.Maximum = input.Maximum = max;
        void SetHeight(double height)
        {
            if (_refreshing || !double.IsFinite(height)) return;
            int pixels = (int)Math.Round(Math.Clamp(height, min, max));
            if (pixels != current()) Change(change(pixels));
            else if (input.Value != pixels) input.Value = pixels;
        }
        slider.ValueChanged += (_, args) => SetHeight(args.NewValue);
        input.ValueChanged += (_, args) => SetHeight(args.NewValue);
        input.LostFocus += (_, _) =>
        {
            if (double.IsNaN(input.Value)) input.Value = current();
        };
    }

    Grid ThemePreview(ThemeScheme scheme, bool dark, int contrast)
    {
        var colors = scheme.For(dark);
        var accent = _palette.AccentFor(scheme.Accent, dark);
        var highlight = new SolidColorBrush(accent);
        var ink = new SolidColorBrush(Palette.Tint(Palette.Rgb(colors.Text), 95));
        var grid = new Grid { Padding = new(4), RowSpacing = 3 };
        grid.RowDefinitions.Add(new() { Height = new GridLength(38) });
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
            var row = new Grid { Height = 7, Margin = new(0, 11 + n * 7, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            if (n == 1) row.Background = new SolidColorBrush(Palette.Alternate(colors, contrast));
            row.Children.Add(new Border { Width = 5, Height = 5, Margin = new(5,0,0,0),
                HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new(1), Background = highlight });
            row.Children.Add(new Border { Height = 2, Margin = new(14,0,n == 1 ? 32 : n == 2 ? 18 : 10,0),
                CornerRadius = new(1), Background = n == 0 ? highlight : ink });
            window.Children.Add(row);
        }
        frame.Children.Add(window);
        grid.Children.Add(frame);
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        caption.Children.Add(new Border { Height = 9, Width = 9, CornerRadius = new(5), Background = highlight, VerticalAlignment = VerticalAlignment.Center });
        caption.Children.Add(new TextBlock { Text = scheme.Name, FontSize = 12 });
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
        void AddScheme(string id, string name, string info, Action choose)
        {
            var b = Choice(name, name, choose);
            ToolTipService.SetToolTip(b, info);
            Grid.SetRow(b, Schemes.Children.Count / Schemes.ColumnDefinitions.Count);
            Grid.SetColumn(b, Schemes.Children.Count % Schemes.ColumnDefinitions.Count);
            Schemes.Children.Add(b);
            _schemes.Add(id, b);
        }
        foreach (var scheme in ThemeScheme.All)
            AddScheme(scheme.Id, scheme.Name, $"{scheme.Name} · 交替行{Appearance.Contrasts[scheme.RowContrast]}",
                () => Change(Draft.WithScheme(scheme.Id)));
        AddScheme("System", "系统色", "跟随 Windows 强调色生成配色", () => Change(Draft.WithScheme("System")));
        AddScheme("Custom", "自定义", "使用选色器或输入 #RRGGBB", () => ShowColorEditor(Draft.CustomColor));
        foreach (var level in Enumerable.Range(0, Appearance.Contrasts.Length))
        {
            string name = Appearance.Contrasts[level];
            var b = Segment("交替行对比度" + name, name, 64, () => Change(Draft with { RowContrast = level }));
            ContrastChoices.Children.Add(b);
            _contrasts.Add(b);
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
        var previous = Draft;
        Draft = value;
        if (preview) _preview(value);
        _refreshing = true;
        try
        {
            SearchHeightSlider.Value = SearchHeightInput.Value = value.SearchHeight;
            CategoryHeightSlider.Value = CategoryHeightInput.Value = value.CategoryHeight;
            HeaderHeightSlider.Value = HeaderHeightInput.Value = value.HeaderHeight;
            RowHeightSlider.Value = RowHeightInput.Value = value.RowHeight;
            if (preview && previous.IconSize == value.IconSize && previous.SameExceptHeights(value)) return;
            IconPicker.SelectedIndex = Array.FindIndex(Appearance.Icons, t => t.Id == value.IconStyle);
            Highlight.IsChecked = value.Highlight;
            SyncIcon.IsChecked = value.SyncAppIcon;
            CategoryIcons.IsChecked = value.CategoryIcons;
            IconSample.Visibility = value.IconStyle == "None" ? Visibility.Collapsed : Visibility.Visible;
            if (!preview || value.IconStyle != previous.IconStyle || value.IconSize != previous.IconSize)
            {
                foreach (var (slot, name, folder) in _examples)
                {
                    slot.Width = slot.Height = value.IconSize;
                    ShellIcons.Set(slot, name, folder, value.IconStyle);
                }
            }
            if (!preview) RefreshPalette();
        }
        finally { _refreshing = false; }
    }

    uint? _iconSeed;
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
        uint system = _palette.Seed("System");
        void Paint(ThemeScheme scheme)
        {
            var b = _schemes[scheme.Id];
            bool active = Draft.Scheme == scheme.Id;
            int contrast = active ? Draft.RowContrast : scheme.RowContrast;
            var mode = (dark, _palette.HighContrast, scheme.Accent, contrast);
            if (!_previews.TryGetValue(scheme.Id, out var last) || mode != last)
            {
                b.Content = ThemePreview(scheme, dark, contrast);
                _previews[scheme.Id] = mode;
            }
            Mark(b, active);
        }
        foreach (var scheme in ThemeScheme.All) Paint(scheme);
        Paint(ThemeScheme.Generate(system) with { Id = "System", Name = "系统色" });
        Paint(ThemeScheme.Generate(_palette.Seed(Draft.CustomColor)));
        uint seed = _palette.Seed(Draft.Accent);
        uint? iconSeed = Draft.SyncAppIcon ? seed : null;
        if (IconSwatch.Source == null || _iconSeed != iconSeed)
        {
            _iconSeed = iconSeed;
            IconSwatch.Source = IconPreview.Draw(36, iconSeed);
            UpdateLogo.Source = IconPreview.Draw(84, iconSeed);
        }
        SeedLabel.Text = $"#{seed:X6}";
        SeedSwatch.Background = new SolidColorBrush(Palette.Rgb(seed));
        AutomationProperties.SetName(EditColor, $"编辑主题色 {SeedLabel.Text}");
        for (int i = 0; i < _contrasts.Count; i++) Mark(_contrasts[i], i == Draft.RowContrast);
    }

    enum Tab { Look, Columns, Index, Keys, Updates }
    void ShowUpdates(object sender, RoutedEventArgs e) => SwitchTab(Tab.Updates);
    void ShowLook(object sender, RoutedEventArgs e) => SwitchTab(Tab.Look);
    void ShowIndex(object sender, RoutedEventArgs e) => SwitchTab(Tab.Index);
    void ShowKeys(object sender, RoutedEventArgs e) => SwitchTab(Tab.Keys);
    void Restore(object sender, RoutedEventArgs e)
    {
        if (ColumnOptions.Visibility == Visibility.Visible) PreviewColumns(ColumnLayout.Default);
        else if (KeysOptions.Visibility == Visibility.Visible) ResetKeys();
        else Change(new Appearance());
    }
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
        Select(ColumnsTab, ColumnOptions, Tab.Columns);
        Select(IndexTab, IndexOptions, Tab.Index);
        Select(KeysTab, KeysOptions, Tab.Keys);
        Select(UpdatesTab, UpdateOptions, Tab.Updates);
        RefreshInstallButton();
        RestoreButton.Visibility = tab is Tab.Index or Tab.Updates ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(RestoreButton, tab == Tab.Columns ? "恢复默认列、顺序和宽度" : tab == Tab.Keys ? "恢复默认快捷键并关闭全局唤起" : "仅还原个性化选项");
        _dialog.SecondaryButtonText = tab == Tab.Index ? "重建索引" : "";
        Grid.SetColumn(TabLine, (int)tab);
        if (tab == Tab.Keys) CheckWake();
        Body.ChangeView(null,0,null,true);
    }
}
