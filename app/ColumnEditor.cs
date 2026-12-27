using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
namespace FluentFind;

public sealed partial class SettingsPanel
{
    ColumnLayout _layout = ColumnLayout.Default;
    Action<ColumnLayout> _previewColumns = null!;

    internal void ConfigureColumns(ColumnLayout layout, Action<ColumnLayout> preview)
    {
        _layout = layout;
        _previewColumns = preview;
    }
    void ShowColumns(object sender, RoutedEventArgs e) => ShowColumnEditor();
    internal void ShowColumnEditor()
    {
        RenderColumns();
        SwitchTab(Tab.Columns);
    }

    void PreviewColumns(ColumnLayout layout)
    {
        _layout = layout;
        _previewColumns(layout);
        RenderColumns();
    }

    void RenderColumns()
    {
        VisibleColumns.Children.Clear();
        AvailableColumns.Children.Clear();
        AvailableColumns.RowDefinitions.Clear();
        var visible = _layout.Visible;
        ColumnCount.Text = $"已显示的列（{visible.Length}）";
        CheckBox Choice(ResultColumn c, bool shown)
        {
            var box = new CheckBox { Content = c.Title, IsChecked = shown, IsEnabled = !shown || visible.Length > 1,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            box.Click += (_, _) => PreviewColumns(_layout.Toggle(c));
            if (c.Id == "stem") ToolTipService.SetToolTip(box, "名称中去掉最后一个扩展名的部分");
            if (c.Id == "type") ToolTipService.SetToolTip(box, "根据文件扩展名区分类型");
            return box;
        }
        var buttonStyle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        for (int i = 0; i < visible.Length; i++)
        {
            int index = i;
            var c = visible[index];
            var row = new Grid { Height = 36, ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(Choice(c, true));
            void MoveButton(string glyph, string action, int delta)
            {
                int to = index + delta;
                var button = new Button { Style = buttonStyle, Width = 34, Height = 30, MinHeight = 0,
                    Padding = new Thickness(0), IsEnabled = to >= 0 && to < visible.Length,
                    Content = new FontIcon { Glyph = glyph, FontSize = 14 } };
                ToolTipService.SetToolTip(button, action + c.Title);
                AutomationProperties.SetName(button, action + c.Title);
                button.Click += (_, _) => PreviewColumns(_layout.Move(index, to));
                Grid.SetColumn(button, row.ColumnDefinitions.Count);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(button);
            }
            MoveButton("\uE74A", "上移", -1);
            MoveButton("\uE74B", "下移", 1);
            VisibleColumns.Children.Add(row);
        }
        int n = 0;
        foreach (var c in ResultColumn.All.Except(visible))
        {
            if (n % 2 == 0) AvailableColumns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var box = Choice(c, false);
            Grid.SetRow(box, n / 2);
            Grid.SetColumn(box, n % 2);
            AvailableColumns.Children.Add(box);
            n++;
        }
        AvailableTitle.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
