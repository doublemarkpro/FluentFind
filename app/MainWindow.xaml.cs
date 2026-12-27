using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;
using System.Runtime.InteropServices;
namespace FluentFind;

public sealed partial class MainWindow : Window
{
    const int PageSize = 160;
    readonly Preferences _prefs = Preferences.Load();
    readonly SearchShortcut _shortcut;
    readonly TrayIcon _tray;
    ContentDialog? _settingsDialog;
    bool _inTray, _exiting, _pendingInput;
    bool _composing, _imeCandidates;
    int? _backgroundCount;
    ShortcutMap _keys;
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(28) };
    readonly DispatcherTimer _scrollDelay = new() { Interval = TimeSpan.FromMilliseconds(25) };
    readonly DispatcherTimer _resync = new() { Interval = TimeSpan.FromMilliseconds(240) };
    readonly Dictionary<int,Item[]> _pages = [];
    readonly HashSet<int> _fetching = [];
    readonly List<ResultRow> _rows = [];
    EngineClient? _engine;
    int _total, _top, _visible, _selected = -1;
    long _id, _lastQuery;
    string _kind = "all", _sort = "name", _scope = "", _highlight = "";
    bool _desc, _started, _scan = true, _busy, _dirty, _changingScroll, _dialog, _closed, _measure;
    string? _error;
    string? _rebuildNotice;
    string? _shortcutNotice;
    string? _selectedPath;
    string _mode = "目录";
    bool _ntfs;
    int RowHeight => _appearance.RowHeight;
    static readonly (string Kind, string Label, string Glyph)[] Kinds =
    [
        ("all","全部","\uECA5"), ("folder","文件夹","\uE8B7"), ("file","文件","\uE7C3"),
        ("document","文档","\uE8A5"), ("image","图片","\uEB9F"), ("video","视频","\uE714"),
        ("audio","音频","\uE8D6"), ("archive","压缩包","\uF012"), ("code","代码","\uE943")
    ];
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);

    public MainWindow()
    {
        InitializeComponent();
        _keys = ShortcutMap.Load(_prefs);
        _shortcut = new SearchShortcut(WindowNative.GetWindowHandle(this), () => DispatcherQueue.TryEnqueue(ShortcutPressed));
        UpdateShortcutHints();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        var icon = Path.Join(AppContext.BaseDirectory, "Assets","FluentFind.ico");
        // Leave the native notification callback before showing XAML or closing
        // the window, which can otherwise destroy the active subclass chain.
        _tray = new TrayIcon(WindowNative.GetWindowHandle(this), icon,
            () => DispatcherQueue.TryEnqueue(ShowSearch),
            () => DispatcherQueue.TryEnqueue(() => { if (!_closed) { ShowSearch(); OpenSettings(false); } }),
            () => DispatcherQueue.TryEnqueue(ExitFromTray),
            () => DispatcherQueue.TryEnqueue(TrayUnavailable));
        AppWindow.Closing += WindowClosing;
        if (File.Exists(icon))
        {
            AppWindow.SetIcon(icon);
            AppLogo.Source = new BitmapImage(new Uri(Path.Join(AppContext.BaseDirectory,"Assets","Logo.png")));
        }
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(1100*scale), (int)(area.Width*.94));
        int h = Math.Min((int)(738*scale), (int)(area.Height*.9));
        AppWindow.MoveAndResize(new RectInt32(area.X+(area.Width-w)/2,area.Y+(area.Height-h)/2,w,h));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(690*scale);
            presenter.PreferredMinimumHeight = (int)(405*scale);
        }
        var args = Environment.GetCommandLineArgs();
        if (args.Length >= 3 && args[1] == "--root")
        {
            _prefs.Temporary = true;
            _prefs.Ntfs = false;
            _prefs.Roots = [Path.GetFullPath(args[2])];
        }
        ApplyAppearance(Appearance.Load(_prefs));
        Root.ActualThemeChanged += (_,_) => RefreshColors();
        var queue = DispatcherQueue;
        void SystemColorsChanged(Windows.UI.ViewManagement.UISettings sender, object args) => queue.TryEnqueue(RefreshColors);
        _colors.SystemColors.ColorValuesChanged += SystemColorsChanged;
        AppWindow.Changed += (_, change) =>
        {
            if (change.DidSizeChange || change.DidPresenterChange) SizeTitleStrip();
        };
        PinyinSwitch.IsChecked = _prefs.Pinyin;
        PathSwitch.IsChecked = _prefs.MatchPath;
        CaseSwitch.IsChecked = _prefs.MatchCase;
        BuildCategories();
        UpdateHeaders();
        _debounce.Tick += (_,_) => { _debounce.Stop(); Query(false); };
        _scrollDelay.Tick += (_,_) => { _scrollDelay.Stop(); FetchViewport(); };
        _resync.Tick += (_,_) =>
        {
            if (_dirty && !_busy && !_debounce.IsEnabled && !_scrollDelay.IsEnabled && !_dialog &&
                Environment.TickCount64 - _lastQuery > (_ntfs ? 240 : 1300)) Query(true);
        };
        Search.TextCompositionStarted += (_, _) => _composing = true;
        Search.TextCompositionEnded += (_, _) => _composing = _imeCandidates = false;
        Search.CandidateWindowBoundsChanged += (_, e) => _imeCandidates = e.Bounds.Width > 0 && e.Bounds.Height > 0;
        // Tunnel before TextBox consumes Esc. Leave IME and popup input alone.
        Root.PreviewKeyDown += OnKey;
        ResizeName.DragCompleted += (_,_) => SavePreferences();
        Root.Loaded += OnRootLoaded;
        Closed += (_,_) =>
        {
            _closed = true;
            AppWindow.Closing -= WindowClosing;
            _colors.SystemColors.ColorValuesChanged -= SystemColorsChanged;
            _debounce.Stop(); _scrollDelay.Stop(); _resync.Stop();
            _tray.Dispose();
            _shortcut.Dispose();
            _engine?.Dispose();
            _prefs.Save();
        };
    }

    internal void Start(bool login)
    {
        // Don't flash a window at logon. Only stay hidden once the shell has
        // accepted our tray icon. Explorer may still be starting up.
        if (login && _prefs.TrayEnabled && _tray.Ensure(_keys.Global?.ToString()))
        {
            _inTray = true;
            StartServices();
        }
        else Activate();
    }

    void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnRootLoaded;
        SizeTitleStrip();
        Root.XamlRoot.Changed += (_,_) =>
        {
            if (_closed || Root.XamlRoot.RasterizationScale == _scale) return;
            SizeTitleStrip();
            LayoutRows();
        };
        if (!_started) StartServices();
        if (_inTray) return;
        Search.Focus(FocusState.Programmatic);
        _resync.Start();
    }

    void StartServices()
    {
        _started = true;
        var updateMessage = _prefs.Temporary ? null : UpdateStage.OnLoaded();
        Connect();
        if (updateMessage != null) Notify(updateMessage);
        if (!_prefs.Temporary && _shortcut.Apply(_keys.Global) is string warning)
        {
            _shortcutNotice = warning + " 可在设置的“快捷键”页更改或重试。";
            Notify(_shortcutNotice);
        }
        UpdateTray();
    }

    void UpdateTray()
    {
        if (!_prefs.TrayEnabled) _tray.Dispose();
        else if (!_tray.Ensure(_shortcut.Active?.ToString())) TrayUnavailable();
    }

    void TrayUnavailable()
    {
        if (_closed || _exiting || !_prefs.TrayEnabled) return;
        if (_inTray) ShowSearch();
        Notify("无法显示系统托盘图标。若托盘仍不可用，关闭窗口将退出程序。");
    }

    void ExitFromTray()
    {
        if (_closed || _exiting) return;
        _exiting = true;
        _settingsDialog?.Hide();
        Close();
    }

    void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args) => BackgroundSearch(args);

    void BackgroundSearch(AppWindowClosingEventArgs? closing = null)
    {
        if (_closed || _exiting || _tray.EndingSession || !_started) return;
        if (!_prefs.TrayEnabled || !_tray.Ensure(_shortcut.Active?.ToString()))
        {
            // Closing can exit. Esc must always leave a way back to the search.
            if (closing == null && AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.Minimize();
            return;
        }
        if (closing != null) closing.Cancel = true;
        if (_inTray) return;
        _inTray = true;
        _settingsDialog?.Hide();
        _pendingInput = _debounce.IsEnabled;
        _debounce.Stop();
        _scrollDelay.Stop();
        _resync.Stop();
        Busy.IsActive = false;
        AppWindow.Hide();
    }

    SettingsPanel? _settingsPanel;
    void ShortcutPressed()
    {
        if (_closed) return;
        if (!_inTray && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }
            && _settingsPanel is { } panel && _shortcut.Active is { } active && panel.RecordActive(active)) return;
        ShowSearch();
    }
    void UpdateShortcutHints()
    {
        ToolTipService.SetToolTip(HelpButton, $"搜索语法与快捷键 ({_keys[ShortcutAction.Help]})");
        ToolTipService.SetToolTip(SettingsButton, $"设置 ({_keys[ShortcutAction.Settings]})");
        ToolTipService.SetToolTip(RefreshButton, $"刷新结果 ({_keys[ShortcutAction.Refresh]})");
        HelpKeys.Text = $"{_keys[ShortcutAction.Focus]} 聚焦搜索框　·　{KeyChord.Escape} 收起窗口并保留查询\n" +
            $"Enter 打开　·　{_keys[ShortcutAction.Locate]} 打开所在位置\n" +
            $"Ctrl+C 复制项目　·　{_keys[ShortcutAction.CopyPath]} 复制路径\n" +
            $"Ctrl+Home / End 首尾跳转　·　{_keys[ShortcutAction.Refresh]} 刷新结果\n" +
            $"{_keys[ShortcutAction.Settings]} 打开设置　·　{_keys[ShortcutAction.Help]} 帮助";
    }
    internal void ShowSearch()
    {
        if (_closed || _exiting) return;
        if (_inTray)
        {
            _inTray = false;
            AppWindow.Show();
            if (_backgroundCount is int count)
            {
                IndexState.Text = $"{_mode}   ·   已索引 {count:N0} 项";
                _backgroundCount = null;
            }
            if (_pendingInput) Query(false);
            else if (_dirty && !_busy) Query(true);
            _pendingInput = false;
            Paint();
            FetchViewport();
            _resync.Start();
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
        if (_dialog) return;
        Search.Focus(FocusState.Programmatic);
        Search.SelectAll();
    }
    double _scale;
    void SizeTitleStrip()
    {
        if (_closed || Root.XamlRoot is not { } root) return;
        var bar = AppWindow.TitleBar;
        _scale = root.RasterizationScale;
        // Caption metrics are physical pixels. XAML sizes are effective pixels.
        double height = bar.Height / _scale;
        Root.RowDefinitions[0].Height = new GridLength(height is >= 24 and <= 64 ? height : 32);
        // In a restored window the client area starts one physical pixel below the frame.
        bool restored = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored };
        TitleStrip.Padding = new Thickness(0, 0, 0, restored ? 2 / _scale : 0);
        TitleStrip.ColumnDefinitions[2].Width = new GridLength(bar.RightInset > 0 ? bar.RightInset / _scale : 138);
    }
    void Connect()
    {
        _engine?.Dispose();
        _engine = new(DispatcherQueue, Receive);
        _engine.Start();
        BeginScan(false);
    }
    void BeginScan(bool rebuild)
    {
        _id++;
        _pages.Clear(); _fetching.Clear();
        _total = _top = 0; _selected = -1;
        _busy = _dirty = false; _scan = true; _error = null;
        EmptyTitle.Text = "正在加载索引";
        EmptyDetail.Text = "首次建立索引需要一些时间，完成前也可以搜索";
        _scope = ""; ScopeText.Text = "全部位置";
        Elapsed.Text = "";
        IndexState.Text = "加载索引中";
        ResultCount.Text = "0 个结果";
        Notice.IsOpen = false;
        _rebuildNotice = null;
        Paint();
        _ntfs = _prefs.Ntfs;
        _mode = _ntfs ? "NTFS" : "目录";
        ToolTipService.SetToolTip(IndexState, null);
        _engine?.Send(new { cmd = "start", roots = _prefs.Roots, rebuild, ntfs = _ntfs });
    }
    void Receive(Reply r)
    {
        if (_closed) return;
        if (r.Type == "mode" && r.Mode == "directory")
        {
            _ntfs = false;
            _mode = "目录";
            _scan = true;
            Notify($"{r.Message}，已切换为目录扫描。");
            return;
        }
        if (r.Type == "warning")
        {
            if (r.State == "rebuilding") _rebuildNotice = r.Message;
            Notify(r.Message ?? "索引需要更新");
            return;
        }
        if (r.Type == "status")
        {
            // Continue consuming engine notifications while hidden. Coalesce
            // incremental updates, retaining scan transitions and diagnostics.
            if (_inTray && !_scan && r.State == "ready" && r.Mode == null)
            {
                _backgroundCount = r.Count;
                _dirty = true;
                return;
            }
            _backgroundCount = null;
            bool wasScanning = _scan;
            _scan = r.State != "ready";
            var color = _scan ? Color.FromArgb(255,49,136,224) : Color.FromArgb(255,31,172,107);
            Dot.Fill = new SolidColorBrush(color);
            if (r.Mode is "mft" or "usn" or "enum")
            {
                var source = r.Mode switch { "enum"=>"NTFS 枚举", "usn"=>"索引恢复", _=>"MFT 直读" };
                _mode = (r.Mode=="enum" ? "NTFS" : r.Mode=="usn" ? "缓存" : "MFT") +
                    (r.Journals==r.Volumes ? " + USN" : r.Journals==0 ? " + 目录监控" : " + 混合监控");
                var detail = $"{source}用时 {r.BuildMs/1000.0:0.00} 秒，同步 {r.Changes:N0} 项变更。\n{r.Journals}/{r.Volumes} 个卷使用 USN，其余卷使用目录监控。";
                if (r.ParentReads > 0) detail += $"\n已按需核对 {r.ParentReads:N0} 个父目录。";
                if (!_scan && _rebuildNotice is { } message)
                {
                    if (Notice.Message == message) Notice.IsOpen = false;
                    detail += "\n" + message.Replace("正在重建 NTFS 索引 · ", "本次重建原因 · ");
                    _rebuildNotice = null;
                }
                ToolTipService.SetToolTip(IndexState, detail);
            }
            IndexState.Text = r.State switch
            {
                "authorizing"=>"等待管理员授权",
                "loading"=>"正在加载索引",
                "replaying"=>$"正在同步 {r.Location} 的变更",
                "ready"=>$"{_mode}   ·   已索引 {r.Count:N0} 项",
                _=>$"正在索引 {Path.GetPathRoot(r.Location)}   ·   {r.Count:N0} 项"
            };
            if (_scan && _total == 0 && _error == null)
            {
                EmptyTitle.Text = r.State switch
                {
                    "authorizing"=>"等待 Windows 授权",
                    "loading"=>_ntfs ? "正在加载 NTFS 快照" : "正在加载索引",
                    "replaying"=>"正在同步文件变更",
                    _=> _ntfs ? "正在读取 NTFS 文件记录" : "正在扫描本地文件"
                };
                EmptyDetail.Text = r.State=="authorizing" ? "仅卷读取器需要管理员权限，取消后将使用目录扫描。" :
                    _ntfs && r.State=="loading" ? "正在读取上次保存的索引，随后只同步变更。" :
                    _ntfs && r.State=="replaying" ? $"正在核对 {r.Location} 的 USN 日志，已加载 {r.Count:N0} 项。" :
                    _ntfs ? (r.Count>0 ? $"已发现 {r.Count:N0} 项" : "正在准备本地索引") :
                    r.Count == 0 ? "首次建立索引需要一些时间，完成前也可以搜索" : $"已发现 {r.Count:N0} 项，搜索结果将陆续显示";
            }
            if (r.State == "loading" || (_ntfs && _scan)) return;
            _dirty = true;
            if (!_inTray && !_busy && !_debounce.IsEnabled && (wasScanning && !_scan || _total == 0 && Environment.TickCount64-_lastQuery > 1400))
                Query(true);
            return;
        }
        if (r.Id != 0 && r.Id != _id) return;
        if (r.Type == "error")
        {
            if (r.Id == 0) { _backgroundCount = null; _pendingInput = false; }
            _busy = _dirty = false;
            _total = 0; _selected = -1; _pages.Clear(); _fetching.Clear();
            _error = r.Message ?? "索引进程未响应";
            if (r.Id == 0) { IndexState.Text = "索引不可用"; Dot.Fill = new SolidColorBrush(Colors.OrangeRed); }
            EmptyTitle.Text = r.Id == 0 ? "无法加载索引" : "请检查搜索条件";
            EmptyDetail.Text = _error;
            Retry.Visibility = r.Id == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultCount.Text = "0 个结果"; Elapsed.Text = "";
            Paint();
            return;
        }
        if (r.Type != "results") return;
        if (_debounce.IsEnabled) return;
        if (_busy)
        {
            _pages.Clear(); _fetching.Clear();
            _busy = false;
            if (_measure || Elapsed.Text.Length == 0)
                Elapsed.Text = r.Ms < 0.1 ? "< 0.1 ms" : $"{r.Ms:N1} ms";
            _error = null;
            ResultCount.Text = $"{r.Total:N0} 个结果";
        }
        if (_total != r.Total)
        {
            _pages.Clear();
            ResultCount.Text = $"{r.Total:N0} 个结果";
        }
        _total = r.Total;
        _fetching.Remove(r.Offset);
        _pages[r.Offset] = r.Items;
        while (_pages.Count > 7) _pages.Remove(_pages.Keys.MaxBy(key => Math.Abs(key - _top)));
        if (_selected >= _total) _selected = -1;
        else if (_selected>=0 && _selectedPath!=null && GetItem(_selected) is { } candidate &&
                 candidate.FullPath!=_selectedPath)
        {
            // A background change can put another file at this rank.
            int replacement = Array.FindIndex(r.Items,x => x.FullPath==_selectedPath);
            _selected = replacement>=0 ? r.Offset+replacement : -1;
        }
        Paint();
        FetchViewport();
    }

    void Query(bool preserve, bool manual = false)
    {
        if (!_started || _closed) return;
        if (_inTray) { _dirty = true; _pendingInput |= !preserve; return; }
        _debounce.Stop();
        _lastQuery = Environment.TickCount64;
        _dirty = false;
        _error = null;
        _busy = true;
        _measure = !preserve || manual;
        _selectedPath = preserve && _selected >= 0 ? GetItem(_selected)?.FullPath ?? _selectedPath : null;
        if (!preserve)
        {
            _top = 0; _selected = -1;
            Notice.IsOpen = false;
        }
        var q = Search.Text.Trim();
        _highlight = !On(RegexSwitch) && q.Length > 0 && q.IndexOfAny([':', ' ', '*','?', '!', '"','\\']) < 0 ? q : "";
        _fetching.Clear();
        _engine?.Send(new {
            cmd="search", id=++_id, q, kind=_kind, sort=_sort, desc=_desc, scope=_scope,
            @case=On(CaseSwitch), path=On(PathSwitch), regex=On(RegexSwitch), pinyin=On(PinyinSwitch),
            offset=_top / PageSize * PageSize, limit=PageSize
        });
    }
    static bool On(ToggleButton button) => button.IsChecked == true;
    void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (!_started) return;
        if (_inTray) { _pendingInput = true; return; }
        _debounce.Stop();
        _debounce.Start();
    }
    void InputFocused(object sender, RoutedEventArgs e) => FocusLine.Visibility = Visibility.Visible;
    void InputBlurred(object sender, RoutedEventArgs e)
    {
        _composing = _imeCandidates = false;
        FocusLine.Visibility = Visibility.Collapsed;
    }
    void OptionClicked(object sender, RoutedEventArgs e)
    {
        _prefs.Pinyin = On(PinyinSwitch);
        _prefs.MatchCase = On(CaseSwitch);
        _prefs.MatchPath = On(PathSwitch);
        SavePreferences();
        Query(false);
        Search.Focus(FocusState.Programmatic);
    }
    void BuildCategories()
    {
        foreach (var (kind,label,glyph) in Kinds)
        {
            // The click target fills the bar. Keep the selection line near
            // the label on tall bars and inside the button on compact ones.
            var panel = new Grid { MaxHeight = 34 };
            panel.Children.Add(new StackPanel {
                Orientation=Orientation.Horizontal, Spacing=6, VerticalAlignment=VerticalAlignment.Center,
                Children = {
                    new FontIcon { Glyph=glyph, FontSize=14, VerticalAlignment=VerticalAlignment.Center },
                    new TextBlock { Text=label, FontSize=13, VerticalAlignment=VerticalAlignment.Center,
                        Style=(Style)Root.Resources["ToolbarLabel"] }
                }
            });
            panel.Children.Add(new Border { Height=2, Width=20, CornerRadius=new(1),
                VerticalAlignment=VerticalAlignment.Bottom, HorizontalAlignment=HorizontalAlignment.Center });
            var button = new Button { Content=panel, Tag=kind, CornerRadius=new(5),
                MinHeight=0, VerticalAlignment=VerticalAlignment.Stretch, VerticalContentAlignment=VerticalAlignment.Stretch,
                Style=(Style)Application.Current.Resources["SubtleButtonStyle"], Padding=new(11,0,11,0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_,_) =>
            {
                _kind = kind;
                StyleCategories();
                Query(false);
                Search.Focus(FocusState.Programmatic);
            };
            Categories.Children.Add(button);
        }
        StyleCategories();
    }
    void StyleCategories()
    {
        foreach (Button button in Categories.Children)
        {
            var selected = (string)button.Tag == _kind;
            var grid = (Grid)button.Content;
            var line = (StackPanel)grid.Children[0];
            var text = (TextBlock)line.Children[1];
            text.Foreground = ((FontIcon)line.Children[0]).Foreground = selected ? _colors.Accent : _colors.Ink;
            text.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            ((Border)grid.Children[1]).Background = selected ? _colors.Accent : null;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? "已选择" : "");
        }
    }
    void UpdateHeaders()
    {
        foreach (var (head,label) in new[] { (NameHead,"名称"),(PathHead,"路径"),(SizeHead,"大小"),(TimeHead,"修改日期") })
        {
            var panel = new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
            panel.Children.Add(new TextBlock { Text=label, FontSize=12, VerticalAlignment=VerticalAlignment.Center });
            if ((string)head.Tag == _sort)
                panel.Children.Add(new FontIcon { Glyph=_desc ? "\uE70D" : "\uE70E", FontSize=10 });
            head.Content = panel;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(head, label);
        }
    }
    void SortClicked(object sender, RoutedEventArgs e)
    {
        string next = (string)((Button)sender).Tag;
        _desc = _sort == next ? !_desc : next is "size" or "modified";
        _sort = next;
        UpdateHeaders(); Query(false);
    }
    void RetryClicked(object sender, RoutedEventArgs e) => Connect();
    void ReloadClicked(object sender, RoutedEventArgs e) => Query(true,true);
}
