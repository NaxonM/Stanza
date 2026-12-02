// language: C#, file: UI/SmoothScroll.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Animatable ScrollViewer offset: animating the attached property drives
// ScrollToVerticalOffset on each tick — the WPF analogue of the QML contentY Behavior.
using System.Windows;
using System.Windows.Controls;

namespace Stanza.UI;

public static class SmoothScroll
{
    public static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
        "Offset", typeof(double), typeof(SmoothScroll),
        new PropertyMetadata(0.0, OnOffsetChanged));

    public static double GetOffset(DependencyObject d) => (double)d.GetValue(OffsetProperty);
    public static void SetOffset(DependencyObject d, double v) => d.SetValue(OffsetProperty, v);

    private static void OnOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv)
            sv.ScrollToVerticalOffset((double)e.NewValue);
    }
}
