// language: C#, file: Services/SliderFillConverter.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Accent fill width for slider tracks: (Value-Minimum)/(Maximum-Minimum) × track width.
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Stanza.Services;

public class SliderFillConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            double value = System.Convert.ToDouble(values[0], CultureInfo.InvariantCulture);
            double min = System.Convert.ToDouble(values[1], CultureInfo.InvariantCulture);
            double max = Math.Max(min + 0.001, System.Convert.ToDouble(values[2], CultureInfo.InvariantCulture));
            double trackW = System.Convert.ToDouble(values[3], CultureInfo.InvariantCulture);
            double ratio = Math.Clamp((value - min) / (max - min), 0.0, 1.0);
            return Math.Max(0, trackW * ratio);
        }
        catch { return 0.0; }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
