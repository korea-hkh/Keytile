using Keytile.App.Models;

namespace Keytile.App.Services;

/// <summary>
/// Pure geometry planning for Win32 SetWindowPlacement, DWM inset compensation,
/// and +120ms post-placement drift verification.
/// </summary>
public static class WindowPlacementPlanner
{
    public const int MaxValidDwmInsetPx = 64;
    public const int PostVerifyDriftThresholdPx = 1;

    /// <summary>
    /// Computes WINDOWPLACEMENT.rcNormalPosition for restoring a maximized/minimized window.
    /// - Non-WS_EX_TOOLWINDOW windows use workspace coordinates (offset by primary monitor work area origin).
    /// - WS_EX_TOOLWINDOW windows use absolute screen coordinates directly.
    /// </summary>
    public static PixelRect ComputeNormalPositionForPlacement(
        PixelRect targetVisible,
        PixelRect primaryWorkArea,
        bool isToolWindow)
    {
        if (isToolWindow)
            return targetVisible;

        return targetVisible.Offset(-primaryWorkArea.Left, -primaryWorkArea.Top);
    }

    /// <summary>
    /// Computes invisible DWM frame shadow insets by comparing GetWindowRect against DWMWA_EXTENDED_FRAME_BOUNDS.
    /// Rejects implausible negative or > 64px values by falling back to FrameInsets.Zero.
    /// </summary>
    public static FrameInsets MeasureDwmInsets(PixelRect windowRect, PixelRect? extendedFrameBounds)
    {
        if (extendedFrameBounds is null || windowRect.IsEmpty || extendedFrameBounds.Value.IsEmpty)
            return FrameInsets.Zero;

        var ext = extendedFrameBounds.Value;
        int left = ext.Left - windowRect.Left;
        int top = ext.Top - windowRect.Top;
        int right = windowRect.Right - ext.Right;
        int bottom = windowRect.Bottom - ext.Bottom;

        if (left < 0 || top < 0 || right < 0 || bottom < 0 ||
            left > MaxValidDwmInsetPx || top > MaxValidDwmInsetPx ||
            right > MaxValidDwmInsetPx || bottom > MaxValidDwmInsetPx)
        {
            return FrameInsets.Zero;
        }

        return new FrameInsets(left, top, right, bottom);
    }

    /// <summary>
    /// Expands desired visible bounds outward by the measured DWM shadow insets
    /// so that the visible frame aligns pixel-exact with targetVisible.
    /// </summary>
    public static PixelRect ApplyDwmInsets(PixelRect targetVisible, FrameInsets insets) =>
        new(
            targetVisible.Left - insets.Left,
            targetVisible.Top - insets.Top,
            targetVisible.Right + insets.Right,
            targetVisible.Bottom + insets.Bottom);

    /// <summary>
    /// Determines whether an immediate second SetWindowPos pass is required
    /// (after restoring from maximized state or crossing monitor DPI boundaries).
    /// </summary>
    public static bool NeedsImmediateSecondPass(
        bool wasMaximizedOrMinimized,
        uint sourceDpiX,
        uint targetDpiX,
        PixelRect targetVisible,
        PixelRect actualVisible)
    {
        if (!wasMaximizedOrMinimized && sourceDpiX == targetDpiX)
            return false;

        return actualVisible.MaxEdgeDelta(targetVisible) > 0;
    }

    /// <summary>
    /// Determines whether the +120ms async verification pass should re-apply placement once.
    /// Triggers when drift exceeds 1px and the window is not merely constrained by its own min/max track size.
    /// </summary>
    public static bool ShouldReapplyAfterVerify(
        PixelRect expectedVisible,
        PixelRect actualVisible,
        bool isConstrainedByAppSizeLimit)
    {
        if (isConstrainedByAppSizeLimit)
            return false;

        return actualVisible.MaxEdgeDelta(expectedVisible) > PostVerifyDriftThresholdPx;
    }
}
