// language: C#, file: Services/ArtworkPaletteService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Byte-level port of ArtworkPalette.qml: 18 hue buckets weighted s²·v, luminance window
// (0.12..0.92) for the fallback average, saturation clamped 0.55..0.86, value clamped
// 0.56..0.78, contrast threshold 0.62. Same numbers → same accents as the Plasma build.
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Stanza.Services;

public static class ArtworkPalette
{
    public static Color ExtractAccent(BitmapSource bmp)
    {
        if (bmp == null) return default;
        return Compute(bmp);
    }

    private static Color Compute(BitmapSource src)
    {
        try
        {
            // Downscale to 32×32 like the QML Canvas sampler.
            var small = new TransformedBitmap(src,
                new ScaleTransform(32.0 / src.PixelWidth, 32.0 / src.PixelHeight));
            small.Freeze();

            var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            converted.Freeze();

            var stride = converted.PixelWidth * 4;
            var pixels = new byte[stride * converted.PixelHeight];
            converted.CopyPixels(pixels, stride, 0);

            var buckets = new (double w, double r, double g, double b)[18];
            double fallbackW = 0, fR = 0, fG = 0, fB = 0;

            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                double a = pixels[i + 3];
                if (a < 180) continue;
                double r = pixels[i + 2] / 255.0;   // BGRA byte order
                double g = pixels[i + 1] / 255.0;
                double b = pixels[i] / 255.0;

                var (h, s, v) = RgbToHsv(r, g, b);
                double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                if (lum > 0.12 && lum < 0.92)
                {
                    fallbackW += 1;
                    fR += r; fG += g; fB += b;
                }
                if (s < 0.18 || v < 0.16 || v > 0.96) continue;
                int bi = Math.Min(17, (int)(h * 18));
                double w = s * s * v;
                buckets[bi] = (buckets[bi].w + w, buckets[bi].r + r * w,
                               buckets[bi].g + g * w, buckets[bi].b + b * w);
            }

            double r2, g2, b2;
            int best = -1; double bestW = 0;
            for (int i = 0; i < buckets.Length; i++)
                if (buckets[i].w > bestW) { bestW = buckets[i].w; best = i; }

            if (best >= 0 && bestW > 0)
            {
                r2 = buckets[best].r / bestW;
                g2 = buckets[best].g / bestW;
                b2 = buckets[best].b / bestW;
            }
            else if (fallbackW > 0)
            {
                r2 = fR / fallbackW; g2 = fG / fallbackW; b2 = fB / fallbackW;
            }
            else return default;

            var (h2, s2, v2) = RgbToHsv(r2, g2, b2);
            s2 = Math.Clamp(s2 * 1.28, 0.55, 0.86);
            v2 = v2 < 0.45 ? 0.62 : Math.Clamp(v2, 0.56, 0.78);
            return HsvToColor(h2, s2, v2);
        }
        catch
        {
            return default;
        }
    }

    public static Color ContrastOn(Color c)
    {
        double lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
        return lum > 0.62 ? Color.FromRgb(0x1A, 0x14, 0x24) : Colors.White;
    }

    public static (double h, double s, double v) RgbToHsv(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double h = 0;
        if (d > 0.0001)
        {
            if (max == r) h = ((g - b) / d) % 6;
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
            if (h < 0) h += 1;
        }
        double s = max == 0 ? 0 : d / max;
        return (h, s, max);
    }

    public static Color HsvToColor(double h, double s, double v)
    {
        int i = (int)Math.Floor(h * 6);
        double f = h * 6 - i;
        double p = v * (1 - s);
        double q = v * (1 - f * s);
        double t = v * (1 - (1 - f) * s);
        double r, g, b;
        switch (((i % 6) + 6) % 6)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }
}
