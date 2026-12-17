using Stanza.Models;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

public class ChipLayoutTests
{
    [Fact]
    public void ComputeLayoutGeometry_DefaultCompact_ReturnsExact344x48()
    {
        var cfg = new AppConfig();
        var layout = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode: false, targetHeight: 48, hasTrackInfo: true, showLyricsPanel: true);

        Assert.False(layout.IsVertical);
        Assert.Equal(344, layout.Width);
        Assert.Equal(48, layout.Height);
        Assert.Equal(40, layout.ArtSize);
        Assert.True(layout.InfoWeight > 0 && layout.LyricsWeight > 0);
    }

    [Fact]
    public void ComputeLayoutGeometry_CustomWidths_ScalesWidthAndWeights()
    {
        var cfg = new AppConfig { maxPanelWidth = 360, maxLyricsWidth = 400 };
        var layout = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode: false, targetHeight: 48, hasTrackInfo: true, showLyricsPanel: true);

        Assert.False(layout.IsVertical);
        Assert.True(layout.Width > 500);
        Assert.Equal(48, layout.Height);
    }

    [Fact]
    public void ComputeLayoutGeometry_LyricsAndMinimalPresets_ShrinkCompactly()
    {
        var cfg = new AppConfig { maxLyricsWidth = 200, showAlbumCover = true };
        var lyricsOnly = ChipView.ComputeLayoutGeometry(cfg, false, 48, hasTrackInfo: false, showLyricsPanel: true);
        Assert.Equal(264, lyricsOnly.Width);

        cfg.showAlbumCover = false;
        var minimal = ChipView.ComputeLayoutGeometry(cfg, false, 48, hasTrackInfo: false, showLyricsPanel: true);
        Assert.Equal(214, minimal.Width);
    }

    [Fact]
    public void ComputeLayoutGeometry_VerticalKaraokeFloating_ReturnsAutoHeight()
    {
        var cfg = new AppConfig { chipOrientation = "vertical", maxPanelWidth = 180, maxLyricsWidth = 220 };
        var layout = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode: false, targetHeight: 48, hasTrackInfo: true, showLyricsPanel: true);

        Assert.True(layout.IsVertical);
        Assert.True(double.IsNaN(layout.Height));
        Assert.Equal(268, layout.Width);
    }

    [Fact]
    public void ComputeLayoutGeometry_TaskbarForcesHorizontalAndClampsArt()
    {
        var cfg = new AppConfig { chipOrientation = "vertical", albumCoverSize = 40 };
        var layout = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode: true, targetHeight: 28, hasTrackInfo: true, showLyricsPanel: true);

        Assert.False(layout.IsVertical);
        Assert.Equal(28, layout.Height);
        Assert.Equal(24, layout.ArtSize);
        Assert.Equal(328, layout.Width);

        // Width stays identical when lyrics slot is reserved during track switches
        var loading = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode: true, targetHeight: 28, hasTrackInfo: true, showLyricsPanel: cfg.showLyrics);
        Assert.Equal(layout.Width, loading.Width);
    }

    [Theory]
    [InlineData(500.0, 30.0, 260.0, 1200.0, 385.0)]
    [InlineData(20.0, 30.0, 260.0, 1200.0, 0.0)]
    [InlineData(1400.0, 30.0, 260.0, 1200.0, 1200.0)]
    public void PopupCenterScrollOffset_CentersAndClamps(double y, double h, double vp, double maxScroll, double expected)
    {
        Assert.Equal(expected, PopupWindow.CalculateCenterScrollOffset(y, h, vp, maxScroll), precision: 3);
    }

    [Theory]
    [InlineData("اون شب خیلی حمیدو حلال کنه", true)]
    [InlineData("שלום עולם", true)]
    [InlineData("Alo Khoda - Hamid Sefat", false)]
    [InlineData("", false)]
    public void IsRtlText_DetectsMajorityScript(string text, bool expected)
    {
        Assert.Equal(expected, ChipView.IsRtlText(text));
    }

    [Fact]
    public void BuildScrollPlan_RtlStartsAtNegativeOverflowAndScrollsRightToZero()
    {
        var rtl = ChipView.BuildScrollPlan(isRtl: true, containerW: 150, natW: 220, lineDuration: 5.0);
        Assert.Equal(-70, rtl.HeadX);
        Assert.Equal(0, rtl.TailX);
        Assert.Equal(150, rtl.ExitX);
        Assert.Equal(-220, rtl.EnterStartX);
        Assert.True(rtl.ReadMs >= 450);

        var ltr = ChipView.BuildScrollPlan(isRtl: false, containerW: 150, natW: 220, lineDuration: 5.0);
        Assert.Equal(0, ltr.HeadX);
        Assert.Equal(-70, ltr.TailX);
        Assert.Equal(-220, ltr.ExitX);
        Assert.Equal(150, ltr.EnterStartX);
    }

    [Theory]
    [InlineData(102, 202, 13)] // HTTOPLEFT
    [InlineData(495, 202, 14)] // HTTOPRIGHT
    [InlineData(102, 695, 16)] // HTBOTTOMLEFT
    [InlineData(495, 695, 17)] // HTBOTTOMRIGHT
    [InlineData(103, 400, 10)] // HTLEFT
    [InlineData(496, 400, 11)] // HTRIGHT
    [InlineData(250, 204, 12)] // HTTOP
    [InlineData(250, 696, 15)] // HTBOTTOM
    [InlineData(250, 400, 1)]  // HTCLIENT
    public void PopupHitTestBorder_MapsAllEdgesCornersAndClient(int x, int y, int expectedHit)
    {
        int hit = PopupWindow.HitTestBorder(x, y, left: 100, top: 200, right: 500, bottom: 700, borderPx: 8);
        Assert.Equal(expectedHit, hit);
    }

    [Theory]
    [InlineData(null, null, 1900, 1000, 380, 560)]
    [InlineData(400, 640, 1900, 1000, 380, 560)]
    [InlineData(360, 500, 1900, 1000, 380, 560)]
    [InlineData(450, 580, 1900, 1000, 450, 580)]
    [InlineData(2400, 1400, 1900, 1000, 1900, 1000)]
    [InlineData(200, 250, 1900, 1000, 320, 380)]
    public void PopupClampPopupSize_RespectsDefaultLegacyResetAndBounds(
        int? savedW, int? savedH, double maxW, double maxH, double expectedW, double expectedH)
    {
        var (w, h) = PopupWindow.ClampPopupSize(savedW, savedH, maxW, maxH);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Theory]
    [InlineData(380, true)]
    [InlineData(429, true)]
    [InlineData(430, false)]
    [InlineData(500, false)]
    public void PopupIsCompactHeightMode_TransitionsAt430(double height, bool expected)
    {
        Assert.Equal(expected, PopupWindow.IsCompactHeightMode(height));
    }

    [Theory]
    [InlineData("4c8dff", "#4C8DFF")]
    [InlineData("#1db954", "#1DB954")]
    [InlineData("bad", "#FFFFFF")]
    public void DarkColorDialogNormalizeHex_SanitizesAndUppercases(string input, string expected)
    {
        Assert.Equal(expected, DarkColorDialog.NormalizeHex(input));
    }

    [Theory]
    [InlineData(false, true, false, true, false)] // Taskbar Lyrics mode waiting/none -> stays 260px
    [InlineData(false, true, false, true, true)]  // Taskbar Lyrics mode loading -> stays 260px
    [InlineData(false, true, true, true, false)]  // Taskbar Lyrics mode active -> 260px
    public void TaskbarLyricsMode_WidthRemainsInvariantAcrossLyricStates(
        bool hasTrackInfo, bool showLyricsConfig, bool showLyricsPanel, bool isTaskbarMode, bool isLoading)
    {
        var cfg = new AppConfig
        {
            chipMode = "taskbar",
            showAlbumCover = true,
            albumCoverSize = 36,
            showTitle = false,
            showArtist = false,
            showLyrics = true,
            maxPanelWidth = 180,
            maxLyricsWidth = 200,
        };
        var (layoutTrack, layoutLyrics) = ChipView.ComputeLayoutFlags(
            hasTrackInfo, showLyricsConfig, showLyricsPanel, isTaskbarMode, isLoading);
        var layout = ChipView.ComputeLayoutGeometry(cfg, isTaskbarMode, 40, layoutTrack, layoutLyrics);

        Assert.False(layoutTrack);
        Assert.True(layoutLyrics);
        Assert.Equal(260, layout.Width);
    }

    [Fact]
    public void ComputeContextLineVisibility_GuardsTaskbarAndTightHeightsAgainstVerticalClipping()
    {
        // Floating 48px with 9.5pt context fits all 3 lines (18 + 2*12.825 = 43.65 <= 44)
        var floating = ChipView.ComputeContextLineVisibility(
            contextLines: 1, isTaskbarMode: false, isVertical: false,
            targetHeight: 48, curSlotHeight: 18, contextFontSize: 9.5,
            hasPrev: true, hasNext: true);
        Assert.Equal((true, true), floating);

        // Taskbar 40px (37px inner) cannot fit 3 lines (16 + 2*13.5 = 43 > 37), drops prev
        var taskbar40 = ChipView.ComputeContextLineVisibility(
            contextLines: 1, isTaskbarMode: true, isVertical: false,
            targetHeight: 40, curSlotHeight: 16, contextFontSize: 10,
            hasPrev: true, hasNext: true);
        Assert.Equal((false, true), taskbar40);

        // Taskbar 28px hides all context lines
        var taskbar28 = ChipView.ComputeContextLineVisibility(
            contextLines: 2, isTaskbarMode: true, isVertical: false,
            targetHeight: 28, curSlotHeight: 15, contextFontSize: 9,
            hasPrev: true, hasNext: true);
        Assert.Equal((false, false), taskbar28);

        // Vertical mode always allows both context lines when enabled
        var vertical = ChipView.ComputeContextLineVisibility(
            contextLines: 1, isTaskbarMode: false, isVertical: true,
            targetHeight: 48, curSlotHeight: 18, contextFontSize: 10,
            hasPrev: true, hasNext: true);
        Assert.Equal((true, true), vertical);

        // Tall expanded floating horizontal chip (160px) fits both adjacent context lines even with 24pt font
        var tallFloating = ChipView.ComputeContextLineVisibility(
            contextLines: 1, isTaskbarMode: false, isVertical: false,
            targetHeight: 160, curSlotHeight: 33, contextFontSize: 14,
            hasPrev: true, hasNext: true);
        Assert.Equal((true, true), tallFloating);
    }

    [Fact]
    public void ComputeResizedCaps_ScalesHorizontalAndVerticalModesWithinBounds()
    {
        var horiz = new AppConfig { chipOrientation = "horizontal", maxPanelWidth = 180, maxLyricsWidth = 200 };
        var (p1, l1) = ChipView.ComputeResizedCaps(horiz, hasTrackInfo: true, showLyricsPanel: true, 180, 200, 100);
        Assert.True(p1 > 180 && l1 > 200);

        var (p2, l2) = ChipView.ComputeResizedCaps(horiz, hasTrackInfo: false, showLyricsPanel: true, 180, 200, -500);
        Assert.Equal(180, p2);
        Assert.Equal(60, l2);

        var vert = new AppConfig { chipOrientation = "vertical", maxPanelWidth = 180, maxLyricsWidth = 200 };
        var (vp, vl) = ChipView.ComputeResizedCaps(vert, hasTrackInfo: true, showLyricsPanel: true, 180, 200, 120);
        Assert.Equal(320, vp);
        Assert.Equal(320, vl);

        var (vpMax, vlMax) = ChipView.ComputeResizedCaps(vert, hasTrackInfo: true, showLyricsPanel: true, 500, 500, 500);
        Assert.Equal(592, vpMax);
        Assert.Equal(592, vlMax);

        Assert.Equal(180, ChipView.ComputeResizedHeight(vert, 110, 70));
        Assert.Equal(72, ChipView.ComputeResizedHeight(vert, 110, -200));
        Assert.Equal(480, ChipView.ComputeResizedHeight(horiz, 48, 800));
        Assert.Equal(48, ChipView.ComputeResizedHeight(horiz, 48, -50));

        var tallVert = new AppConfig { chipOrientation = "vertical", chipHeight = 180 };
        var tallLayout = ChipView.ComputeLayoutGeometry(tallVert, isTaskbarMode: false, 48, hasTrackInfo: true, showLyricsPanel: true);
        Assert.Equal(180, tallLayout.Height);

        Assert.Equal(0, ChipView.ComputeExtraContextPairs(double.NaN, 48, 18, 10, isVertical: true, isTaskbarMode: false));
        Assert.Equal(0, ChipView.ComputeExtraContextPairs(220, 48, 18, 10, isVertical: true, isTaskbarMode: true));
        Assert.True(ChipView.ComputeExtraContextPairs(320, 60, 18, 10, isVertical: true, isTaskbarMode: false) >= 4);

        Assert.True(ChipWindow.ShouldChipBeTopmost(new AppConfig { chipMode = "floating", alwaysOnTop = true }));
        Assert.False(ChipWindow.ShouldChipBeTopmost(new AppConfig { chipMode = "floating", alwaysOnTop = false }));
        Assert.True(ChipWindow.ShouldChipBeTopmost(new AppConfig { chipMode = "taskbar", alwaysOnTop = false }));

        Assert.True(ChipWindow.ShouldChipBeClickThrough(new AppConfig { chipMode = "floating", clickThrough = true }));
        Assert.False(ChipWindow.ShouldChipBeClickThrough(new AppConfig { chipMode = "floating", clickThrough = false }));
        Assert.False(ChipWindow.ShouldChipBeClickThrough(new AppConfig { chipMode = "taskbar", clickThrough = true }));

        var isolated = new AppConfig
        {
            maxPanelWidth = 180,
            maxLyricsWidth = 200,
            floatingPanelWidth = 340,
            floatingLyricsWidth = 360,
            chipHeight = 200,
        };
        var tbLayout = ChipView.ComputeLayoutGeometry(isolated, isTaskbarMode: true, targetHeight: 48, hasTrackInfo: true, showLyricsPanel: true);
        var flLayout = ChipView.ComputeLayoutGeometry(isolated, isTaskbarMode: false, targetHeight: 48, hasTrackInfo: true, showLyricsPanel: true);
        Assert.Equal(48, tbLayout.Height);
        Assert.True(flLayout.Width > tbLayout.Width);
        Assert.Equal(200, flLayout.Height);
    }
}
