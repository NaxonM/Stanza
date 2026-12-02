// language: C#, file: ScreenHelperTests.cs, runtime: .NET 9, target: Windows 10/11 x64
using System.Windows;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

public class ScreenHelperTests
{
    private static readonly Rect PrimaryMonitorWa = new(0, 0, 1920, 1040);
    private static readonly Rect SecondaryRightMonitorWa = new(1920, 0, 1920, 1080);
    private static readonly Rect SecondaryLeftMonitorWa = new(-1920, 0, 1920, 1080);

    [Fact]
    public void IntersectsAnyDip_WhenRectInsideScreen_ReturnsTrue()
    {
        var screens = new[] { PrimaryMonitorWa, SecondaryRightMonitorWa };
        var target = new Rect(100, 100, 200, 40);

        Assert.True(ScreenHelper.IntersectsAnyDip(screens, target));
    }

    [Fact]
    public void IntersectsAnyDip_WhenRectOnSecondaryScreen_ReturnsTrue()
    {
        var screens = new[] { PrimaryMonitorWa, SecondaryRightMonitorWa };
        var target = new Rect(2500, 200, 200, 40);

        Assert.True(ScreenHelper.IntersectsAnyDip(screens, target));
    }

    [Fact]
    public void IntersectsAnyDip_WhenRectCompletelyOffScreen_ReturnsFalse()
    {
        var screens = new[] { PrimaryMonitorWa, SecondaryRightMonitorWa };
        // Off to the far left
        var targetLeft = new Rect(-500, 200, 200, 40);
        // Off to the far right
        var targetRight = new Rect(5000, 200, 200, 40);
        // Off to the bottom
        var targetBottom = new Rect(500, 2000, 200, 40);

        Assert.False(ScreenHelper.IntersectsAnyDip(screens, targetLeft));
        Assert.False(ScreenHelper.IntersectsAnyDip(screens, targetRight));
        Assert.False(ScreenHelper.IntersectsAnyDip(screens, targetBottom));
    }

    [Fact]
    public void SnapToEdges_PrimaryScreen_SnapsToEdgesWhenClose()
    {
        var wa = PrimaryMonitorWa;

        // Near top (Top < 18) -> snaps to Top = 2
        var (l1, t1) = ScreenHelper.SnapToEdges(wa, 500, 10, 200, 40);
        Assert.Equal(500, l1);
        Assert.Equal(2, t1);

        // Near left (Left < 18) -> snaps to Left = 2
        var (l2, t2) = ScreenHelper.SnapToEdges(wa, 5, 200, 200, 40);
        Assert.Equal(2, l2);
        Assert.Equal(200, t2);

        // Near right (Left + width > 1920 - 18 = 1902) -> snaps to 1920 - 200 - 2 = 1718
        var (l3, t3) = ScreenHelper.SnapToEdges(wa, 1710, 200, 200, 40);
        Assert.Equal(1718, l3);
        Assert.Equal(200, t3);

        // Near bottom (Top + height > 1040 - 18 = 1022) -> snaps to 1040 - 40 - 2 = 998
        var (l4, t4) = ScreenHelper.SnapToEdges(wa, 500, 1020, 200, 40);
        Assert.Equal(500, l4);
        Assert.Equal(998, t4);
    }

    [Fact]
    public void SnapToEdges_SecondaryScreenRight_SnapsToSecondaryEdges()
    {
        var wa = SecondaryRightMonitorWa; // Left: 1920, Top: 0, Width: 1920, Height: 1080 -> Right: 3840

        // Near secondary left (Left < 1920 + 18) -> snaps to 1920 + 2 = 1922
        var (l1, t1) = ScreenHelper.SnapToEdges(wa, 1925, 200, 200, 40);
        Assert.Equal(1922, l1);
        Assert.Equal(200, t1);

        // Near secondary right (Left + width > 3840 - 18 = 3822) -> snaps to 3840 - 200 - 2 = 3638
        var (l2, t2) = ScreenHelper.SnapToEdges(wa, 3630, 200, 200, 40);
        Assert.Equal(3638, l2);
        Assert.Equal(200, t2);

        // In the middle of secondary screen (e.g. 2500) -> does not snap to primary or secondary
        var (l3, t3) = ScreenHelper.SnapToEdges(wa, 2500, 200, 200, 40);
        Assert.Equal(2500, l3);
        Assert.Equal(200, t3);
    }

    [Fact]
    public void SnapToEdges_SecondaryScreenLeft_SnapsToSecondaryEdges()
    {
        var wa = SecondaryLeftMonitorWa; // Left: -1920, Top: 0, Width: 1920, Height: 1080 -> Right: 0

        // Near secondary left (Left < -1920 + 18 = -1902) -> snaps to -1920 + 2 = -1918
        var (l1, t1) = ScreenHelper.SnapToEdges(wa, -1915, 200, 200, 40);
        Assert.Equal(-1918, l1);
        Assert.Equal(200, t1);

        // Near secondary right (Left + width > 0 - 18 = -18) -> snaps to 0 - 200 - 2 = -202
        var (l2, t2) = ScreenHelper.SnapToEdges(wa, -210, 200, 200, 40);
        Assert.Equal(-202, l2);
        Assert.Equal(200, t2);
    }

    [Fact]
    public void CalculatePositionNear_PrimaryScreen_NormalPlacement()
    {
        var wa = PrimaryMonitorWa;
        var anchor = new Rect(200, 100, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // Opens to the right of anchor: 200 + 150 + 8 = 358
        Assert.Equal(358, left);
        // Opens slightly below anchor top: 100 - 4 = 96
        Assert.Equal(96, top);
    }

    [Fact]
    public void CalculatePositionNear_NearRightEdge_FlipsToLeftOfAnchor()
    {
        var wa = PrimaryMonitorWa; // Right: 1920
        var anchor = new Rect(1700, 100, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // 1700 + 150 + 8 + 320 = 2178 > 1916 -> flips to left: 1700 - 320 - 8 = 1372
        Assert.Equal(1372, left);
        Assert.Equal(96, top);
    }

    [Fact]
    public void CalculatePositionNear_NearBottom_FlipsAboveAnchor()
    {
        var wa = PrimaryMonitorWa; // Height: 1040, nearBottom threshold: 1040 * 0.62 = 644.8
        var anchor = new Rect(200, 950, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // Centers horizontally over anchor: 200 + (150 - 320) / 2 = 115
        Assert.Equal(115, left);
        // Opens above anchor: 950 - 480 - 6 = 464
        Assert.Equal(464, top);
    }

    [Fact]
    public void CalculatePositionNear_SecondaryScreenRight_StaysWithinSecondaryBounds()
    {
        var wa = SecondaryRightMonitorWa; // Left: 1920, Right: 3840
        var anchor = new Rect(2100, 100, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // Opens to the right of anchor: 2100 + 150 + 8 = 2258
        Assert.Equal(2258, left);
        Assert.Equal(96, top);
    }

    [Fact]
    public void CalculatePositionNear_SecondaryScreenRight_NearRightEdge_FlipsLeft()
    {
        var wa = SecondaryRightMonitorWa; // Left: 1920, Right: 3840
        var anchor = new Rect(3600, 100, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // Flips to left: 3600 - 320 - 8 = 3272
        Assert.Equal(3272, left);
        Assert.Equal(96, top);
    }

    [Fact]
    public void CalculatePositionNear_SecondaryScreenLeft_StaysWithinSecondaryBounds()
    {
        var wa = SecondaryLeftMonitorWa; // Left: -1920, Right: 0
        var anchor = new Rect(-1000, 100, 150, 40);
        double popupW = 320;
        double popupH = 480;

        var (left, top) = ScreenHelper.CalculatePositionNear(wa, anchor, popupW, popupH);

        // Opens to the right: -1000 + 150 + 8 = -842
        Assert.Equal(-842, left);
        Assert.Equal(96, top);
    }

    [Fact]
    public void PhysicalWorkingAreaToDip_MixedDpi_ConvertsEachMonitorWithOwnScale()
    {
        // Primary: 3840x2080 physical at 200% DPI -> 1920x1040 DIP
        var primaryDip = ScreenHelper.PhysicalWorkingAreaToDip(
            new System.Drawing.Rectangle(0, 0, 3840, 2080), 2.0, 2.0);
        // Secondary on right: 3840..5760 physical at 100% DPI -> 3840..5760 DIP
        var secondaryDip = ScreenHelper.PhysicalWorkingAreaToDip(
            new System.Drawing.Rectangle(3840, 0, 1920, 1080), 1.0, 1.0);

        Assert.Equal(new Rect(0, 0, 1920, 1040), primaryDip);
        Assert.Equal(new Rect(3840, 0, 1920, 1080), secondaryDip);

        // Saved chip position on 100% secondary monitor remains valid regardless of primary DPI
        var savedOnSecondary = new Rect(4100, 120, 344, 48);
        Assert.True(ScreenHelper.IntersectsAnyDip(new[] { primaryDip, secondaryDip }, savedOnSecondary));
    }

    [Fact]
    public void GetDpiScaleForPhysicalRect_EmptyRect_FallsBackToUnity()
    {
        var (sx, sy) = ScreenHelper.GetDpiScaleForPhysicalRect(Rect.Empty);
        Assert.Equal(1.0, sx);
        Assert.Equal(1.0, sy);
    }
}
