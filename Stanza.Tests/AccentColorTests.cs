using System.Windows.Media;
using System.Windows.Media.Imaging;
using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class AccentColorTests
{
    [Fact]
    public void AbgrToColor_DefaultWindowsBlue_ConvertsCorrectly()
    {
        // Windows default blue in ABGR registry format: 0xFFD47800
        // Expected RGB: (0, 120, 212) -> #0078D4
        uint registryVal = 0xFFD47800;
        Color c = App.AbgrToColor(registryVal);

        Assert.Equal(0, c.R);
        Assert.Equal(120, c.G);
        Assert.Equal(212, c.B);
    }

    [Fact]
    public void AbgrToColor_SignedInt_ConvertsCorrectly()
    {
        int registryVal = unchecked((int)0xFFD47800);
        Color c = App.AbgrToColor(registryVal);

        Assert.Equal(0, c.R);
        Assert.Equal(120, c.G);
        Assert.Equal(212, c.B);
    }

    [Theory]
    [InlineData(0x000000FFu, 255, 0, 0)]     // Red in ABGR
    [InlineData(0x0000FF00u, 0, 255, 0)]     // Green in ABGR
    [InlineData(0x00FF0000u, 0, 0, 255)]     // Blue in ABGR
    [InlineData(0x00FFFFFFu, 255, 255, 255)] // White in ABGR
    [InlineData(0x00000000u, 0, 0, 0)]       // Black in ABGR
    public void AbgrToColor_VariousChannels_ConvertCorrectly(uint abgr, byte expectedR, byte expectedG, byte expectedB)
    {
        Color c = App.AbgrToColor(abgr);
        Assert.Equal(expectedR, c.R);
        Assert.Equal(expectedG, c.G);
        Assert.Equal(expectedB, c.B);
    }

    [Fact]
    public void EnsureReadableOn_EnforcesContrastOnBothDarkAndLightBackgrounds()
    {
        var darkBg = Color.FromRgb(0x14, 0x15, 0x1B);
        var lightBg = Color.FromRgb(0xF3, 0xF3, 0xF3);

        var muddyBrown = Color.FromRgb(0x8C, 0x5A, 0x32);
        var darkBlue = Color.FromRgb(0x1E, 0x3A, 0x8A);
        var pastelCyan = Color.FromRgb(0x7C, 0xE0, 0xF5);
        var brightYellow = Color.FromRgb(0xFA, 0xE0, 0x50);

        Assert.True(ArtworkPalette.ContrastRatio(ArtworkPalette.EnsureReadableOn(muddyBrown, darkBg, 5.2), darkBg) >= 5.2);
        Assert.True(ArtworkPalette.ContrastRatio(ArtworkPalette.EnsureReadableOn(darkBlue, darkBg, 5.2), darkBg) >= 5.2);
        Assert.True(ArtworkPalette.ContrastRatio(ArtworkPalette.EnsureReadableOn(pastelCyan, lightBg, 5.2), lightBg) >= 5.2);
        Assert.True(ArtworkPalette.ContrastRatio(ArtworkPalette.EnsureReadableOn(brightYellow, lightBg, 5.2), lightBg) >= 5.2);
    }

    [Fact]
    public void ExtractAccent_PrefersDominantBlueOverSmallWarmPatch()
    {
        // 32x32 image: 75% steel-blue (hue ~205°), 25% warm tan
        int w = 32, h = 32;
        byte[] pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool isWarm = y >= 24;
                pixels[i + 0] = isWarm ? (byte)70 : (byte)165;  // B
                pixels[i + 1] = isWarm ? (byte)125 : (byte)130; // G
                pixels[i + 2] = isWarm ? (byte)175 : (byte)85;  // R
                pixels[i + 3] = 255;                            // A
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();

        Color accent = ArtworkPalette.ExtractAccent(bmp);
        Assert.True(accent.B > accent.R, $"Expected dominant blue accent (B > R), got R={accent.R}, G={accent.G}, B={accent.B}");
    }
}
