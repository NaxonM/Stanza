using Stanza.Services;
using Xunit;

namespace Stanza.Tests;

public class NormalizationTests
{
    [Fact]
    public void Norm_PersianZwnj_RemainsUnchanged()
    {
        // Persian ZWNJ (U+200C)
        var persianTitle = "می\u200Cخواهم"; // "می‌خواهم"
        var normalized = MediaService.Norm(persianTitle);
        Assert.Equal("می\u200Cخواهم", normalized);

        var persianWord = "خانه\u200Cها"; // "خانه‌ها"
        Assert.Equal("خانه\u200Cها", MediaService.Norm(persianWord));
    }

    [Fact]
    public void Norm_ZwjFamilyEmoji_RemainsUnchanged()
    {
        // Family emoji with ZWJ (U+200D): 👨‍👩‍👧‍👦
        var familyEmoji = "\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466";
        var normalized = MediaService.Norm(familyEmoji);
        Assert.Equal(familyEmoji, normalized);
    }

    [Fact]
    public void Norm_ZeroWidthSpaceU200B_IsRemoved()
    {
        var input = "Track\u200BName";
        var normalized = MediaService.Norm(input);
        Assert.Equal("TrackName", normalized);
    }

    [Theory]
    [InlineData("Track\u00ADName", "TrackName")]           // Soft hyphen
    [InlineData("Track\u200EName", "TrackName")]           // LRM
    [InlineData("Track\u200FName", "TrackName")]           // RLM
    [InlineData("\uFEFFTrack Name", "Track Name")]         // BOM / zero-width no-break space
    [InlineData("Track\u202AName\u202C", "TrackName")]     // Bidi embedding & pop
    [InlineData("Track\u2060Name", "TrackName")]           // Word joiner
    public void Norm_BidiAndZeroWidthMarks_AreDeleted(string input, string expected)
    {
        Assert.Equal(expected, MediaService.Norm(input));
    }

    [Theory]
    [InlineData("Track\u2000Name", "Track Name")] // EN QUAD
    [InlineData("Track\u2003Name", "Track Name")] // EM SPACE
    [InlineData("Track\u200AName", "Track Name")] // HAIR SPACE
    [InlineData("Track\u2028Name", "Track Name")] // Line separator
    [InlineData("Track\u2029Name", "Track Name")] // Paragraph separator
    [InlineData("Track\u202FName", "Track Name")] // Narrow no-break space
    [InlineData("Track\u205FName", "Track Name")] // Medium mathematical space
    [InlineData("Track\u3000Name", "Track Name")] // Ideographic space
    [InlineData("Track\x01\x1FName", "Track Name")] // C0 controls
    public void Norm_ExoticSpacesAndControls_AreReplacedWithSpace(string input, string expected)
    {
        Assert.Equal(expected, MediaService.Norm(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("---")]
    [InlineData("...")]
    [InlineData("/|\\")]
    public void Norm_EmptyOrSeparatorOnly_ReturnsNull(string? input)
    {
        Assert.Null(MediaService.Norm(input));
    }
}
