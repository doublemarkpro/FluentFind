using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace FluentFind;

public sealed partial class SettingsPanel
{
    void EditThemeColor(object sender, RoutedEventArgs e) => ShowColorEditor(SeedLabel.Text);

    // The picker is created only on demand. Dragging changes this small sample
    // without laying out the search results or mutating the saved preferences.
    void ShowColorEditor(string initial)
    {
        var picker = new ColorPicker
        {
            Color = Palette.Rgb(_palette.Seed(initial)), IsAlphaEnabled = false,
            IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false,
            IsHexInputVisible = false, IsColorPreviewVisible = false,
            IsColorSpectrumVisible = true, IsColorSliderVisible = true,
            Width = 256, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Center
        };
        var hex = new TextBox { Text = initial, PlaceholderText = "#RRGGBB", Width = 130,
            FontFamily = new FontFamily("Consolas"), IsSpellCheckEnabled = false };
        AutomationProperties.SetName(hex, "十六进制色值，六位 RRGGBB");
        var swatch = new SolidColorBrush();
        var accent = new SolidColorBrush();
        var chip = new Border { Width = 32, Height = 32, CornerRadius = new(6), Background = swatch,
            BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"], BorderThickness = new(1) };
        var accept = new Button { Content = "应用配色", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        if (!_palette.HighContrast)
        {
            accept.Background = accent;
            accept.Resources["AccentButtonBackgroundPointerOver"] = accent;
            accept.Resources["AccentButtonBackgroundPressed"] = accent;
            hex.Resources["TextControlBorderBrushFocused"] = accent;
        }
        var message = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var normal = new SolidColorBrush();
        var alternate = new SolidColorBrush();
        var text = new SolidColorBrush();
        Border Row(Brush background, string label) => new()
        {
            Height = 20, Background = background, Child = new TextBlock { Text = label, Margin = new(8,0,0,0),
                FontSize = 12, Foreground = text, VerticalAlignment = VerticalAlignment.Center }
        };
        var preview = new StackPanel { CornerRadius = new(5),
            Children = { Row(normal, "项目文件"), Row(alternate, "设计图纸") } };
        var body = new StackPanel
        {
            Width = 264, Spacing = 8, RequestedTheme = _dialog.RequestedTheme,
            Children = {
                new TextBlock { Text = "自定义主题色", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 16 },
                picker,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9,
                    HorizontalAlignment = HorizontalAlignment.Center, Children = { chip, hex, accept } },
                message, preview
            }
        };
        var flyout = new Flyout { Content = new ScrollViewer { Content = body, IsTabStop = false,
            MaxHeight = Math.Max(200, XamlRoot.Size.Height - 100), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        bool syncing = false;
        void Update(Color color)
        {
            swatch.Color = color;
            bool dark = _dialog.RequestedTheme == ElementTheme.Dark;
            var seed = Palette.ToRgb(color);
            var sample = ThemeScheme.Generate(seed);
            var contrast = Draft.Scheme == "Custom" ? Draft.RowContrast : sample.RowContrast;
            accent.Color = Palette.Rgb(ThemeScheme.AccentFor(seed, dark));
            var rows = Palette.ForRows(sample.For(dark), accent.Color, contrast, dark);
            normal.Color = rows.Paper;
            alternate.Color = rows.Stripe;
            text.Color = rows.Text;
            message.Text = "自动生成浅色、深色和交替行配色";
            accept.IsEnabled = true;
        }
        Update(picker.Color);
        picker.ColorChanged += (_, args) =>
        {
            if (syncing) return;
            syncing = true;
            hex.Text = $"#{Palette.ToRgb(args.NewColor):X6}";
            Update(args.NewColor);
            syncing = false;
        };
        hex.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (Appearance.NormalizeColor(hex.Text) is not string value)
            {
                message.Text = "请输入六位十六进制色值，例如 #3576D3";
                accept.IsEnabled = false;
                return;
            }
            syncing = true;
            picker.Color = Palette.Rgb(_palette.Seed(value));
            Update(picker.Color);
            syncing = false;
        };
        void Apply()
        {
            if (Appearance.NormalizeColor(hex.Text) is not string value) return;
            flyout.Hide();
            Change(Draft.WithColor(value));
        }
        accept.Click += (_, _) => Apply();
        hex.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            Apply();
        };
        var previous = _dialog.DefaultButton;
        flyout.Opened += (_, _) =>
        {
            _dialog.DefaultButton = ContentDialogButton.None;
            hex.Focus(FocusState.Programmatic);
            hex.SelectAll();
        };
        flyout.Closed += (_, _) => _dialog.DefaultButton = previous;
        flyout.ShowAt(EditColor);
    }
}
