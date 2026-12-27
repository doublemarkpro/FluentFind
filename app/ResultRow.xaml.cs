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
    ResultColumn[] _columns = [];
    readonly List<(ResultColumn Column, TextBlock Cell)> _cells = [];
    bool _hasName, _hasDetails;
    CancellationTokenSource? _reading;

    internal void Layout(ResultColumn[] columns, double[] widths, Appearance style, Palette colors)
    {
        int height = style.RowHeight;
        bool rebuild = _columns != columns;
        if (rebuild)
        {
            _columns = columns;
            _cells.Clear();
            while (Fields.Children.Count > 1) Fields.Children.RemoveAt(Fields.Children.Count - 1);
            Fields.ColumnDefinitions.Clear();
            _hasName = false;
            _hasDetails = false;
            for (int i = 0; i < columns.Length; i++)
            {
                var c = columns[i];
                Fields.ColumnDefinitions.Add(new ColumnDefinition());
                if (c.Id == "name")
                {
                    Grid.SetColumn(NameCell, i);
                    _hasName = true;
                    continue;
                }
                var cell = new TextBlock
                {
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                    Margin = c.Numeric ? new Thickness(4,0,12,0) : new Thickness(12,0,6,0),
                    TextAlignment = c.Numeric ? TextAlignment.Right : TextAlignment.Left,
                    Foreground = colors.Detail
                };
                Grid.SetColumn(cell, i);
                Fields.Children.Add(cell);
                _cells.Add((c, cell));
                _hasDetails |= c.Detail;
            }
            NameCell.Visibility = _hasName ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_colors != colors)
        {
            _colors = colors;
            Marker.Background = colors.Accent;
            Filename.Foreground = colors.Text;
            foreach (var (_, cell) in _cells) cell.Foreground = colors.Detail;
        }
        double scale = XamlRoot?.RasterizationScale ?? 1;
        bool iconChanged = style.IconStyle != _appearance.IconStyle || style.IconSize != _appearance.IconSize || _scale != scale;
        _appearance = style;
        _scale = scale;
        IconSlot.Width = IconSlot.Height = style.IconSize;
        IconSlot.Visibility = style.IconStyle == "None" ? Visibility.Collapsed : Visibility.Visible;
        NameCell.ColumnSpacing = style.IconStyle == "None" ? 0 : 10;
        if (rebuild) SetContent();
        else if (iconChanged) SetIcon();
        UpdateColor();
        for (int i = 0; i < widths.Length; i++) Fields.ColumnDefinitions[i].Width = new GridLength(widths[i]);
        Height = height;
        Filename.FontSize = height switch { <= 26 => 12.5, >= 40 => 14.5, _ => 13.5 };
        foreach (var (_, cell) in _cells)
            cell.FontSize = height switch { <= 26 => 12, >= 40 => 13.5, _ => 13 };
    }
    void SetIcon()
    {
        if (_hasName && _data != null)
            ShellIcons.Set(IconSlot, _data.Name, _data.Folder, _appearance.IconStyle);
        else ShellIcons.Cancel(IconSlot);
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
        // A refresh may change attributes or access time without changing any indexed field.
        bool sameContent = (_hasDetails ? ReferenceEquals(_data, item) : _data == item) && _highlight == highlight;
        _data = item; _highlight = highlight;
        if (changed) UpdateColor();
        if (sameContent) return;
        Fields.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        SetContent();
    }

    void SetContent()
    {
        _reading?.Cancel();
        _reading = null;
        SetIcon();
        var item = _data;
        var fullPath = item?.FullPath;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, fullPath ?? "");
        ToolTipService.SetToolTip(this, fullPath);
        if (item == null) return;
        foreach (var (column, cell) in _cells)
            cell.Text = column.Detail ? "…" : column.Format(item);
        if (_hasDetails) _ = ReadDetails(fullPath!);
        if (!_hasName) return;
        string highlight = _highlight;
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
    }

    async Task ReadDetails(string fullPath)
    {
        using var request = new CancellationTokenSource();
        _reading = request;
        try
        {
            var details = await FileDetailLoader.ReadAsync(fullPath, request.Token);
            // The viewport can recycle the same control before a disk responds.
            if (_reading != request || request.IsCancellationRequested) return;
            foreach (var (column, cell) in _cells)
                if (column.Detail) cell.Text = column.Id switch
                {
                    "created" => details.Created,
                    "accessed" => details.Accessed,
                    _ => details.Attributes
                };
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_reading == request) _reading = null; }
    }
}
