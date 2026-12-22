using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class WindowPlacementPlannerTests
{
    [Fact]
    public void ComputeNormalPositionForPlacement_BranchesOnToolWindowStyle()
    {
        // Primary monitor has top taskbar of 48px -> WorkArea.Top = 48
        var primaryWork = new PixelRect(0, 48, 1920, 1080);
        var targetVisible = new PixelRect(100, 148, 900, 848);

        // Standard top-level window uses workspace coordinates (offset by primaryWork origin)
        var normalRc = WindowPlacementPlanner.ComputeNormalPositionForPlacement(
            targetVisible, primaryWork, isToolWindow: false);
        Assert.Equal(new PixelRect(100, 100, 900, 800), normalRc);

        // WS_EX_TOOLWINDOW uses screen coordinates directly
        var toolRc = WindowPlacementPlanner.ComputeNormalPositionForPlacement(
            targetVisible, primaryWork, isToolWindow: true);
        Assert.Equal(targetVisible, toolRc);
    }

    [Fact]
    public void MeasureDwmInsets_ComputesValidInsetsAndFallsBackOnInvalidBounds()
    {
        var winRect = new PixelRect(93, 100, 907, 707);
        var extRect = new PixelRect(100, 100, 900, 700);

        var insets = WindowPlacementPlanner.MeasureDwmInsets(winRect, extRect);
        Assert.Equal(new FrameInsets(7, 0, 7, 7), insets);

        var expanded = WindowPlacementPlanner.ApplyDwmInsets(extRect, insets);
        Assert.Equal(winRect, expanded);

        // Out-of-range (> 64px) or negative insets safely fall back to Zero
        var absurdWin = new PixelRect(0, 0, 900, 700);
        var absurdExt = new PixelRect(100, 0, 800, 700);
        Assert.Equal(FrameInsets.Zero, WindowPlacementPlanner.MeasureDwmInsets(absurdWin, absurdExt));
        Assert.Equal(FrameInsets.Zero, WindowPlacementPlanner.MeasureDwmInsets(winRect, null));
    }

    [Fact]
    public void ShouldReapplyAfterVerify_TriggersOnlyWhenDriftExceeds1PxAndNotAppConstrained()
    {
        var expected = new PixelRect(0, 0, 640, 1040);

        // 1px delta -> within SLA, do not retry
        Assert.False(WindowPlacementPlanner.ShouldReapplyAfterVerify(expected, new PixelRect(1, 0, 641, 1040), false));

        // 2px delta -> retry!
        Assert.True(WindowPlacementPlanner.ShouldReapplyAfterVerify(expected, new PixelRect(2, 0, 642, 1040), false));

        // App min/max track constrained -> do not loop retrying
        Assert.False(WindowPlacementPlanner.ShouldReapplyAfterVerify(expected, new PixelRect(0, 0, 800, 1040), true));
    }
}
