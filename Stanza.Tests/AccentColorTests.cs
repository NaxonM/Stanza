using System.Windows.Media;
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
}
