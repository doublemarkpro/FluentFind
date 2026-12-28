using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace FluentFind;

public sealed partial class MainWindow
{
    bool SavePreferences()
    {
        if (_prefs.Save()) return true;
        Notify("设置已应用，但无法写入配置文件。重新打开后可能会恢复原设置。");
        return false;
    }

    static string[] Drives() => DriveInfo.GetDrives().Where(d => d.DriveType==DriveType.Fixed && d.IsReady)
        .Select(d => d.RootDirectory.FullName).ToArray();
    void ScopeClicked(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Add(string root)
        {
            string label = root.Length == 0 ? "全部位置" : root;
            var item = new ToggleMenuFlyoutItem { Text=label, IsChecked=root==_scope };
            item.Click += (_,_) => { _scope=root; ScopeText.Text=label; Query(false); Search.Focus(FocusState.Programmatic); };
            menu.Items.Add(item);
        }
        Add("");
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (string drive in _prefs.Roots.Length==0 ? Drives() : _prefs.Roots) Add(drive);
        menu.Items.Add(new MenuFlyoutSeparator());
        var settings = new MenuFlyoutItem { Text="管理索引位置…" };
        settings.Click += (_,_) => OpenSettings(true);
        menu.Items.Add(settings);
        menu.ShowAt(ScopeButton);
    }
    void SettingsClicked(object sender, RoutedEventArgs e) => OpenSettings(false);

    void OpenColumnSettings() => OpenSettings(false, true);
    async void OpenSettings(bool index, bool columns = false)
    {
        if (_dialog) return;
        _dialog = true;
        var original = _appearance;
        var originalColumns = _columns;
        double originalScroll = ColumnScroller.Value;
        bool committed = false;
        SettingsPanel? panel = null;
        try
        {
            panel = new SettingsPanel();
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = "设置", Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary };
            if (!_colors.HighContrast)
            {
                foreach (string key in new[] { "AccentButtonBackground", "CheckBoxCheckBackgroundFillChecked",
                    "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed",
                    "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed",
                    "TextControlBorderBrushFocused",
                    "AccentFillColorDefaultBrush", "CheckBoxCheckBackgroundFillCheckedPointerOver", "AccentButtonBackgroundPointerOver",
                    "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
                    "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver",
                    "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver" })
                    dialog.Resources[key] = _colors.Accent;
                dialog.Resources["ToggleButtonBackgroundChecked"] = _colors.Selection;
                dialog.Resources["ToggleButtonBackgroundCheckedPointerOver"] = _colors.Selection;
            }
            async Task<string?> Pick()
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeFilter.Add("*");
                return (await picker.PickSingleFolderAsync())?.Path;
            }
            void SyncTheme()
            {
                dialog.RequestedTheme = Root.ActualTheme;
                panel.RefreshPalette();
            }
            double PanelHeight() => Math.Clamp(Root.ActualHeight - 202, 140, 510);
            void ResizePanel(object sender, SizeChangedEventArgs args) => panel.Height = PanelHeight();
            panel.Height = PanelHeight();
            panel.Configure(dialog, _prefs, original, _colors, ApplyAppearance, Drives(), Pick, index, _shortcut);
            panel.ConfigureColumns(originalColumns, next => SetColumns(next, false));
            if (columns) panel.ShowColumnEditor();
            bool Validate(bool rebuild) => (!(rebuild || panel.IndexEdited) || panel.ValidIndex()) &&
                panel.ApplyKeysAndStartup(_keys);
            bool install = false;
            dialog.PrimaryButtonClick += (_,args) =>
            {
                args.Cancel = !Validate(false);
                install = !args.Cancel && panel.ReadyToInstall;
            };
            dialog.SecondaryButtonClick += (_,args) => args.Cancel = !Validate(true);
            Root.SizeChanged += ResizePanel;
            PaletteChanged += SyncTheme;
            _settingsPanel = panel;
            _settingsDialog = dialog;
            ContentDialogResult result;
            try { result = await dialog.ShowAsync(); }
            finally
            {
                PaletteChanged -= SyncTheme;
                Root.SizeChanged -= ResizePanel;
                _settingsPanel = null;
                _settingsDialog = null;
                panel.CancelIconRequests();
            }
            if (result == ContentDialogResult.None || _closed) return;
            bool rebuild = result == ContentDialogResult.Secondary;
            bool changed = false;
            if (panel.IndexEdited || rebuild)
            {
                var roots = panel.SelectedRoots();
                changed = !_prefs.Roots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase) || _prefs.Ntfs != panel.EnableFast;
                _prefs.Roots = roots;
                _prefs.Ntfs = panel.EnableFast;
            }
            panel.Draft.Store(_prefs);
            if (originalColumns != _columns) CommitColumns();
            _keys = panel.KeysDraft;
            _keys.Store(_prefs);
            _prefs.CloseToTray = panel.TrayChoice;
            UpdateShortcutHints();
            if (_shortcutNotice != null && _keys.Global == _shortcut.Active)
            {
                if (Notice.Message == _shortcutNotice) Notice.IsOpen = false;
                _shortcutNotice = null;
            }
            committed = true;
            if (install && result == ContentDialogResult.Primary)
            {
                SavePreferences();
                try
                {
                    panel.InstallUpdate();
                    ExitFromTray();
                    return;
                }
                catch (Exception ex) { App.Log(ex); Notify("无法启动更新助手，请重新下载完整安装包。"); }
            }
            if (changed || rebuild) BeginScan(rebuild);
            UpdateTray();
            if (SavePreferences()) SyncShortcutIcons();
        }
        catch (Exception ex) { App.Log(ex); Notify("无法应用设置　" + ex.Message); }
        finally
        {
            panel?.StopUpdates();
            _dialog = false;
            if (!_closed)
            {
                if (!committed && _appearance != original) ApplyAppearance(original);
                if (!committed && _columns != originalColumns) SetColumns(originalColumns, false);
                if (!committed) ColumnScroller.Value = originalScroll;
                if (!_inTray) Search.Focus(FocusState.Programmatic);
            }
        }
    }
}
