using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
namespace FluentFind;

public sealed partial class MainWindow
{
    ColumnLayout _columns = ColumnLayout.Default;
    readonly List<Button> _headers = [];

    void SetColumns(ColumnLayout next, bool save)
    {
        bool rebuild = _columns.Visible != next.Visible;
        _columns = next;
        if (rebuild) UpdateHeaders();
        LayoutRows();
        if (save)
        {
            CommitColumns();
            SavePreferences();
        }
    }

    void CommitColumns()
    {
        _columns.Store(_prefs);
        string next = _columns.ResolveSort(_sort);
        if (_sort == next) return;
        _sort = next;
        _desc = false;
        UpdateHeaders();
        LayoutColumns();
        Query(false);
    }

    double[] LayoutColumns()
    {
        double available = Math.Max(0, Viewport.ActualWidth - 24);
        var widths = _columns.Measure(available);
        var total = widths.Sum();
        Header.Width = total;
        Rows.Width = total + 24;
        for (int i = 0; i < Header.ColumnDefinitions.Count; i++)
            Header.ColumnDefinitions[i].Width = new GridLength(widths[i]);
        HeaderBar.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Viewport.ActualWidth, HeaderBar.Height) };
        RowClip.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, Viewport.ActualWidth-15), Viewport.ActualHeight) };
        ColumnScroller.Maximum = Math.Max(0, total - available);
        ColumnScroller.ViewportSize = available;
        ColumnScroller.LargeChange = Math.Max(48, available * 0.8);
        ColumnScroller.Visibility = total > available ? Visibility.Visible : Visibility.Collapsed;
        return widths;
    }

    void ScrollColumns(object sender, RangeBaseValueChangedEventArgs e)
    {
        HeaderShift.X = RowShift.X = -e.NewValue;
    }

    void UpdateHeaders()
    {
        Header.Children.Clear();
        Header.ColumnDefinitions.Clear();
        _headers.Clear();
        for (int i = 0; i < _columns.Visible.Length; i++)
        {
            var c = _columns.Visible[i];
            Header.ColumnDefinitions.Add(new ColumnDefinition());
            var text = new TextBlock { Text = c.Title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button { Style = (Style)Root.Resources["Column"],
                HorizontalContentAlignment = c.Numeric ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            AutomationProperties.SetName(button, c.Title);
            if (c.Id == _sort)
            {
                var line = new Grid { ColumnSpacing = 5 };
                line.ColumnDefinitions.Add(new ColumnDefinition());
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var arrow = new FontIcon { Glyph = _desc ? "\uE70D" : "\uE70E", FontSize = 10 };
                Grid.SetColumn(arrow, 1);
                line.Children.Add(text);
                line.Children.Add(arrow);
                button.Content = line;
                AutomationProperties.SetItemStatus(button, _desc ? "降序" : "升序");
            }
            else button.Content = text;
            ToolTipService.SetToolTip(button, c.Detail ? $"{c.Title} · 按需读取，仅供显示" :
                $"{c.Title} · 单击排序，拖动调整列序，右键管理列");
            bool dragging = false;
            button.Click += (_, _) =>
            {
                if (dragging) return;
                if (c.Detail) { ShowColumnMenu(button, new Point(0, button.ActualHeight), c); return; }
                _desc = _sort == c.Id ? !_desc : c.Numeric || c.Id == "modified";
                _sort = c.Id;
                UpdateHeaders();
                LayoutColumns();
                Query(false);
            };
            button.RightTapped += (_, e) =>
            {
                e.Handled = true;
                ShowColumnMenu(button, e.GetPosition(button), c);
            };
            // Button captures the pointer for us. Observe handled events too so a
            // drag can cross adjacent buttons without starting a system file drag.
            double? start = null;
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
            {
                var point = e.GetCurrentPoint(Header);
                start = point.Properties.IsLeftButtonPressed ? point.Position.X : null;
                dragging = false;
            }), true);
            button.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
            {
                if (start == null) return;
                var point = e.GetCurrentPoint(Header);
                if (!point.Properties.IsLeftButtonPressed) { EndDrag(); return; }
                if (!dragging && Math.Abs(point.Position.X - start.Value) < 5) return;
                dragging = true;
                int target = ColumnAt(point.Position);
                for (int k = 0; k < _headers.Count; k++)
                    if (k == target) _headers[k].Background = _colors.Selection;
                    else _headers[k].ClearValue(Control.BackgroundProperty);
            }), true);
            void EndDrag()
            {
                start = null;
                if (!dragging) return;
                dragging = false;
                foreach (var head in _headers) head.ClearValue(Control.BackgroundProperty);
            }
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
            {
                int target = dragging ? ColumnAt(e.GetCurrentPoint(Header).Position) : -1;
                EndDrag();
                int from = Array.IndexOf(_columns.Visible, c);
                if (target >= 0 && target != from) SetColumns(_columns.Move(from, target), true);
            }), true);
            button.PointerCanceled += (_, _) => EndDrag();
            button.PointerCaptureLost += (_, _) =>
            {
                // A normal release can raise CaptureLost before PointerReleased.
                if (start != null) DispatcherQueue.TryEnqueue(EndDrag);
            };
            Grid.SetColumn(button, i);
            Header.Children.Add(button);
            _headers.Add(button);
        }
        for (int i = 0; i < _columns.Visible.Length - 1; i++)
        {
            var divider = new Border { Width = 1, Height = 15, HorizontalAlignment = HorizontalAlignment.Right,
                Background = _colors.Detail, Opacity = 0.18, IsHitTestVisible = false };
            Grid.SetColumn(divider, i);
            Header.Children.Add(divider);
            var grip = new Thumb { Opacity = 0, Width = 10, IsTabStop = false, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0,0,-5,0) };
            var column = _columns.Visible[i];
            var head = _headers[i];
            AutomationProperties.SetName(grip, "调整列宽　" + column.Title);
            grip.DragDelta += (_, e) => SetColumns(_columns.Resize(column, head.ActualWidth + e.HorizontalChange), false);
            grip.DragCompleted += (_, _) => { _columns.Store(_prefs); SavePreferences(); };
            Grid.SetColumn(grip, i);
            Header.Children.Add(grip);
        }
    }

    int ColumnAt(Point position)
    {
        if (position.Y < 0 || position.Y >= Header.ActualHeight || position.X < 0) return -1;
        double x = position.X;
        for (int i = 0; i < _headers.Count; i++)
            if ((x -= _headers[i].ActualWidth) <= 0) return i;
        return -1;
    }
    void HeaderRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ShowColumnMenu(HeaderBar, e.GetPosition(HeaderBar), null);
    }
    void ShowColumnMenu(FrameworkElement anchor, Point position, ResultColumn? current)
    {
        var menu = new MenuFlyout();
        void ActionItem(string text, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        ActionItem("管理列…", OpenColumnSettings);
        if (current != null)
        {
            int from = Array.IndexOf(_columns.Visible, current);
            ActionItem("向左移动", () => SetColumns(_columns.Move(from, from - 1), true), from > 0);
            ActionItem("向右移动", () => SetColumns(_columns.Move(from, from + 1), true), from < _columns.Visible.Length - 1);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var c in ResultColumn.All)
        {
            bool shown = _columns.Visible.Contains(c);
            var item = new ToggleMenuFlyoutItem { Text = c.Title, IsChecked = shown, IsEnabled = !shown || _columns.Visible.Length > 1 };
            item.Click += (_, _) => SetColumns(_columns.Toggle(c), true);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        ActionItem("恢复默认列", () => SetColumns(ColumnLayout.Default, true));
        menu.ShowAt(anchor, position);
    }
}
