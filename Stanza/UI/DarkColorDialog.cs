// language: C#, file: UI/DarkColorDialog.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Dark-themed swatch + hex color picker modal replacing the light WinForms ColorDialog.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Stanza.UI;

public static class DarkColorDialog
{
    private static readonly string[] Swatches =
    [
        "#FFFFFF", "#E9EAF0", "#B8BCC8", "#9AA0B4", "#6C7289", "#2B66E6",
        "#4C8DFF", "#1DB954", "#34D399", "#FACC15", "#FB923C", "#F87171",
        "#EC4899", "#A855F7", "#38BDF8", "#2DD4BF", "#F43F5E", "#C084FC"
    ];

    public static bool TryPick(Window owner, string currentHex, out string chosenHex)
    {
        var dialog = CreateDialog(owner, currentHex, out var getAccepted, out var getResultHex);
        dialog.ShowDialog();
        chosenHex = getResultHex();
        return getAccepted();
    }

    public static Window CreateDialog(Window owner, string currentHex, out Func<bool> getAccepted, out Func<string> getResultHex)
    {
        string resultHex = NormalizeHex(currentHex);
        bool accepted = false;
        getAccepted = () => accepted;
        getResultHex = () => resultHex;

        var win = new Window
        {
            Title = "Choose Colour",
            Width = 310,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
        };

        var root = new StackPanel { Margin = new Thickness(16) };

        var header = new TextBlock
        {
            Text = "Pick colour",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF0)),
            Margin = new Thickness(0, 0, 0, 12),
        };
        root.Children.Add(header);

        var preview = new Border
        {
            Width = 34,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Background = TryParseBrush(resultHex),
        };

        var hexBox = new TextBox
        {
            Name = "hexBox",
            Text = resultHex,
            Width = 110,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas, monospace"),
        };

        var btnCancel = new Button
        {
            Name = "btnCancel",
            Content = "Cancel",
            Style = (Style)Application.Current.Resources["FlatButton"],
            Margin = new Thickness(0, 0, 8, 0),
        };
        btnCancel.Click += (_, _) => win.Close();

        var btnApply = new Button
        {
            Name = "btnApply",
            Content = "Apply",
            Style = (Style)Application.Current.Resources["FlatButton"],
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x66, 0xE6)),
            Foreground = Brushes.White,
        };
        btnApply.Click += (_, _) =>
        {
            accepted = true;
            win.Close();
        };

        var invalidBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        hexBox.TextChanged += (_, _) =>
        {
            var t = (hexBox.Text ?? "").Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            bool valid = IsValidHex(t);
            btnApply.IsEnabled = valid;
            if (valid)
            {
                resultHex = t.ToUpperInvariant();
                preview.Background = TryParseBrush(resultHex);
                hexBox.ClearValue(Control.BorderBrushProperty);
                hexBox.ClearValue(Control.ForegroundProperty);
                hexBox.ToolTip = null;
            }
            else
            {
                hexBox.BorderBrush = invalidBrush;
                hexBox.Foreground = invalidBrush;
                hexBox.ToolTip = "Enter #RRGGBB or #AARRGGBB";
            }
        };

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        topRow.Children.Add(preview);
        topRow.Children.Add(hexBox);
        root.Children.Add(topRow);

        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 6,
            Margin = new Thickness(0, 0, 0, 14),
        };
        foreach (var hex in Swatches)
        {
            string h = hex;
            var btn = new Button
            {
                Width = 36,
                Height = 28,
                Margin = new Thickness(3),
                Cursor = Cursors.Hand,
                Focusable = true,
                FocusVisualStyle = null,
                ToolTip = h,
                Background = TryParseBrush(h),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
            };
            btn.Template = CreateSwatchTemplate();
            btn.Click += (_, _) =>
            {
                resultHex = h;
                hexBox.Text = h;
                preview.Background = TryParseBrush(h);
            };
            grid.Children.Add(btn);
        }
        root.Children.Add(grid);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Children.Add(btnCancel);
        actions.Children.Add(btnApply);
        root.Children.Add(actions);

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1C, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = root,
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && ShouldDragFromSource(e.Source))
                win.DragMove();
        };

        win.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) win.Close();
            else if (e.Key == Key.Enter && btnApply.IsEnabled)
            {
                accepted = true;
                win.Close();
            }
        };
        win.Content = card;
        return win;
    }

    public static bool ShouldDragFromSource(object source) => source is not (TextBox or Button);

    private static ControlTemplate CreateSwatchTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var tpl = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var focusTrigger = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focusTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.White));
        focusTrigger.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2)));
        tpl.Triggers.Add(focusTrigger);
        return tpl;
    }

    public static string NormalizeHex(string raw)
    {
        var s = (raw ?? "").Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        return IsValidHex(s) ? s.ToUpperInvariant() : "#FFFFFF";
    }

    private static bool IsValidHex(string s)
    {
        if (s.Length is not (7 or 9)) return false;
        for (int i = 1; i < s.Length; i++)
        {
            char ch = s[i];
            bool ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static SolidColorBrush TryParseBrush(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return Brushes.White; }
    }
}
