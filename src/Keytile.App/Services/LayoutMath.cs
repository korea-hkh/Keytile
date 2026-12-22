using Keytile.App.Models;

namespace Keytile.App.Services;

public readonly record struct ComputedZoneRect(PixelRect Rect, bool WasClampedToMonitor);

public readonly record struct PostClampPlan(
    bool NeedsShift,
    int TargetLeft,
    int TargetTop,
    bool IsConstrainedByApp);

/// <summary>
/// Pure coordinate calculation, overlap hit-testing, and post-placement clamping logic.
/// All rounding uses MidpointRounding.AwayFromZero on both edges for 0px adjacent gaps.
/// </summary>
public static class LayoutMath
{
    public const int MinDipDimension = 120;

    public static int RoundAway(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);

    public static PixelRect ComputeSplitRect(PixelRect workArea, SplitPresetDefinition preset)
    {
        if (workArea.IsEmpty)
            return PixelRect.Empty;

        int left = workArea.Left + RoundAway(workArea.Width * (double)preset.ColStart / preset.ColCount);
        int right = workArea.Left + RoundAway(workArea.Width * (double)preset.ColEnd / preset.ColCount);
        int top = workArea.Top + RoundAway(workArea.Height * (double)preset.RowStart / preset.RowCount);
        int bottom = workArea.Top + RoundAway(workArea.Height * (double)preset.RowEnd / preset.RowCount);

        return new PixelRect(left, top, right, bottom);
    }

    public static PixelRect ComputeSplitRect(PixelRect workArea, SplitPresetId presetId) =>
        ComputeSplitRect(workArea, SplitPresets.ById[presetId]);

    public static ComputedZoneRect ComputeCustomZoneRect(
        PixelRect workArea,
        double scaleX,
        double scaleY,
        CustomZone zone)
    {
        if (workArea.IsEmpty)
            return new ComputedZoneRect(PixelRect.Empty, false);

        if (scaleX <= 0) scaleX = 1.0;
        if (scaleY <= 0) scaleY = 1.0;

        if (zone.Unit == ZoneUnit.Percentage)
        {
            double x = Math.Clamp(zone.X, 0.0, 95.0);
            double y = Math.Clamp(zone.Y, 0.0, 95.0);
            double w = Math.Clamp(zone.Width, 5.0, 100.0);
            double h = Math.Clamp(zone.Height, 5.0, 100.0);

            bool clamped = false;
            if (x + w > 100.0)
            {
                x = Math.Max(0.0, 100.0 - w);
                clamped = true;
            }
            if (y + h > 100.0)
            {
                y = Math.Max(0.0, 100.0 - h);
                clamped = true;
            }

            int left = workArea.Left + RoundAway(workArea.Width * x / 100.0);
            int right = workArea.Left + RoundAway(workArea.Width * (x + w) / 100.0);
            int top = workArea.Top + RoundAway(workArea.Height * y / 100.0);
            int bottom = workArea.Top + RoundAway(workArea.Height * (y + h) / 100.0);

            int clampedLeft = Math.Clamp(left, workArea.Left, workArea.Right);
            int clampedRight = Math.Clamp(right, clampedLeft + 1, workArea.Right);
            int clampedTop = Math.Clamp(top, workArea.Top, workArea.Bottom);
            int clampedBottom = Math.Clamp(bottom, clampedTop + 1, workArea.Bottom);

            if (clampedLeft != left || clampedRight != right || clampedTop != top || clampedBottom != bottom)
                clamped = true;

            return new ComputedZoneRect(
                new PixelRect(clampedLeft, clampedTop, clampedRight, clampedBottom),
                clamped);
        }
        else
        {
            // Dip (96 DPI logical pixels): round both start and end edges for 0px adjacent gaps.
            double x = Math.Max(0.0, zone.X);
            double y = Math.Max(0.0, zone.Y);
            double w = Math.Max(MinDipDimension, zone.Width);
            double h = Math.Max(MinDipDimension, zone.Height);

            int rawLeft = workArea.Left + RoundAway(x * scaleX);
            int rawRight = workArea.Left + RoundAway((x + w) * scaleX);
            int rawTop = workArea.Top + RoundAway(y * scaleY);
            int rawBottom = workArea.Top + RoundAway((y + h) * scaleY);

            int minW = Math.Min(workArea.Width, Math.Max(1, RoundAway(MinDipDimension * scaleX)));
            int minH = Math.Min(workArea.Height, Math.Max(1, RoundAway(MinDipDimension * scaleY)));

            int width = Math.Max(minW, rawRight - rawLeft);
            int height = Math.Max(minH, rawBottom - rawTop);

            bool clamped = false;
            if (width > workArea.Width)
            {
                width = workArea.Width;
                clamped = true;
            }
            if (height > workArea.Height)
            {
                height = workArea.Height;
                clamped = true;
            }

            int left = Math.Clamp(rawLeft, workArea.Left, workArea.Right - width);
            int top = Math.Clamp(rawTop, workArea.Top, workArea.Bottom - height);

            if (left != rawLeft || top != rawTop)
                clamped = true;

            return new ComputedZoneRect(
                new PixelRect(left, top, left + width, top + height),
                clamped);
        }
    }

    public static ComputedZoneRect ComputeCustomZoneRect(MonitorSnapshot monitor, CustomZone zone) =>
        ComputeCustomZoneRect(monitor.WorkArea, monitor.ScaleX, monitor.ScaleY, zone);

    /// <summary>
    /// Resolves which active designated area wins at cursor (cursorX, cursorY):
    /// 1) Half-open containment [L, R) x [T, B)
    /// 2) Nested inner zone protection: exclude any B if another candidate A is strictly inside B
    /// 3) Lowest Order (user priority)
    /// 4) Closest center distance squared
    /// 5) Id ordinal tie-breaker
    /// </summary>
    public static CustomZone? ResolveHitZone(
        IReadOnlyList<(CustomZone Zone, PixelRect Rect)> activeZones,
        int cursorX,
        int cursorY)
    {
        if (activeZones.Count == 0)
            return null;

        var candidates = new List<(CustomZone Zone, PixelRect Rect)>();
        foreach (var item in activeZones)
        {
            if (item.Zone.EnableDragSnap && item.Rect.Contains(cursorX, cursorY))
                candidates.Add(item);
        }

        if (candidates.Count == 0)
            return null;

        if (candidates.Count == 1)
            return candidates[0].Zone;

        // Exclude outer zones that strictly contain another candidate zone.
        var innerCandidates = new List<(CustomZone Zone, PixelRect Rect)>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            bool strictlyContainsAnother = false;
            for (int j = 0; j < candidates.Count; j++)
            {
                if (i == j) continue;
                if (candidates[i].Rect.StrictlyContains(candidates[j].Rect))
                {
                    strictlyContainsAnother = true;
                    break;
                }
            }

            if (!strictlyContainsAnother)
                innerCandidates.Add(candidates[i]);
        }

        var pool = innerCandidates.Count > 0 ? innerCandidates : candidates;

        (CustomZone Zone, PixelRect Rect) best = pool[0];
        double bestDistSq = DistanceSquaredToCenter(best.Rect, cursorX, cursorY);

        for (int i = 1; i < pool.Count; i++)
        {
            var curr = pool[i];
            int orderCmp = curr.Zone.Order.CompareTo(best.Zone.Order);
            if (orderCmp < 0)
            {
                best = curr;
                bestDistSq = DistanceSquaredToCenter(curr.Rect, cursorX, cursorY);
                continue;
            }
            if (orderCmp > 0)
                continue;

            double currDistSq = DistanceSquaredToCenter(curr.Rect, cursorX, cursorY);
            if (currDistSq < bestDistSq)
            {
                best = curr;
                bestDistSq = currDistSq;
                continue;
            }
            if (currDistSq > bestDistSq)
                continue;

            if (string.CompareOrdinal(curr.Zone.Id, best.Zone.Id) < 0)
            {
                best = curr;
                bestDistSq = currDistSq;
            }
        }

        return best.Zone;
    }

    private static double DistanceSquaredToCenter(PixelRect rect, int x, int y)
    {
        double dx = x - rect.CenterX;
        double dy = y - rect.CenterY;
        return dx * dx + dy * dy;
    }

    /// <summary>
    /// Evaluates actual placed visible bounds against target bounds and work area:
    /// - If minimum size caused right/bottom overflow past workArea, shifts left/top inward (clamped to workArea.Left/Top).
    /// - If maximum track size prevented reaching target width/height, preserves top-left and flags ConstrainedByApp.
    /// </summary>
    public static PostClampPlan PlanPostClamp(
        PixelRect workArea,
        PixelRect targetVisible,
        PixelRect actualVisible)
    {
        bool constrainedLarger =
            actualVisible.Width > targetVisible.Width + 1 ||
            actualVisible.Height > targetVisible.Height + 1;

        bool constrainedSmaller =
            actualVisible.Width < targetVisible.Width - 1 ||
            actualVisible.Height < targetVisible.Height - 1;

        int targetLeft = actualVisible.Left;
        int targetTop = actualVisible.Top;

        if (actualVisible.Right > workArea.Right)
        {
            int overflowX = actualVisible.Right - workArea.Right;
            targetLeft = Math.Max(workArea.Left, actualVisible.Left - overflowX);
        }

        if (actualVisible.Bottom > workArea.Bottom)
        {
            int overflowY = actualVisible.Bottom - workArea.Bottom;
            targetTop = Math.Max(workArea.Top, actualVisible.Top - overflowY);
        }

        bool needsShift = targetLeft != actualVisible.Left || targetTop != actualVisible.Top;
        return new PostClampPlan(
            NeedsShift: needsShift,
            TargetLeft: targetLeft,
            TargetTop: targetTop,
            IsConstrainedByApp: constrainedLarger || constrainedSmaller);
    }
}
