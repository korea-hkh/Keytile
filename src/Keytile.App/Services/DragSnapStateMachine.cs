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

public readonly record struct DragSnapOptions(
    SnapActivationMode Mode,
    bool SnapToNearestZone,
    bool EnableAdjacentZoneMerge,
    int ScreenMarginDip = 0,
    int WindowGapDip = 0)
{
    public static DragSnapOptions Default => new(SnapActivationMode.HoldShift, false, true, 0, 0);
}

public interface IDragEnvironmentProbe
{
    bool IsLeftMouseButtonDown();
    bool IsShiftKeyDown();
    bool IsControlKeyDown() => false;
    bool IsEscapeKeyDown();
    bool TryGetCursorPos(out int x, out int y);
    bool TryGetWindowRect(nint hwnd, out PixelRect rect);
    int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY);
    MonitorSnapshot? GetMonitorFromPoint(int x, int y);
    MonitorSnapshot? GetMonitorFromWindow(nint hwnd);
    IReadOnlyList<CustomZone> GetActiveSnapZones();
    IReadOnlyList<CustomZone> GetActiveSnapZones(MonitorSnapshot? monitor) => GetActiveSnapZones();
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
    CustomZone? HighlightedZone,
    PixelRect? MergedRect = null,
    string? MergedLabel = null)
{
    public static DragOverlayState Hidden { get; } = new(false, null, [], null, null, null);
}

public sealed record DragSnapCommit(
    nint Hwnd,
    CustomZone Zone,
    MonitorSnapshot TargetMonitor,
    PixelRect TargetVisibleRect,
    string? DisplayLabel = null);

/// <summary>
/// Pure, unit-testable state machine for Shift+Drag snap:
/// - Rejects keyboard-initiated move/size (VK_LBUTTON not down)
/// - Rejects border-initiated resize via WM_NCHITTEST (HTLEFT..HTBOTTOMRIGHT)
/// - Uses Anchoring-Edge consecutive ticks (>= 2) with DPI-transition exemption
/// - Cancels on Escape or endRect == initialRect (±1px)
/// - Commits using latched state within <= 50ms of last poll
/// - v1.2 UX: HoldShift vs ToggleShiftTap, SnapToNearestZone fallback, Shift+Ctrl adjacent zone merge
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
    private readonly Func<DragSnapOptions> _optionsProvider;

    private nint _trackedHwnd;
    private PixelRect _initialRect;
    private PixelRect _prevRect;
    private uint _prevMonitorDpi;
    private int _anchoredResizeTicks;
    private bool _escapeCancelled;

    // Toggle-tap & Ctrl-merge state (v1.2)
    private bool _prevShiftDown;
    private bool _toggledActive;
    private CustomZone? _mergeAnchorZone;
    private PixelRect _mergeAnchorRect;
    private nint _mergeAnchorMonitorHandle;

    private DateTimeOffset _lastPollUtc;
    private bool _hasPolled;
    private bool _latchedActive;
    private CustomZone? _latchedHitZone;
    private PixelRect _latchedHitRect;
    private string? _latchedDisplayLabel;
    private MonitorSnapshot? _latchedMonitor;

    public DragSnapPhase Phase { get; private set; } = DragSnapPhase.Idle;
    public nint TrackedHwnd => _trackedHwnd;
    public DragOverlayState CurrentOverlay { get; private set; } = DragOverlayState.Hidden;

    public DragSnapStateMachine(
        IClock clock,
        IDragEnvironmentProbe probe,
        Func<DragSnapOptions>? optionsProvider = null)
    {
        _clock = clock;
        _probe = probe;
        _optionsProvider = optionsProvider ?? (() => DragSnapOptions.Default);
    }

    public bool OnMoveSizeStart(nint hwnd)
    {
        ResetInternal();

        if (hwnd == 0)
            return false;

        if (!_probe.IsLeftMouseButtonDown())
            return false;

        if (!_probe.TryGetWindowRect(hwnd, out var startRect) || startRect.IsEmpty)
            return false;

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
        _prevShiftDown = _probe.IsShiftKeyDown();
        _toggledActive = _prevShiftDown && _optionsProvider().Mode == SnapActivationMode.ToggleShiftTap;
        Phase = DragSnapPhase.Tracking;
        CurrentOverlay = DragOverlayState.Hidden;
        return true;
    }

    public DragOverlayState OnPollTick()
    {
        if (Phase is DragSnapPhase.Idle or DragSnapPhase.Cancelled || _trackedHwnd == 0)
            return DragOverlayState.Hidden;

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

        // Anchoring-Edge resize detection (with DPI transition exemption)
        if (curDpi != _prevMonitorDpi)
        {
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
                    _anchoredResizeTicks = 0;
                }
            }
            else if (movedInParallel)
            {
                _anchoredResizeTicks = 0;
            }

            _prevRect = curRect;
        }

        var options = _optionsProvider();
        var now = _clock.UtcNow;
        bool shiftDown = _probe.IsShiftKeyDown();

        bool snapActive;
        if (options.Mode == SnapActivationMode.ToggleShiftTap)
        {
            if (shiftDown && !_prevShiftDown)
                _toggledActive = !_toggledActive;
            _prevShiftDown = shiftDown;
            snapActive = _toggledActive;
        }
        else
        {
            _prevShiftDown = shiftDown;
            snapActive = shiftDown;
        }

        _lastPollUtc = now;
        _hasPolled = true;
        _latchedActive = snapActive;

        if (!snapActive)
        {
            ClearLatchAndMerge();
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        if (!_probe.TryGetCursorPos(out int cursorX, out int cursorY))
        {
            ClearLatchAndMerge();
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var cursorMonitor = _probe.GetMonitorFromPoint(cursorX, cursorY) ?? winMonitor;
        if (cursorMonitor is null)
        {
            ClearLatchAndMerge();
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var activeZones = _probe.GetActiveSnapZones(cursorMonitor);
        var projected = new List<(CustomZone Zone, PixelRect Rect)>(activeZones.Count);
        foreach (var zone in activeZones)
        {
            if (!zone.EnableDragSnap) continue;
            var computed = LayoutMath.ComputeCustomZoneRect(cursorMonitor, zone, options.ScreenMarginDip, options.WindowGapDip);
            projected.Add((zone, computed.Rect));
        }

        if (projected.Count == 0)
        {
            ClearLatchAndMerge();
            _latchedMonitor = cursorMonitor;
            Phase = DragSnapPhase.Tracking;
            CurrentOverlay = DragOverlayState.Hidden;
            return CurrentOverlay;
        }

        var hitZone = LayoutMath.ResolveHitZone(projected, cursorX, cursorY);
        if (hitZone is null && options.SnapToNearestZone)
        {
            hitZone = LayoutMath.ResolveNearestZone(projected, cursorX, cursorY);
        }

        PixelRect targetRect = hitZone is null
            ? PixelRect.Empty
            : projected.First(p => p.Zone.Id == hitZone.Id).Rect;

        PixelRect? mergedRect = null;
        string? mergedLabel = null;

        // v1.2 Shift+Ctrl adjacent zone merge
        bool ctrlDown = options.EnableAdjacentZoneMerge && _probe.IsControlKeyDown();
        if (ctrlDown && hitZone is not null)
        {
            if (_mergeAnchorZone is null || _mergeAnchorMonitorHandle != cursorMonitor.Handle)
            {
                _mergeAnchorZone = hitZone;
                _mergeAnchorRect = targetRect;
                _mergeAnchorMonitorHandle = cursorMonitor.Handle;
            }
            else if (!string.Equals(_mergeAnchorZone.Id, hitZone.Id, StringComparison.Ordinal))
            {
                var union = PixelRect.Union(_mergeAnchorRect, targetRect);
                mergedRect = union;
                mergedLabel = $"#{_mergeAnchorZone.Order + 1} + #{hitZone.Order + 1} 병합";
                targetRect = union;
            }
        }
        else
        {
            _mergeAnchorZone = null;
            _mergeAnchorRect = PixelRect.Empty;
            _mergeAnchorMonitorHandle = 0;
        }

        _latchedMonitor = cursorMonitor;
        _latchedHitZone = hitZone;
        _latchedHitRect = targetRect;
        _latchedDisplayLabel = mergedLabel ?? hitZone?.Name;

        Phase = DragSnapPhase.OverlayActive;
        CurrentOverlay = new DragOverlayState(true, cursorMonitor, projected, hitZone, mergedRect, mergedLabel);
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

            if (_probe.TryGetWindowRect(hwnd, out var endRect) &&
                endRect.EqualsWithinTolerance(_initialRect, 1))
            {
                return null;
            }

            if (!_hasPolled || !_latchedActive || _latchedHitZone is null || _latchedMonitor is null || _latchedHitRect.IsEmpty)
                return null;

            var ageMs = (_clock.UtcNow - _lastPollUtc).TotalMilliseconds;
            if (ageMs < 0 || ageMs > ShiftLatchMaxAgeMs)
                return null;

            return new DragSnapCommit(hwnd, _latchedHitZone, _latchedMonitor, _latchedHitRect, _latchedDisplayLabel);
        }
        finally
        {
            ResetInternal();
        }
    }

    public void ForceCancel() => ResetInternal();

    private void ClearLatchAndMerge()
    {
        _latchedHitZone = null;
        _latchedHitRect = PixelRect.Empty;
        _latchedDisplayLabel = null;
        _latchedMonitor = null;
        _mergeAnchorZone = null;
        _mergeAnchorRect = PixelRect.Empty;
        _mergeAnchorMonitorHandle = 0;
    }

    private void CancelActiveDrag()
    {
        Phase = DragSnapPhase.Cancelled;
        _latchedActive = false;
        _toggledActive = false;
        ClearLatchAndMerge();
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
        _latchedActive = false;
        _prevShiftDown = false;
        _toggledActive = false;
        ClearLatchAndMerge();
        Phase = DragSnapPhase.Idle;
        CurrentOverlay = DragOverlayState.Hidden;
    }
}
