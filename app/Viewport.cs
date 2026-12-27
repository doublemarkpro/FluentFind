using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
namespace FluentFind;

public sealed partial class MainWindow
{
    // The scrollbar is measured in rows. Never create a visual or a view model
    // per indexed entry; the same few controls are recycled across the disk.
    double DateWidth => Viewport.ActualWidth < 700 ? 0 : 158;
    double ResizableWidth => Math.Max(300, Viewport.ActualWidth - DateWidth - 128);
    bool ResultsPending => _busy || _debounce.IsEnabled;
    void ViewportChanged(object sender, SizeChangedEventArgs e) => LayoutRows();
    void ResizeColumn(object sender, DragDeltaEventArgs e)
    {
        _prefs.Ratio = Math.Clamp(_prefs.Ratio + e.HorizontalChange/ResizableWidth, 0.2, 0.78);
        LayoutRows();
    }
    void LayoutRows()
    {
        bool narrow = Viewport.ActualWidth < 916;
        bool icons = !narrow && _appearance.CategoryIcons;
        foreach (Button button in Categories.Children)
        {
            var pad = Viewport.ActualWidth < 755 ? 5 : narrow ? 8 : Viewport.ActualWidth < 1024 ? 8 : 11;
            button.Padding = new Thickness(pad,0,pad,0);
            var line = (StackPanel)((Grid)button.Content).Children[0];
            line.Children[0].Visibility = icons ? Visibility.Visible : Visibility.Collapsed;
        }
        ScopeText.MaxWidth = narrow ? 64 : 143;
        bool selectionInView = _selected >= _top && _selected < _top + _visible;
        _visible = Math.Max(1, (int)((Viewport.ActualHeight - 2) / RowHeight));
        if (selectionInView && _selected >= _top + _visible) _top = _selected - _visible + 1;
        double date = DateWidth;
        double rest = ResizableWidth;
        var name = Math.Round(Math.Clamp(rest*_prefs.Ratio,150,rest-145));
        Header.ColumnDefinitions[0].Width = new GridLength(name);
        Header.ColumnDefinitions[3].Width = new GridLength(date);
        TimeHead.Visibility = date > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResizeName.Margin = new Thickness(name-5,0,0,0);
        while (_rows.Count < _visible)
        {
            var row = new ResultRow();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(row, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
            row.CanDrag = true;
            row.DragStarting += async (_, args) =>
            {
                if (row.Data is not { } item || ResultsPending)
                { args.Cancel=true; return; }
                Select(row.Index);
                var defer = args.GetDeferral();
                try
                {
                    args.AllowedOperations=DataPackageOperation.Copy;
                    args.Data.SetStorageItems(new IStorageItem[] { await Resolve(item) },true);
                }
                catch (Exception ex) { args.Cancel=true; Notify("无法拖出此项目　"+ex.Message); }
                finally { defer.Complete(); }
            };
            row.Tapped += (_,args) =>
            {
                if (ResultsPending || row.Data == null) return;
                Select(row.Index);
                args.Handled = true;
            };
            row.DoubleTapped += (_,args) =>
            {
                if (!ResultsPending && row.Data is { } item) Open(item);
                args.Handled = true;
            };
            row.RightTapped += (_,args) =>
            {
                if (ResultsPending || row.Data is not { } item) return;
                Select(row.Index);
                ShowActions(row, args.GetPosition(row), item);
                args.Handled = true;
            };
            _rows.Add(row);
            Rows.Children.Add(row);
        }
        for (int i=0;i<_rows.Count;i++)
        {
            _rows[i].Visibility = i<_visible ? Visibility.Visible : Visibility.Collapsed;
            if (i<_visible) _rows[i].Layout(name,date,_appearance,_colors);
            else if (_rows[i].Data != null) _rows[i].Bind(-1, null, false, "");
        }
        Paint(); FetchViewport();
    }
    Item? GetItem(int i)
    {
        if (i < 0 || i >= _total) return null;
        int offset = i / PageSize * PageSize;
        return _pages.TryGetValue(offset,out var items) && items.Length > i-offset ? items[i-offset] : null;
    }
    void Paint()
    {
        if (_closed || _inTray) return;
        _changingScroll = true;
        _top = Math.Clamp(_top,0,Math.Max(0,_total-_visible));
        Scroller.Maximum = Math.Max(0,_total-_visible);
        Scroller.ViewportSize = _visible;
        Scroller.LargeChange = Math.Max(1,_visible-1);
        Scroller.Value = _top;
        Scroller.Visibility = _total>_visible ? Visibility.Visible : Visibility.Collapsed;
        _changingScroll = false;
        for (var i=0;i<_visible && i<_rows.Count;i++)
            _rows[i].Bind(_top+i,GetItem(_top+i),_selected == _top+i,_appearance.Highlight ? _highlight : "");
        SelectionInfo.Text = _selected>=0 ? $"第 {_selected+1:N0} 项" : "";
        EmptyPanel.Visibility = _total==0 ? Visibility.Visible : Visibility.Collapsed;
        bool waiting = _scan && _error == null && _total == 0;
        Busy.IsActive = waiting;
        Busy.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        EmptyIcon.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        if (_error == null)
        {
            Retry.Visibility = Visibility.Collapsed;
            if (_total==0 && !waiting)
            {
                EmptyTitle.Text = "未找到匹配项";
                EmptyDetail.Text = "换个关键词，或检查文件类型与搜索范围。";
            }
        }
    }
    void FetchViewport()
    {
        if (_inTray || _busy || _debounce.IsEnabled || _total == 0 || _visible==0) return;
        int end = Math.Min(_top+_visible-1,_total-1);
        for (int start=_top/PageSize*PageSize; start<=end; start+=PageSize)
        {
            if (_pages.ContainsKey(start) || !_fetching.Add(start)) continue;
            _engine?.Send(new { cmd="page", id=_id, offset=start, limit=PageSize });
        }
    }
    void ScrollChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_changingScroll) return;
        MoveTo((int)Math.Round(e.NewValue),true);
    }
    void MoveTo(int position, bool drag=false)
    {
        _top = position;
        Paint();
        _scrollDelay.Stop();
        if (drag) _scrollDelay.Start();
        else FetchViewport();
    }
    int _wheel;
    void WheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Viewport);
        _wheel += point.Properties.MouseWheelDelta;
        if (Math.Abs(_wheel)>=40) { MoveTo(_top-_wheel/40); _wheel %= 40; }
        e.Handled = true;
    }
    void Select(int i)
    {
        if (_total == 0) return;
        _selected = Math.Clamp(i,0,_total-1);
        _selectedPath = GetItem(_selected)?.FullPath;
        if (_selected < _top) MoveTo(_selected);
        else if (_selected >= _top+_visible) MoveTo(_selected-_visible+1);
        else Paint();
    }

    static void AddAction(MenuFlyout menu,string text,string glyph,Action action)
    {
        var item = new MenuFlyoutItem { Text=text, Icon=new FontIcon { Glyph=glyph } };
        item.Click += (_,_) => action();
        menu.Items.Add(item);
    }
    void ShowActions(ResultRow row, Windows.Foundation.Point p, Item item)
    {
        var menu = new MenuFlyout();
        AddAction(menu, "打开", "\uE8A7", () => Open(item));
        AddAction(menu, "打开所在位置", "\uE8B7", () => Open(item,true));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddAction(menu, item.Folder ? "复制文件夹" : "复制文件", "\uE8C8", () => CopyItem(item));
        AddAction(menu, "复制完整路径", "\uE71B", () => CopyText(item.FullPath));
        AddAction(menu, "复制名称", "\uE8D2", () => CopyText(item.Name));
        AddAction(menu, "复制所在目录", "\uE8B7", () => CopyText(item.Dir));
        menu.ShowAt(row,p);
    }
    void Notify(string message)
    {
        Notice.Message = message;
        Notice.IsOpen = true;
    }
    void Open(Item item,bool reveal=false)
    {
        try
        {
            var path = item.FullPath;
            if (!Path.IsPathFullyQualified(path) || !Path.Exists(path))
            { Notify("项目已移动、删除或当前无法访问。"); return; }
            if (reveal)
                Process.Start(new ProcessStartInfo(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),
                    $"/select,\"{path}\"") { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e) { Notify("打开失败　" + e.Message); }
    }
    void CopyText(string text)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception e) { Notify("剪贴板不可用　"+e.Message); }
    }
    static async Task<IStorageItem> Resolve(Item item) => item.Folder
        ? await StorageFolder.GetFolderFromPathAsync(item.FullPath)
        : await StorageFile.GetFileFromPathAsync(item.FullPath);

    async void CopyItem(Item item)
    {
        try
        {
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetStorageItems(new IStorageItem[] { await Resolve(item) },true);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (Exception ex) { Notify("无法复制项目　"+ex.Message); }
    }
    internal static KeyChord ReadChord(VirtualKey key)
    {
        static bool Held(VirtualKey k) => (InputKeyboardSource.GetKeyStateForCurrentThread(k) & CoreVirtualKeyStates.Down) != 0;
        uint modifiers = (Held(VirtualKey.Control) ? KeyChord.Ctrl : 0) | (Held(VirtualKey.Menu) ? KeyChord.Alt : 0) |
            (Held(VirtualKey.Shift) ? KeyChord.Shift : 0) | (Held(VirtualKey.LeftWindows) || Held(VirtualKey.RightWindows) ? KeyChord.Win : 0);
        return new(modifiers, (uint)key);
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (_dialog || _closed || _exiting || _inTray) return;
        var chord = ReadChord(e.Key);
        if (chord == KeyChord.Escape)
        {
            if (_composing || _imeCandidates || Root.XamlRoot is not { } root ||
                VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.IsOpen && p.Child is not ToolTip)) return;
            e.Handled = true;
            // Holding Esc after dismissing a dialog or an IME candidate is
            // still the same keystroke. Wait for a fresh press to hide.
            if (!e.KeyStatus.WasKeyDown) BackgroundSearch();
            return;
        }
        var action = _keys.Match(chord);
        bool plain = chord.Modifiers == 0, ctrl = chord.Modifiers == KeyChord.Ctrl;
        bool inSearch = Search.FocusState != FocusState.Unfocused;
        if (action == ShortcutAction.Focus || (ctrl && e.Key == VirtualKey.L))
        {
            Search.Focus(FocusState.Programmatic); Search.SelectAll();
        }
        else if (action == ShortcutAction.Settings) OpenSettings(false);
        else if (action == ShortcutAction.Help) HelpFlyout.ShowAt(HelpButton);
        else if (action == ShortcutAction.Refresh) Query(true,true);
        else if (plain && e.Key==VirtualKey.Down) Select(_selected<0 ? _top : _selected+1);
        else if (plain && e.Key==VirtualKey.Up) Select(_selected<0 ? _top : _selected-1);
        else if (plain && e.Key==VirtualKey.PageDown) Select((_selected<0?_top:_selected)+_visible);
        else if (plain && e.Key==VirtualKey.PageUp) Select((_selected<0?_top:_selected)-_visible);
        else if (e.Key==VirtualKey.Home && (ctrl || (plain && !inSearch))) Select(0);
        else if (e.Key==VirtualKey.End && (ctrl || (plain && !inSearch))) Select(_total-1);
        else if ((plain && e.Key==VirtualKey.Enter || action == ShortcutAction.Locate) && (inSearch || _selected>=0))
        {
            if (_debounce.IsEnabled) Query(false);
            else if (!_busy && GetItem(_selected<0?_top:_selected) is { } item) Open(item, action == ShortcutAction.Locate);
        }
        else if (action == ShortcutAction.CopyPath)
        {
            if (!ResultsPending && GetItem(_selected<0?_top:_selected) is { } item) CopyText(item.FullPath);
        }
        else if (ctrl && e.Key==VirtualKey.C && _selected>=0 && (!inSearch || Search.SelectionLength==0))
        {
            if (!ResultsPending && GetItem(_selected) is { } item) CopyItem(item);
        }
        else return;
        e.Handled=true;
    }
}
