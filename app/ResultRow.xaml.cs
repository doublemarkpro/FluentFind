using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
namespace FluentFind;

public sealed partial class ResultRow : UserControl
{
    Appearance _appearance = new();
    Palette? _colors;
    double _scale;
    Item? _data;
    string _highlight = "";
    bool _selected, _over;
    internal int Index { get; private set; }
    internal Item? Data => _data;
    public ResultRow()
    {
        InitializeComponent();
        PointerEntered += (_, _) => { _over = true; UpdateColor(); };
        PointerExited += (_, _) => { _over = false; UpdateColor(); };
        Fields.Visibility = Visibility.Collapsed;
    }
    internal void Layout(double nameWidth, double dateWidth, Appearance style, Palette colors)
    {
        int height = style.RowHeight;
        if (_colors != colors)
        {
            _colors = colors;
            Marker.Background = colors.Accent;
            Filename.Foreground = colors.Text;
            DirectoryName.Foreground = Bytes.Foreground = Modified.Foreground = colors.Detail;
        }
        var scale = XamlRoot?.RasterizationScale ?? 1;
        bool rebind = style.IconStyle != _appearance.IconStyle || height != _appearance.RowHeight || _scale != scale;
        _appearance = style;
        _scale = scale;
        IconSlot.Width = IconSlot.Height = style.IconSize;
        IconSlot.Visibility = style.IconStyle == "None" ? Visibility.Collapsed : Visibility.Visible;
        NameCell.ColumnSpacing = style.IconStyle == "None" ? 0 : 10;
        if (rebind) SetIcon();
        UpdateColor();
        Fields.ColumnDefinitions[0].Width = new GridLength(nameWidth);
        Fields.ColumnDefinitions[3].Width = new GridLength(dateWidth);
        Height = height;
        Filename.FontSize = height switch { 26 => 12.5, 40 => 14.5, _ => 13.5 };
        DirectoryName.FontSize = Bytes.FontSize = Modified.FontSize = height switch { 26 => 12, 40 => 13.5, _ => 13 };
        Modified.Visibility = dateWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    void SetIcon()
    {
        if (_data != null)
            ShellIcons.Set(IconSlot, _data.Name, _data.Folder, _appearance.IconStyle);
    }
    void UpdateColor()
    {
        if (_colors == null) return;
        Marker.Visibility = _selected && _data != null ? Visibility.Visible : Visibility.Collapsed;
        Surface.Background = _data == null ? _colors.Clear : _selected ? _colors.RowSelection : _over ? _colors.RowHover :
            _appearance.Stripe && (Index & 1) != 0 ? _colors.Stripe : _colors.Clear;
    }
    internal void Bind(int index, Item? item, bool selected, string highlight)
    {
        bool changed = _selected != selected || (_appearance.Stripe && Index != index)
            || (_data == null) != (item == null);
        Index = index;
        _selected = selected;
        bool sameContent = _data == item && _highlight == highlight;
        _data = item; _highlight = highlight;
        if (changed) UpdateColor();
        if (sameContent) return;
        Fields.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, item?.FullPath ?? "");
        ToolTipService.SetToolTip(this, item?.FullPath);
        if (item == null) { ShellIcons.Cancel(IconSlot); return; }
        var pos = highlight.Length == 0 ? -1 : item.Name.IndexOf(highlight, StringComparison.OrdinalIgnoreCase);
        Filename.Inlines.Clear();
        if (pos < 0) Filename.Text = item.Name;
        else
        {
            Filename.Text = "";
            Filename.Inlines.Add(new Run { Text = item.Name[..pos] });
            Filename.Inlines.Add(new Run { Text = item.Name.Substring(pos,highlight.Length),
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = _colors?.Match });
            Filename.Inlines.Add(new Run { Text = item.Name[(pos+highlight.Length)..] });
        }
        DirectoryName.Text = item.Dir;
        Bytes.Text = item.DisplaySize;
        Modified.Text = item.Date;
        SetIcon();
    }
}
