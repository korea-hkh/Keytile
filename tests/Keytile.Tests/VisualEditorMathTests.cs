using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class VisualEditorMathTests
{
    private static readonly PixelRect WorkFhd = PixelRect.FromXYWH(0, 0, 1920, 1040);
    private static readonly MonitorSnapshot MonFhd = new(1, "DISPLAY1", 0, PixelRect.FromXYWH(0, 0, 1920, 1080), WorkFhd, 96, 96, true);
    private static readonly MonitorSnapshot Mon4k150 = new(2, "DISPLAY2", 1, PixelRect.FromXYWH(0, 0, 3840, 2160), PixelRect.FromXYWH(0, 0, 3840, 2100), 144, 144, false);

    [Fact]
    public void ApplyInteractiveDrag_Move_ClampsStrictlyWithinWorkArea()
    {
        var initial = PixelRect.FromXYWH(400, 200, 600, 400);

        // Move far past left & top
        var topLeft = LayoutMath.ApplyInteractiveDrag(initial, ZoneDragHandle.Move, -900, -500, WorkFhd, 1.0, 1.0, ZoneUnit.Percentage);
        Assert.Equal(0, topLeft.Left);
        Assert.Equal(0, topLeft.Top);
        Assert.Equal(600, topLeft.Width);
        Assert.Equal(400, topLeft.Height);

        // Move far past right & bottom
        var bottomRight = LayoutMath.ApplyInteractiveDrag(initial, ZoneDragHandle.Move, 3000, 2000, WorkFhd, 1.0, 1.0, ZoneUnit.Percentage);
        Assert.Equal(WorkFhd.Right, bottomRight.Right);
        Assert.Equal(WorkFhd.Bottom, bottomRight.Bottom);
        Assert.Equal(600, bottomRight.Width);
        Assert.Equal(400, bottomRight.Height);
    }

    [Theory]
    [InlineData(ZoneDragHandle.TopLeft, 2000, 2000)]
    [InlineData(ZoneDragHandle.Top, 0, 2000)]
    [InlineData(ZoneDragHandle.TopRight, -2000, 2000)]
    [InlineData(ZoneDragHandle.Right, -2000, 0)]
    [InlineData(ZoneDragHandle.BottomRight, -2000, -2000)]
    [InlineData(ZoneDragHandle.Bottom, 0, -2000)]
    [InlineData(ZoneDragHandle.BottomLeft, 2000, -2000)]
    [InlineData(ZoneDragHandle.Left, 2000, 0)]
    public void ApplyInteractiveDrag_All8ResizeHandles_EnforceMinimumSizeWithoutEdgeFlip(
        ZoneDragHandle handle, int dx, int dy)
    {
        var initial = PixelRect.FromXYWH(300, 200, 800, 600);

        // Percentage unit: min 5% (96x52 on 1920x1040)
        var pct = LayoutMath.ApplyInteractiveDrag(initial, handle, dx, dy, WorkFhd, 1.0, 1.0, ZoneUnit.Percentage);
        Assert.True(pct.Width >= LayoutMath.RoundAway(WorkFhd.Width * 0.05));
        Assert.True(pct.Height >= LayoutMath.RoundAway(WorkFhd.Height * 0.05));
        Assert.True(pct.Left >= WorkFhd.Left && pct.Right <= WorkFhd.Right);
        Assert.True(pct.Top >= WorkFhd.Top && pct.Bottom <= WorkFhd.Bottom);

        // DIP unit at 150% scale: min 120 DIP = 180 physical px
        var work4k = Mon4k150.WorkArea;
        var initial4k = PixelRect.FromXYWH(600, 400, 1200, 900);
        var dip = LayoutMath.ApplyInteractiveDrag(initial4k, handle, dx, dy, work4k, 1.5, 1.5, ZoneUnit.Dip);
        Assert.True(dip.Width >= 180);
        Assert.True(dip.Height >= 180);
        Assert.True(dip.Left >= work4k.Left && dip.Right <= work4k.Right);
        Assert.True(dip.Top >= work4k.Top && dip.Bottom <= work4k.Bottom);
    }

    [Fact]
    public void PixelRectToZoneCoordinates_RoundTripsAccuratelyForPercentageAndDip()
    {
        // Percentage round-trip
        var targetPx = PixelRect.FromXYWH(192, 104, 1344, 832); // 10%, 10%, 70%, 80% on 1920x1040
        var pctCoords = LayoutMath.PixelRectToZoneCoordinates(targetPx, MonFhd, ZoneUnit.Percentage);
        Assert.Equal(10.0, pctCoords.X);
        Assert.Equal(10.0, pctCoords.Y);
        Assert.Equal(70.0, pctCoords.Width);
        Assert.Equal(80.0, pctCoords.Height);

        // DIP round-trip at 150% DPI (180px = 120 DIP, 1500px = 1000 DIP)
        var dipPx = PixelRect.FromXYWH(300, 150, 1500, 900); // 200, 100, 1000, 600 DIP
        var dipCoords = LayoutMath.PixelRectToZoneCoordinates(dipPx, Mon4k150, ZoneUnit.Dip);
        Assert.Equal(200, dipCoords.X);
        Assert.Equal(100, dipCoords.Y);
        Assert.Equal(1000, dipCoords.Width);
        Assert.Equal(600, dipCoords.Height);
    }

    [Fact]
    public void SnapToMagneticGuides_SnapsToHalfThirdAndSiblingEdges()
    {
        // Right edge at 954 (6px from 1/2 = 960) -> snaps cleanly to 960
        var nearHalf = new PixelRect(0, 0, 954, 1040);
        var snappedHalf = LayoutMath.SnapToMagneticGuides(nearHalf, ZoneDragHandle.Right, WorkFhd, thresholdPx: 10);
        Assert.Equal(960, snappedHalf.Right);

        // Left edge moved near sibling right edge (x = 640, 7px away) -> snaps to 640
        var sibling = new PixelRect(0, 0, 640, 1040);
        var nearSib = PixelRect.FromXYWH(647, 100, 500, 600);
        var snappedSib = LayoutMath.SnapToMagneticGuides(nearSib, ZoneDragHandle.Move, WorkFhd, [sibling], thresholdPx: 10);
        Assert.Equal(640, snappedSib.Left);
        Assert.Equal(500, snappedSib.Width);
    }

    [Fact]
    public void CreateZoneFromWindow_CapturesBoundsAndSanitizesName()
    {
        var info = new CapturedWindowInfo(
            Hwnd: 1234,
            ProcessName: "Code",
            Title: "Keytile - Visual Studio Code",
            VisibleBounds: PixelRect.FromXYWH(192, 104, 1344, 832),
            Monitor: MonFhd);

        var zone = WindowCaptureService.CreateZoneFromWindow(info, ZoneUnit.Percentage, order: 2);
        Assert.Equal("Code 영역", zone.Name);
        Assert.Equal(2, zone.Order);
        Assert.Equal(10.0, zone.X);
        Assert.Equal(10.0, zone.Y);
        Assert.Equal(70.0, zone.Width);
        Assert.Equal(80.0, zone.Height);
        Assert.True(zone.EnableDragSnap);
    }
}
