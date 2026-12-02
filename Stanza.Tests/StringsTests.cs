// language: C#, file: StringsTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using Xunit;
using Stanza.Models;

namespace Stanza.Tests;

public class StringsTests
{
    [Fact]
    public void MenuStrings_ArePopulatedInStringsCatalog()
    {
        Assert.Equal("Show album art", Strings.ShowAlbumArt);
        Assert.Equal("Show artist name", Strings.ShowArtistName);
        Assert.Equal("Blend into taskbar", Strings.BlendIntoTaskbar);
        Assert.Equal("Auto-fit placement", Strings.AutoFitPlacement);
    }
}
