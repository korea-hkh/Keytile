using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class LayoutMathTests
{
    [Theory]
    [InlineData(1366, 728)]
    [InlineData(1920, 1040)]
    [InlineData(2560, 1400)]
    [InlineData(3440, 1400)]
    [InlineData(3840, 2100)]
    public void ComputeSplitRect_All13Presets_HaveZeroAdjacentGapsAndFullCoverage(int width, int height)
    {
        var work = PixelRect.FromXYWH(0, 0, width, height);

        // 1/2 Horizontal
        var hLeft = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfLeft);
        var hRight = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfRight);
        Assert.Equal(work.Left, hLeft.Left);
        Assert.Equal(hLeft.Right, hRight.Left);
        Assert.Equal(work.Right, hRight.Right);
        Assert.Equal(work.Height, hLeft.Height);

        // 1/2 Vertical
        var hTop = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfTop);
        var hBottom = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfBottom);
        Assert.Equal(work.Top, hTop.Top);
        Assert.Equal(hTop.Bottom, hBottom.Top);
        Assert.Equal(work.Bottom, hBottom.Bottom);

        // 1/3 Horizontal
        var t1 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdLeft);
        var t2 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdCenter);
        var t3 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdRight);
        Assert.Equal(work.Left, t1.Left);
        Assert.Equal(t1.Right, t2.Left);
        Assert.Equal(t2.Right, t3.Left);
        Assert.Equal(work.Right, t3.Right);
        Assert.Equal(work.Width, t1.Width + t2.Width + t3.Width);

        // 2/3 Horizontal aligns with 1/3 boundaries identically
        var ttLeft = LayoutMath.ComputeSplitRect(work, SplitPresetId.TwoThirdsLeft);
        var ttRight = LayoutMath.ComputeSplitRect(work, SplitPresetId.TwoThirdsRight);
        Assert.Equal(t2.Right, ttLeft.Right);
        Assert.Equal(t1.Right, ttRight.Left);
        Assert.Equal(work.Right, ttRight.Right);

        // Quarters
        var qTL = LayoutMath.ComputeSplitRect(work, SplitPresetId.QuarterTopLeft);
        var qTR = LayoutMath.ComputeSplitRect(work, SplitPresetId.QuarterTopRight);
        var qBL = LayoutMath.ComputeSplitRect(work, SplitPresetId.QuarterBottomLeft);
        var qBR = LayoutMath.ComputeSplitRect(work, SplitPresetId.QuarterBottomRight);
        Assert.Equal(qTL.Right, qTR.Left);
        Assert.Equal(qBL.Right, qBR.Left);
        Assert.Equal(qTL.Bottom, qBL.Top);
        Assert.Equal(qTR.Bottom, qBR.Top);
        Assert.Equal(work.Right, qBR.Right);
        Assert.Equal(work.Bottom, qBR.Bottom);
    }

    [Theory]
    [InlineData(1365)]
    [InlineData(1367)]
    [InlineData(1921)]
    public void AwayFromZeroUnification_50PercentCustomZoneMatchesHalfPresetOnOddWidths(int oddWidth)
    {
        var work = PixelRect.FromXYWH(0, 0, oddWidth, 1000);
        var presetLeft = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfLeft);
        var presetRight = LayoutMath.ComputeSplitRect(work, SplitPresetId.HalfRight);

        var zoneLeft = new CustomZone { Unit = ZoneUnit.Percentage, X = 0, Y = 0, Width = 50, Height = 100 };
        var zoneRight = new CustomZone { Unit = ZoneUnit.Percentage, X = 50, Y = 0, Width = 50, Height = 100 };

        var cLeft = LayoutMath.ComputeCustomZoneRect(work, 1.0, 1.0, zoneLeft).Rect;
        var cRight = LayoutMath.ComputeCustomZoneRect(work, 1.0, 1.0, zoneRight).Rect;

        Assert.Equal(presetLeft, cLeft);
        Assert.Equal(presetRight, cRight);
        Assert.Equal(cLeft.Right, cRight.Left); // 0px gap
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void DipZones_AdjacentBoundariesShareExactPixelAtFractionalDpiScales(double scale)
    {
        var work = PixelRect.FromXYWH(0, 0, 3840, 2100);
        var z1 = new CustomZone { Unit = ZoneUnit.Dip, X = 0, Y = 0, Width = 501, Height = 800 };
        var z2 = new CustomZone { Unit = ZoneUnit.Dip, X = 501, Y = 0, Width = 501, Height = 800 };

        var r1 = LayoutMath.ComputeCustomZoneRect(work, scale, scale, z1);
        var r2 = LayoutMath.ComputeCustomZoneRect(work, scale, scale, z2);

        Assert.False(r1.WasClampedToMonitor);
        Assert.False(r2.WasClampedToMonitor);
        Assert.Equal(r1.Rect.Right, r2.Rect.Left);
    }

    [Fact]
    public void DipZone_SmallMonitorClamping_PreventsOverflowOutsideWorkArea()
    {
        var fhdWork = PixelRect.FromXYWH(0, 0, 1920, 1040);
        var huge4kZone = new CustomZone { Unit = ZoneUnit.Dip, X = 1800, Y = 900, Width = 2200, Height = 1400 };

        var computed = LayoutMath.ComputeCustomZoneRect(fhdWork, 1.0, 1.0, huge4kZone);

        Assert.True(computed.WasClampedToMonitor);
        Assert.Equal(fhdWork.Left, computed.Rect.Left);
        Assert.Equal(fhdWork.Top, computed.Rect.Top);
        Assert.Equal(fhdWork.Right, computed.Rect.Right);
        Assert.Equal(fhdWork.Bottom, computed.Rect.Bottom);
    }

    [Fact]
    public void NegativeCoordinates_SecondaryMonitorLeftOfPrimary_ComputesAccurately()
    {
        var leftMonitorWork = new PixelRect(-1920, 0, 0, 1040);
        var thirdLeft = LayoutMath.ComputeSplitRect(leftMonitorWork, SplitPresetId.ThirdLeft);
        var thirdCenter = LayoutMath.ComputeSplitRect(leftMonitorWork, SplitPresetId.ThirdCenter);
        var thirdRight = LayoutMath.ComputeSplitRect(leftMonitorWork, SplitPresetId.ThirdRight);

        Assert.Equal(-1920, thirdLeft.Left);
        Assert.Equal(thirdLeft.Right, thirdCenter.Left);
        Assert.Equal(thirdCenter.Right, thirdRight.Left);
        Assert.Equal(0, thirdRight.Right);
    }

    [Fact]
    public void HalfOpenContains_SharedEdgeBelongsOnlyToRightOrBottomZone()
    {
        var leftZone = new CustomZone { Id = "z-left", Order = 0, EnableDragSnap = true };
        var rightZone = new CustomZone { Id = "z-right", Order = 1, EnableDragSnap = true };
        var leftRect = new PixelRect(0, 0, 960, 1040);
        var rightRect = new PixelRect(960, 0, 1920, 1040);

        Assert.True(leftRect.Contains(959, 500));
        Assert.False(leftRect.Contains(960, 500));
        Assert.True(rightRect.Contains(960, 500));

        var hitAtBoundary = LayoutMath.ResolveHitZone([(leftZone, leftRect), (rightZone, rightRect)], 960, 500);
        Assert.Equal("z-right", hitAtBoundary?.Id);
    }

    [Fact]
    public void ResolveHitZone_StrictlyContainsProtectsInnerZoneIncludingSharedEdge()
    {
        // Big zone has higher priority Order=0; Inner zone has Order=5 and shares Left edge (x=0)
        var bigOuter = new CustomZone { Id = "outer", Order = 0, EnableDragSnap = true };
        var innerSharedEdge = new CustomZone { Id = "inner", Order = 5, EnableDragSnap = true };

        var outerRect = new PixelRect(0, 0, 1200, 1000);
        var innerRect = new PixelRect(0, 200, 500, 600);

        Assert.True(outerRect.StrictlyContains(innerRect));

        var hit = LayoutMath.ResolveHitZone(
            [(bigOuter, outerRect), (innerSharedEdge, innerRect)],
            cursorX: 250,
            cursorY: 400);

        Assert.Equal("inner", hit?.Id);
    }

    [Fact]
    public void ResolveHitZone_PartialOverlapFollowsUserOrderPriority()
    {
        var zoneA = new CustomZone { Id = "a", Order = 0, EnableDragSnap = true };
        var zoneB = new CustomZone { Id = "b", Order = 1, EnableDragSnap = true };

        // Partially overlapping (neither strictly contains the other)
        var rectA = new PixelRect(0, 0, 1000, 800);
        var rectB = new PixelRect(500, 100, 1500, 900);

        var hitFirst = LayoutMath.ResolveHitZone([(zoneA, rectA), (zoneB, rectB)], 750, 450);
        Assert.Equal("a", hitFirst?.Id);

        // User drags B above A in UI list -> Order swaps -> B wins immediately
        zoneB.Order = 0;
        zoneA.Order = 1;
        var hitAfterReorder = LayoutMath.ResolveHitZone([(zoneA, rectA), (zoneB, rectB)], 750, 450);
        Assert.Equal("b", hitAfterReorder?.Id);
    }

    [Fact]
    public void PlanPostClamp_ShiftsBackInwardOnMinSizeOverflowAndFlagsMaxTrackConstraint()
    {
        var work = PixelRect.FromXYWH(0, 0, 1920, 1040);

        // Min-size overflow past right & bottom edge
        var targetRightBottom = PixelRect.FromXYWH(1500, 800, 420, 240);
        var actualOverflow = PixelRect.FromXYWH(1500, 800, 600, 400); // Right=2100 (>1920), Bottom=1200 (>1040)

        var planOverflow = LayoutMath.PlanPostClamp(work, targetRightBottom, actualOverflow);
        Assert.True(planOverflow.NeedsShift);
        Assert.True(planOverflow.IsConstrainedByApp);
        Assert.Equal(1920 - 600, planOverflow.TargetLeft);
        Assert.Equal(1040 - 400, planOverflow.TargetTop);

        // Max-track-size constrained smaller than target: preserve top-left, no shift
        var targetLarge = PixelRect.FromXYWH(100, 100, 1200, 900);
        var actualSmaller = PixelRect.FromXYWH(100, 100, 800, 600);

        var planSmaller = LayoutMath.PlanPostClamp(work, targetLarge, actualSmaller);
        Assert.False(planSmaller.NeedsShift);
        Assert.True(planSmaller.IsConstrainedByApp);
        Assert.Equal(100, planSmaller.TargetLeft);
        Assert.Equal(100, planSmaller.TargetTop);
    }
}
