using Keytile.App.Models;

namespace Keytile.App.Services;

public readonly record struct ComputedZoneRect(PixelRect Rect, bool WasClampedToMonitor);

public readonly record struct PostClampPlan(
    bool NeedsShift,
    int TargetLeft,
    int TargetTop,
    bool IsConstrainedByApp);

public enum ZoneDragHandle
{
    None,
    Move,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left
}

public readonly record struct ZoneCoordinates(double X, double Y, double Width, double Height);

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

    /// <summary>
    /// Applies interactive move or 8-direction resize in physical pixels,
    /// enforcing unit minimum sizes (5% or 120 DIP) and clamping strictly within workArea.
    /// </summary>
    public static PixelRect ApplyInteractiveDrag(
        PixelRect initialRect,
        ZoneDragHandle handle,
        int dxPx,
        int dyPx,
        PixelRect workArea,
        double scaleX,
        double scaleY,
        ZoneUnit unit)
    {
        if (workArea.IsEmpty || handle == ZoneDragHandle.None)
            return initialRect;

        if (scaleX <= 0) scaleX = 1.0;
        if (scaleY <= 0) scaleY = 1.0;

        int minW = unit == ZoneUnit.Percentage
            ? Math.Max(1, RoundAway(workArea.Width * 0.05))
            : Math.Min(workArea.Width, Math.Max(1, RoundAway(MinDipDimension * scaleX)));
        int minH = unit == ZoneUnit.Percentage
            ? Math.Max(1, RoundAway(workArea.Height * 0.05))
            : Math.Min(workArea.Height, Math.Max(1, RoundAway(MinDipDimension * scaleY)));

        if (handle == ZoneDragHandle.Move)
        {
            int w = Math.Clamp(initialRect.Width, minW, workArea.Width);
            int h = Math.Clamp(initialRect.Height, minH, workArea.Height);
            int left = Math.Clamp(initialRect.Left + dxPx, workArea.Left, workArea.Right - w);
            int top = Math.Clamp(initialRect.Top + dyPx, workArea.Top, workArea.Bottom - h);
            return new PixelRect(left, top, left + w, top + h);
        }

        int l = initialRect.Left;
        int t = initialRect.Top;
        int r = initialRect.Right;
        int b = initialRect.Bottom;

        if (handle is ZoneDragHandle.TopLeft or ZoneDragHandle.Left or ZoneDragHandle.BottomLeft)
            l = Math.Clamp(initialRect.Left + dxPx, workArea.Left, r - minW);

        if (handle is ZoneDragHandle.TopRight or ZoneDragHandle.Right or ZoneDragHandle.BottomRight)
            r = Math.Clamp(initialRect.Right + dxPx, l + minW, workArea.Right);

        if (handle is ZoneDragHandle.TopLeft or ZoneDragHandle.Top or ZoneDragHandle.TopRight)
            t = Math.Clamp(initialRect.Top + dyPx, workArea.Top, b - minH);

        if (handle is ZoneDragHandle.BottomLeft or ZoneDragHandle.Bottom or ZoneDragHandle.BottomRight)
            b = Math.Clamp(initialRect.Bottom + dyPx, t + minH, workArea.Bottom);

        return new PixelRect(l, t, r, b);
    }

    /// <summary>
    /// Converts a physical pixel rectangle on <paramref name="monitor"/> back into
    /// normalized Percentage or DIP coordinates for CustomZone persistence.
    /// </summary>
    public static ZoneCoordinates PixelRectToZoneCoordinates(
        PixelRect rect,
        MonitorSnapshot monitor,
        ZoneUnit unit)
    {
        var work = monitor.WorkArea;
        if (work.IsEmpty)
            return new ZoneCoordinates(0, 0, unit == ZoneUnit.Percentage ? 50 : 800, unit == ZoneUnit.Percentage ? 50 : 600);

        // Clamp input rectangle inside work area first
        int l = Math.Clamp(rect.Left, work.Left, work.Right - 1);
        int t = Math.Clamp(rect.Top, work.Top, work.Bottom - 1);
        int r = Math.Clamp(rect.Right, l + 1, work.Right);
        int b = Math.Clamp(rect.Bottom, t + 1, work.Bottom);

        if (unit == ZoneUnit.Percentage)
        {
            double x = Math.Round((l - work.Left) * 100.0 / work.Width, 1, MidpointRounding.AwayFromZero);
            double y = Math.Round((t - work.Top) * 100.0 / work.Height, 1, MidpointRounding.AwayFromZero);
            double w = Math.Round((r - l) * 100.0 / work.Width, 1, MidpointRounding.AwayFromZero);
            double h = Math.Round((b - t) * 100.0 / work.Height, 1, MidpointRounding.AwayFromZero);

            w = Math.Clamp(w, 5.0, 100.0);
            h = Math.Clamp(h, 5.0, 100.0);
            x = Math.Clamp(x, 0.0, Math.Round(100.0 - w, 1, MidpointRounding.AwayFromZero));
            y = Math.Clamp(y, 0.0, Math.Round(100.0 - h, 1, MidpointRounding.AwayFromZero));

            return new ZoneCoordinates(x, y, w, h);
        }
        else
        {
            double sx = monitor.ScaleX > 0 ? monitor.ScaleX : 1.0;
            double sy = monitor.ScaleY > 0 ? monitor.ScaleY : 1.0;

            int x = Math.Max(0, RoundAway((l - work.Left) / sx));
            int y = Math.Max(0, RoundAway((t - work.Top) / sy));
            int w = Math.Max(MinDipDimension, RoundAway((r - l) / sx));
            int h = Math.Max(MinDipDimension, RoundAway((b - t) / sy));

            return new ZoneCoordinates(x, y, w, h);
        }
    }

    /// <summary>
    /// Magnetically snaps active edges to monitor split lines (0, 1/4, 1/3, 1/2, 2/3, 3/4, 1)
    /// and sibling zone boundaries during visual editing.
    /// </summary>
    public static PixelRect SnapToMagneticGuides(
        PixelRect candidate,
        ZoneDragHandle handle,
        PixelRect workArea,
        IReadOnlyList<PixelRect>? siblingZones = null,
        int thresholdPx = 10)
    {
        if (workArea.IsEmpty || thresholdPx <= 0 || handle == ZoneDragHandle.None)
            return candidate;

        var xGuides = new List<int>(16)
        {
            workArea.Left,
            workArea.Left + RoundAway(workArea.Width * 0.25),
            workArea.Left + RoundAway(workArea.Width / 3.0),
            workArea.Left + RoundAway(workArea.Width * 0.5),
            workArea.Left + RoundAway(workArea.Width * 2.0 / 3.0),
            workArea.Left + RoundAway(workArea.Width * 0.75),
            workArea.Right
        };

        var yGuides = new List<int>(16)
        {
            workArea.Top,
            workArea.Top + RoundAway(workArea.Height * 0.25),
            workArea.Top + RoundAway(workArea.Height / 3.0),
            workArea.Top + RoundAway(workArea.Height * 0.5),
            workArea.Top + RoundAway(workArea.Height * 2.0 / 3.0),
            workArea.Top + RoundAway(workArea.Height * 0.75),
            workArea.Bottom
        };

        if (siblingZones is not null)
        {
            foreach (var sib in siblingZones)
            {
                xGuides.Add(sib.Left);
                xGuides.Add(sib.Right);
                yGuides.Add(sib.Top);
                yGuides.Add(sib.Bottom);
            }
        }

        int l = candidate.Left;
        int t = candidate.Top;
        int r = candidate.Right;
        int b = candidate.Bottom;

        if (handle == ZoneDragHandle.Move)
        {
            int w = candidate.Width;
            int h = candidate.Height;

            if (TrySnapCoord(l, xGuides, thresholdPx, out int snappedL))
            {
                l = snappedL;
                r = l + w;
            }
            else if (TrySnapCoord(r, xGuides, thresholdPx, out int snappedR))
            {
                r = snappedR;
                l = r - w;
            }

            if (TrySnapCoord(t, yGuides, thresholdPx, out int snappedT))
            {
                t = snappedT;
                b = t + h;
            }
            else if (TrySnapCoord(b, yGuides, thresholdPx, out int snappedB))
            {
                b = snappedB;
                t = b - h;
            }

            l = Math.Clamp(l, workArea.Left, workArea.Right - w);
            t = Math.Clamp(t, workArea.Top, workArea.Bottom - h);
            return new PixelRect(l, t, l + w, t + h);
        }

        if (handle is ZoneDragHandle.TopLeft or ZoneDragHandle.Left or ZoneDragHandle.BottomLeft &&
            TrySnapCoord(l, xGuides, thresholdPx, out int nl) && nl < r)
        {
            l = nl;
        }
        if (handle is ZoneDragHandle.TopRight or ZoneDragHandle.Right or ZoneDragHandle.BottomRight &&
            TrySnapCoord(r, xGuides, thresholdPx, out int nr) && nr > l)
        {
            r = nr;
        }
        if (handle is ZoneDragHandle.TopLeft or ZoneDragHandle.Top or ZoneDragHandle.TopRight &&
            TrySnapCoord(t, yGuides, thresholdPx, out int nt) && nt < b)
        {
            t = nt;
        }
        if (handle is ZoneDragHandle.BottomLeft or ZoneDragHandle.Bottom or ZoneDragHandle.BottomRight &&
            TrySnapCoord(b, yGuides, thresholdPx, out int nb) && nb > t)
        {
            b = nb;
        }

        return new PixelRect(l, t, r, b);
    }

    private static bool TrySnapCoord(int value, List<int> guides, int threshold, out int snapped)
    {
        int bestDist = threshold + 1;
        snapped = value;
        foreach (int g in guides)
        {
            int d = Math.Abs(value - g);
            if (d < bestDist)
            {
                bestDist = d;
                snapped = g;
            }
        }
        return bestDist <= threshold;
    }
}
