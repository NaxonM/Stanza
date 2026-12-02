// language: C#, file: UI/MarqueeText.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Port of MarqueeLabel.qml: two drifting copies when text overflows, RTL detection by
// character ranges (0x0590-0x08FF vs latin), speed = max(3500ms, travel*22), pause on hover.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Stanza.UI;

public class MarqueeText : Grid
{
    private readonly TextBlock _a = new()
    {
        TextTrimming = TextTrimming.None,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _b = new()
    {
        TextTrimming = TextTrimming.None,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };
    private readonly TranslateTransform _ta = new();
    private readonly TranslateTransform _tb = new();
    private AnimationClock _clock;
    private AnimationClock _clockB;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(MarqueeText),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure, OnTextChanged));
    public static readonly DependencyProperty PausedProperty = DependencyProperty.Register(
        nameof(Paused), typeof(bool), typeof(MarqueeText), new PropertyMetadata(false, OnPauseChanged));
    public static readonly DependencyProperty FontSizeProperty = TextBlock.FontSizeProperty.AddOwner(
        typeof(MarqueeText), new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.Inherits, OnFontChanged));
    public static readonly DependencyProperty FontFamilyProperty = TextBlock.FontFamilyProperty.AddOwner(
        typeof(MarqueeText), new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.Inherits, OnFontChanged));
    public static readonly DependencyProperty FontWeightProperty = TextBlock.FontWeightProperty.AddOwner(
        typeof(MarqueeText), new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.Inherits, OnFontChanged));
    public static readonly DependencyProperty ForegroundProperty = TextBlock.ForegroundProperty.AddOwner(
        typeof(MarqueeText), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits, OnFontChanged));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public bool Paused { get => (bool)GetValue(PausedProperty); set => SetValue(PausedProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public FontFamily FontFamily { get => (FontFamily)GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public double Gap { get; set; } = 40;

    public MarqueeText()
    {
        ClipToBounds = true;
        _a.RenderTransform = _ta;
        _b.RenderTransform = _tb;
        Children.Add(_a);
        Children.Add(_b);
        SizeChanged += (_, _) => RestartDrift();
    }

    public static readonly DependencyProperty TextShadowProperty = DependencyProperty.Register(
        nameof(TextShadow), typeof(bool), typeof(MarqueeText),
        new PropertyMetadata(false, OnFontChanged));

    /// Subtle black drop shadow — keeps unbacked text readable on light taskbars.
    public bool TextShadow
    {
        get => (bool)GetValue(TextShadowProperty);
        set => SetValue(TextShadowProperty, value);
    }

    private static readonly System.Windows.Media.Effects.Effect ShadowFx =
        new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 3,
            ShadowDepth = 1,
            Opacity = 0.85,
        };

    private static void OnFontChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var m = (MarqueeText)d;
        foreach (var tb in new[] { m._a, m._b })
        {
            tb.FontSize = m.FontSize;
            tb.FontFamily = m.FontFamily;
            tb.FontWeight = m.FontWeight;
            tb.Foreground = m.Foreground;
            tb.Effect = m.TextShadow ? ShadowFx : null;
        }
        m.InvalidateMeasure();
        m.RestartDrift();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var m = (MarqueeText)d;
        string val = (string)e.NewValue ?? "";
        m._a.Text = val;
        m._b.Text = val;
        m.ApplyTextDirection();
        m.InvalidateMeasure();
        m.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => m.RestartDrift());
    }

    private static void OnPauseChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var m = (MarqueeText)d;
        if ((bool)e.NewValue)
        {
            m._clock?.Controller?.Pause();
            m._clockB?.Controller?.Pause();
        }
        else
        {
            m._clock?.Controller?.Resume();
            m._clockB?.Controller?.Resume();
        }
    }

    private void ApplyTextDirection()
    {
        var dir = IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _a.FlowDirection = dir;
        _b.FlowDirection = dir;
    }

    private bool Overflows => _a.DesiredSize.Width > ActualWidth + 1 && ActualWidth > 8;

    private bool IsRtl
    {
        get
        {
            // Port of MarqueeLabel.qml: mixed titles never flip the whole marquee —
            // decide by majority of RTL vs latin code points.
            string t = Text ?? "";
            int rtl = 0, ltr = 0;
            foreach (var c in t)
            {
                int u = c;
                if (u >= 0x0590 && u <= 0x08FF) rtl++;
                else if ((u >= 0x41 && u <= 0x5A) || (u >= 0x61 && u <= 0x7A) || (u >= 0xC0 && u <= 0x24F)) ltr++;
            }
            return rtl > ltr;
        }
    }

    private double Travel => _a.DesiredSize.Width + Gap;

    private void RestartDrift()
    {
        _clock?.Controller?.Stop();
        _clock = null;
        _clockB?.Controller?.Stop();
        _clockB = null;
        _ta.ApplyAnimationClock(TranslateTransform.XProperty, null);
        _tb.ApplyAnimationClock(TranslateTransform.XProperty, null);
        _ta.X = 0;
        _tb.X = 0;
        _b.Visibility = Visibility.Collapsed;

        ApplyTextDirection();

        if (ActualWidth <= 8) return;
        var overflow = _a.DesiredSize.Width > ActualWidth + 1;
        if (!overflow) return;

        var travel = Travel;
        var rtl = IsRtl;
        double duration = Math.Max(3500, travel * 22);

        _b.Visibility = Visibility.Visible;

        var animA = new DoubleAnimation
        {
            From = 0,
            To = rtl ? travel : -travel,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        var animB = new DoubleAnimation
        {
            From = rtl ? -travel : travel,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        _clock = animA.CreateClock();
        _clockB = animB.CreateClock();
        _ta.ApplyAnimationClock(TranslateTransform.XProperty, _clock);
        _tb.ApplyAnimationClock(TranslateTransform.XProperty, _clockB);
        if (Paused)
        {
            _clock.Controller?.Pause();
            _clockB.Controller?.Pause();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _a.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // The control itself is width-constrained by its parent; content drifts inside.
        var natural = _a.DesiredSize.Width;
        var h = Math.Max(_a.DesiredSize.Height, _b.DesiredSize.Height);
        return new Size(Math.Min(natural, double.IsInfinity(availableSize.Width) ? natural : availableSize.Width), h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        bool rtl = IsRtl;
        var restart = Math.Abs(_lastW - finalSize.Width) > 0.5
            || Math.Abs(_lastNaturalW - _a.DesiredSize.Width) > 0.5
            || rtl != _lastRtl;
        _lastW = finalSize.Width;
        _lastNaturalW = _a.DesiredSize.Width;
        _lastRtl = rtl;
        double ax = rtl ? finalSize.Width - _a.DesiredSize.Width : 0;
        double bx = rtl ? finalSize.Width - _b.DesiredSize.Width : 0;
        _a.Arrange(new Rect(ax, 0, _a.DesiredSize.Width, finalSize.Height));
        _b.Arrange(new Rect(bx, 0, _b.DesiredSize.Width, finalSize.Height));
        if (restart) RestartDrift();
        return finalSize;
    }
    private double _lastW = -1;
    private double _lastNaturalW = -1;
    private bool _lastRtl;
}
