// language: C#, file: UI/AlbumArtBox.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Port of AlbumArt.qml: rounded album art with optional progress bar on the bottom edge
// (progressPlacement == "cover"), fallback music-note glyph when no artwork is available.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Stanza.Services;

namespace Stanza.UI;

public class AlbumArtBox : Border
{
    private readonly Image _img = new()
    {
        Stretch = Stretch.UniformToFill,
        Opacity = 0,
    };
    private readonly Grid _innerGrid = new();
    private readonly Grid _noteWrap = new();
    private readonly Path _note;
    private readonly Border _progressTrack;
    private readonly Border _progressFill;
    private double _lastRatio;

    public bool ShowProgress { get; set; } = true;

    public AlbumArtBox()
    {
        CornerRadius = new CornerRadius(8);
        ClipToBounds = true;
        Background = new SolidColorBrush(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.HighQuality);

        _note = new Path
        {
            Data = (Geometry)Application.Current.Resources["IcNote"],
            Stroke = new SolidColorBrush(Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        var noteCanvas = new Canvas { Width = 24, Height = 24 };
        noteCanvas.Children.Add(_note);
        _noteWrap.Children.Add(new Viewbox
        {
            Width = 20,
            Height = 20,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = noteCanvas,
        });

        _progressTrack = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Color.FromArgb(0x88, 0, 0, 0)),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(2),
            ClipToBounds = true,
            Visibility = Visibility.Collapsed,
        };
        _progressFill = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0),
        };
        _progressTrack.Child = _progressFill;

        _innerGrid.Children.Add(_img);
        _innerGrid.Children.Add(_noteWrap);
        _innerGrid.Children.Add(_progressTrack);
        Child = _innerGrid;

        _innerGrid.SizeChanged += (_, _) => UpdateClip();
        SizeChanged += (_, _) =>
        {
            UpdateClip();
            if (_progressTrack.Visibility == Visibility.Visible)
            {
                var ratio = Math.Clamp(_lastRatio, 0, 1);
                _progressFill.Width = Math.Max(0, (ActualWidth - 4) * ratio);
            }
        };
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == CornerRadiusProperty)
            UpdateClip();
    }

    private void UpdateClip()
    {
        double w = _innerGrid.ActualWidth;
        double h = _innerGrid.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = Math.Max(0, CornerRadius.TopLeft);
        _innerGrid.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }

    public void SetArtwork(ImageSource art, Color accent)
    {
        if (art != null)
        {
            _img.Source = art;
            _img.Opacity = 1;
            _noteWrap.Visibility = Visibility.Collapsed;
        }
        else
        {
            _img.Source = null;
            _img.Opacity = 0;
            _noteWrap.Visibility = Visibility.Visible;
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
            };
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, accent.R, accent.G, accent.B), 0.0));
            grad.GradientStops.Add(new GradientStop(Color.FromRgb(0x1E, 0x22, 0x30), 1.0));
            Background = grad;
        }
        _progressFill.Background = new SolidColorBrush(accent);
    }

    public void UpdateProgress(double ratio, bool visible)
    {
        _lastRatio = ratio;
        _progressTrack.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        ratio = Math.Clamp(ratio, 0, 1);
        var w = Math.Max(0, (ActualWidth - 4) * ratio);
        _progressFill.Width = w;
    }
}
