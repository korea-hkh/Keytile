using Keytile.App.Models;

namespace Keytile.App.Services;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public interface IDragEnvironmentProbe
{
    bool IsLeftMouseButtonDown();
    bool IsShiftKeyDown();
    bool IsEscapeKeyDown();
    bool TryGetCursorPos(out int x, out int y);
    bool TryGetWindowRect(nint hwnd, out PixelRect rect);
    int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY);
    MonitorSnapshot? GetMonitorFromPoint(int x, int y);
    MonitorSnapshot? GetMonitorFromWindow(nint hwnd);
    IReadOnlyList<CustomZone> GetActiveSnapZones();
}

public enum DragSnapPhase
{
    Idle,
    Tracking,
    OverlayActive,
    Cancelled
}

public sealed record DragOverlayState(
    bool IsVisible,
    MonitorSnapshot? Monitor,
    IReadOnlyList<(CustomZone Zone, PixelRect Rect)> Zones,
    CustomZone? HighlightedZone)
{
    public static DragOverlayState Hidden { get; } = new(false, null, [], null);
}

public sealed record DragSnapCommit(
    nint Hwnd,
    CustomZone Zone,
    MonitorSnapshot TargetMonitor,
    PixelRect TargetVisibleRect);

/// <summary>
/// Pure, unit-testable state machine for Shift+Drag snap (v1.0 Beta).
/// - Rejects keyboard-initiated move/size (VK_LBUTTON not down)
/// - Rejects border-initiated resize via WM_NCHITTEST (HTLEFT..HTBOTTOMRIGHT)
/// - Uses Anchoring-Edge consecutive ticks (>= 2) with DPI-transition exemption (no arbitrary 250ms cap)
/// - Cancels on Escape or endRect == initialRect (±1px)
/// - Commits using latched Shift/HitZone within <= 50ms of last poll
/// </summary>
public sealed class DragSnapStateMachine
{
    public const int ShiftLatchMaxAgeMs = 50;
    public const int AnchoredResizeThresholdTicks = 2;

    // WM_NCHITTEST border codes: HTLEFT (10) .. HTBOTTOMRIGHT (17)
    public const int HtLeft = 10;
    public const int HtBottomRight = 17;

    private readonly IClock _clock;
    private readonly IDragEnvironmentProbe _probe;

    private nint _trackedHwnd;
    private PixelRect _initialRect;
    private PixelRect _prevRect;
    private uint _prevMonitorDpi;
    private int _anchoredResizeTicks;
    private bool _escapeCancelled;

    private DateTimeOffset _lastPollUtc;
    private bool _hasPolled;
    private bool _latchedShiftDown;
    private CustomZone? _latchedHitZone;
    private PixelRect _latchedHitRect;
    private MonitorSnapshot? _latchedMonitor;

    public DragSnapPhase Phase { get; private set; } = DragSnapPhase.Idle;
    public nint TrackedHwnd => _trackedHwnd;
    public DragOverlayState CurrentOverlay { get; private set; } = DragOverlayState.Hidden;

    public DragSnapStateMachine(IClock clock, IDragEnvironmentProbe probe)
    {
        _clock = clock;
        _probe = probe;
    }

    public bool OnMoveSizeStart(nint hwnd)
    {
        ResetInternal();

        if (hwnd == 0)
            return false;

        // 1. Must be mouse-driven (rejects Alt+Space -> Move/Size keyboard sessions)
        if (!_probe.IsLeftMouseButtonDown())
            return false;

        if (!_probe.TryGetWindowRect(hwnd, out var startRect) || startRect.IsEmpty)
            return false;

        // 2. Reject border/corner resize right at drag start when NCHITTEST reports a sizing border
        if (_probe.TryGetCursorPos(out int cx, out int cy))
        {
            int? hit = _probe.QueryNcHitTest(hwnd, cx, cy);
            if (hit.HasValue && hit.Value >= HtLeft && hit.Value <= HtBottomRight)
                return false;
        }

        var monitor = _probe.GetMonitorFromWindow(hwnd);
        _trackedHwnd = hwnd;
        _initialRect = startRect;
        _prevRect = startRect;
        _prevMonitorDpi = monitor?.DpiX ?? 96;
        _anchoredResizeTicks = 0;
        _escapeCancelled = false;
        _hasPolled = false;
        Phase = DragSnapPhase.Tracking;
        CurrentOverlay = DragOverlayState.Hidden;
        return true;
    }

    public DragOverlayState OnPollTick()
    {
        if (Phase is DragSnapPhase.Idle or DragSnapPhase.Cancelled || _trackedHwnd == 0)
            return DragOverlayState.Hidden;

        // 1. Escape cancellation
        if (_probe.IsEscapeKeyDown())
        {
            _escapeCancelled = true;
            CancelActiveDrag();
            return CurrentOverlay;
        }

        if (!_probe.TryGetWindowRect(_trackedHwnd, out var curRect) || curRect.IsEmpty)
        {
            CancelActiveDrag();
            return CurrentOverlay;
        }

        var winMonitor = _probe.GetMonitorFromWindow(_trackedHwnd);
        uint curDpi = winMonitor?.DpiX ?? _prevMonitorDpi;

        // 2. Anchoring-Edge resize detection (with DPI transition exemption & no 250ms cutoff)
        if (curDpi != _prevMonitorDpi)
        {
            // Monitor DPI transition causes automatic window scaling — exempt this tick.
            _anchoredResizeTicks = 0;
            _prevMonitorDpi = curDpi;
            _prevRect = curRect;
        }
        else
        {
            int dL = curRect.Left - _prevRect.Left;
            int dR = curRect.Right - _prevRect.Right;
            int dT = curRect.Top - _prevRect.Top;
            int dB = curRect.Bottom - _prevRect.Bottom;
            int dW = curRect.Width - _prevRect.Width;
            int dH = curRect.Height - _prevRect.Height;

            bool sizeChanged = dW != 0 || dH != 0;
            bool movedInParallel = !sizeChanged && (dL != 0 || dT != 0);

            if (sizeChanged)
            {
                bool anchoredEdge =
                    (dL == 0 && dR != 0) ||
                    (dR == 0 && dL != 0) ||
                    (dT == 0 && dB != 0) ||
                    (dB == 0 && dT != 0);

                if (anchoredEdge)
                {
                    _anchoredResizeTicks++;
                    if (_anchoredResizeTicks >= AnchoredResizeThresholdTicks)
                    {
                        CancelActiveDrag();
                        return CurrentOverlay;
                    }
                }
                else
                {
                    // Both edges of both changed axes moved (e.g. centered Aero Snap/maximize restore)
                    _anchoredResizeTicks = 0;
                }
            }
            else if (movedInParallel)
            {
                // Confirmed pure parallel translation — resets any single-tick restore jump
                _anchoredResizeTicks = 0;
            }

            _prevRect = curRect;
        }

        // 3. Evaluate Shift + cursor hit-test and latch state
        var now = _clock.UtcNow;
        bool shiftDown = _probe.IsShiftKeyDown();
        _lastPollUtc = now;
        _hasPolled = true;
        _latchedShiftDown = shiftDown;

        if (!shiftDown)
        {
            _latchedHitZone = null;
            _latchedHitRect = PixelRect.Empty;
            _latchedMonitor = null;
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        if (!_probe.TryGetCursorPos(out int cursorX, out int cursorY))
        {
            _latchedHitZone = null;
            _latchedMonitor = null;
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var cursorMonitor = _probe.GetMonitorFromPoint(cursorX, cursorY) ?? winMonitor;
        if (cursorMonitor is null)
        {
            _latchedHitZone = null;
            _latchedMonitor = null;
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var activeZones = _probe.GetActiveSnapZones();
        var projected = new List<(CustomZone Zone, PixelRect Rect)>(activeZones.Count);
        foreach (var zone in activeZones)
        {
            if (!zone.EnableDragSnap) continue;
            var computed = LayoutMath.ComputeCustomZoneRect(cursorMonitor, zone);
            projected.Add((zone, computed.Rect));
        }

        if (projected.Count == 0)
        {
            _latchedHitZone = null;
            _latchedMonitor = cursorMonitor;
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var hitZone = LayoutMath.ResolveHitZone(projected, cursorX, cursorY);
        _latchedMonitor = cursorMonitor;
        _latchedHitZone = hitZone;
        _latchedHitRect = hitZone is null
            ? PixelRect.Empty
            : projected.First(p => p.Zone.Id == hitZone.Id).Rect;

        Phase = DragSnapPhase.OverlayActive;
        CurrentOverlay = new DragOverlayState(true, cursorMonitor, projected, hitZone);
        return CurrentOverlay;
    }

    public DragSnapCommit? OnMoveSizeEnd(nint hwnd)
    {
        try
        {
            if (Phase is DragSnapPhase.Idle or DragSnapPhase.Cancelled || _trackedHwnd == 0 || hwnd != _trackedHwnd)
                return null;

            if (_escapeCancelled || _probe.IsEscapeKeyDown())
                return null;

            // Check if window snapped back to its initial position (e.g., Esc cancel happened between polls)
            if (_probe.TryGetWindowRect(hwnd, out var endRect) &&
                endRect.EqualsWithinTolerance(_initialRect, 1))
            {
                return null;
            }

            if (!_hasPolled || !_latchedShiftDown || _latchedHitZone is null || _latchedMonitor is null)
                return null;

            var ageMs = (_clock.UtcNow - _lastPollUtc).TotalMilliseconds;
            if (ageMs < 0 || ageMs > ShiftLatchMaxAgeMs)
                return null;

            return new DragSnapCommit(hwnd, _latchedHitZone, _latchedMonitor, _latchedHitRect);
        }
        finally
        {
            ResetInternal();
        }
    }

    public void ForceCancel() => ResetInternal();

    private void CancelActiveDrag()
    {
        Phase = DragSnapPhase.Cancelled;
        _latchedShiftDown = false;
        _latchedHitZone = null;
        _latchedHitRect = PixelRect.Empty;
        _latchedMonitor = null;
        CurrentOverlay = DragOverlayState.Hidden;
    }

    private void ResetInternal()
    {
        _trackedHwnd = 0;
        _initialRect = PixelRect.Empty;
        _prevRect = PixelRect.Empty;
        _prevMonitorDpi = 96;
        _anchoredResizeTicks = 0;
        _escapeCancelled = false;
        _hasPolled = false;
        _latchedShiftDown = false;
        _latchedHitZone = null;
        _latchedHitRect = PixelRect.Empty;
        _latchedMonitor = null;
        Phase = DragSnapPhase.Idle;
        CurrentOverlay = DragOverlayState.Hidden;
    }
}
