using System.Runtime.InteropServices;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public enum PlacementOutcome
{
    Success,
    ConstrainedByApp,
    IgnoredNotManageable,
    IgnoredFullscreen,
    TargetHung,
    AccessDenied,
    Failed
}

public sealed record PlacementExecutionResult(
    PlacementOutcome Outcome,
    PixelRect ExpectedVisibleRect,
    bool IsConstrainedByApp,
    bool ShouldScheduleAsyncVerify,
    long ElapsedMs);

public interface IWindowOperations
{
    bool IsWindow(nint hwnd);
    bool IsHungAppWindow(nint hwnd);
    bool IsManageableWindow(nint hwnd);
    bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor);
    bool IsToolWindow(nint hwnd);
    nint GetForegroundRootWindow();
    IReadOnlyList<MonitorSnapshot> GetAllMonitors() => GetPrimaryMonitor() is { } p ? [p] : [];
    MonitorSnapshot? GetMonitorFromWindow(nint hwnd);
    MonitorSnapshot? GetPrimaryMonitor();
    bool TryGetWindowRect(nint hwnd, out PixelRect rect);
    bool TryGetExtendedFrameBounds(nint hwnd, out PixelRect rect);
    bool TryGetWindowShowCmd(nint hwnd, out uint showCmd);
    bool RestoreWithPlacement(nint hwnd, PixelRect rcNormalPosition, out int lastError);
    bool SetWindowPos(nint hwnd, int x, int y, int width, int height, bool noSize, out int lastError);
    bool ShowWindowMaximize(nint hwnd) => false;
    bool ShowWindowRestore(nint hwnd) => false;
}

public sealed class Win32WindowOperations : IWindowOperations
{
    private readonly IMonitorService _monitors;
    private readonly IWindowFilterService _filter;

    public Win32WindowOperations(IMonitorService monitors, IWindowFilterService filter)
    {
        _monitors = monitors;
        _filter = filter;
    }

    public bool IsWindow(nint hwnd) => hwnd != 0 && NativeMethods.IsWindow(hwnd);
    public bool IsHungAppWindow(nint hwnd) => hwnd != 0 && NativeMethods.IsHungAppWindow(hwnd);
    public bool IsManageableWindow(nint hwnd) => _filter.IsManageableWindow(hwnd);
    public bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor) => _filter.IsWindowFullscreen(hwnd, monitor);

    public bool IsToolWindow(nint hwnd)
    {
        uint exStyle = unchecked((uint)NativeMethods.GetWindowLongPtr(hwnd, NativeConstants.GWL_EXSTYLE));
        return (exStyle & NativeConstants.WS_EX_TOOLWINDOW) != 0;
    }

    public nint GetForegroundRootWindow()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0) return 0;
        nint root = NativeMethods.GetAncestor(fg, NativeConstants.GA_ROOT);
        return root != 0 ? root : fg;
    }

    public IReadOnlyList<MonitorSnapshot> GetAllMonitors() => _monitors.GetAllMonitors();
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => _monitors.FromWindow(hwnd);
    public MonitorSnapshot? GetPrimaryMonitor() => _monitors.GetPrimaryMonitor();

    public bool TryGetWindowRect(nint hwnd, out PixelRect rect)
    {
        if (NativeMethods.GetWindowRect(hwnd, out var r))
        {
            rect = r.ToPixelRect();
            return true;
        }
        rect = PixelRect.Empty;
        return false;
    }

    public bool TryGetExtendedFrameBounds(nint hwnd, out PixelRect rect)
    {
        int hr = NativeMethods.DwmGetWindowAttribute(
            hwnd,
            NativeConstants.DWMWA_EXTENDED_FRAME_BOUNDS,
            out RECT r,
            Marshal.SizeOf<RECT>());
        if (hr == 0)
        {
            rect = r.ToPixelRect();
            return true;
        }
        rect = PixelRect.Empty;
        return false;
    }

    public bool TryGetWindowShowCmd(nint hwnd, out uint showCmd)
    {
        var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (NativeMethods.GetWindowPlacement(hwnd, ref wp))
        {
            showCmd = wp.showCmd;
            return true;
        }
        showCmd = NativeConstants.SW_SHOWNORMAL;
        return false;
    }

    public bool RestoreWithPlacement(nint hwnd, PixelRect rcNormalPosition, out int lastError)
    {
        var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref wp))
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        wp.showCmd = NativeConstants.SW_SHOWNORMAL;
        wp.rcNormalPosition = RECT.FromPixelRect(rcNormalPosition);
        bool ok = NativeMethods.SetWindowPlacement(hwnd, ref wp);
        lastError = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public bool SetWindowPos(nint hwnd, int x, int y, int width, int height, bool noSize, out int lastError)
    {
        uint flags = NativeConstants.SWP_NOZORDER | NativeConstants.SWP_NOACTIVATE;
        if (noSize)
            flags |= NativeConstants.SWP_NOSIZE;

        bool ok = NativeMethods.SetWindowPos(hwnd, 0, x, y, width, height, flags);
        lastError = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public bool ShowWindowMaximize(nint hwnd) =>
        NativeMethods.ShowWindow(hwnd, NativeConstants.SW_SHOWMAXIMIZED);

    public bool ShowWindowRestore(nint hwnd) =>
        NativeMethods.ShowWindow(hwnd, NativeConstants.SW_RESTORE);
}

/// <summary>
/// Executes precision DWM-aware window placement, restore, cross-DPI 2-pass correction,
/// post-clamping, and +120ms verification pass. Always invoked off the UI thread via PlacementDispatcher.
/// </summary>
public sealed class WindowManagerService
{
    private readonly IWindowOperations _ops;
    private readonly DiagnosticsService? _diagnostics;
    private readonly WindowHistoryService? _history;

    public WindowManagerService(
        IWindowOperations ops,
        DiagnosticsService? diagnostics = null,
        WindowHistoryService? history = null)
    {
        _ops = ops;
        _diagnostics = diagnostics;
        _history = history;
    }

    public PlacementExecutionResult ExecuteInitialPlacement(
        nint hwnd,
        MonitorSnapshot targetMonitor,
        PixelRect targetVisible,
        bool isFromDragSnap,
        bool recordUndoSnapshot = true)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (!_ops.IsWindow(hwnd) || !_ops.IsManageableWindow(hwnd))
            return new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, targetVisible, false, false, sw.ElapsedMilliseconds);

        if (_ops.IsHungAppWindow(hwnd))
            return new PlacementExecutionResult(PlacementOutcome.TargetHung, targetVisible, false, false, sw.ElapsedMilliseconds);

        var currentMonitor = _ops.GetMonitorFromWindow(hwnd) ?? targetMonitor;
        if (_ops.IsWindowFullscreen(hwnd, currentMonitor))
            return new PlacementExecutionResult(PlacementOutcome.IgnoredFullscreen, targetVisible, false, false, sw.ElapsedMilliseconds);

        // 1. Capture pre-placement snapshot for v1.2 Undo & restore maximized/minimized if needed
        bool wasMaximizedOrMinimized = false;
        bool wasMaximized = false;
        if (_ops.TryGetWindowShowCmd(hwnd, out uint showCmd))
        {
            wasMaximized = showCmd == NativeConstants.SW_SHOWMAXIMIZED;
            wasMaximizedOrMinimized = wasMaximized || showCmd == NativeConstants.SW_SHOWMINIMIZED;
        }

        if (recordUndoSnapshot && _history is not null)
        {
            var preVisible = MeasureLiveVisibleRect(hwnd, PixelRect.Empty);
            if (!preVisible.IsEmpty)
                _history.RecordSnapshot(hwnd, new WindowStateSnapshot(preVisible, wasMaximized, currentMonitor.Handle));
        }

        if (wasMaximizedOrMinimized)
        {
            var primaryWork = _ops.GetPrimaryMonitor()?.WorkArea ?? targetMonitor.WorkArea;
            bool isTool = _ops.IsToolWindow(hwnd);
            var rcNormal = WindowPlacementPlanner.ComputeNormalPositionForPlacement(
                targetVisible,
                primaryWork,
                isTool);

            if (!_ops.RestoreWithPlacement(hwnd, rcNormal, out int restoreErr))
            {
                if (restoreErr == NativeConstants.ERROR_ACCESS_DENIED)
                    return new PlacementExecutionResult(PlacementOutcome.AccessDenied, targetVisible, false, false, sw.ElapsedMilliseconds);
            }
        }

        // 2. Measure live per-window DWM insets & apply 1st SetWindowPos
        var insets = MeasureLiveInsets(hwnd);
        var outer = WindowPlacementPlanner.ApplyDwmInsets(targetVisible, insets);

        if (!_ops.SetWindowPos(hwnd, outer.Left, outer.Top, outer.Width, outer.Height, noSize: false, out int err1))
        {
            var outcome = err1 == NativeConstants.ERROR_ACCESS_DENIED
                ? PlacementOutcome.AccessDenied
                : PlacementOutcome.Failed;
            _diagnostics?.Warn("Placement", $"SetWindowPos(pass1) failed err={err1}");
            return new PlacementExecutionResult(outcome, targetVisible, false, false, sw.ElapsedMilliseconds);
        }

        // 3. Immediate 2nd pass for cross-DPI move or post-maximize restore
        bool crossDpi = currentMonitor.DpiX != targetMonitor.DpiX;
        var actualVisible = MeasureLiveVisibleRect(hwnd, targetVisible);

        if (WindowPlacementPlanner.NeedsImmediateSecondPass(
            wasMaximizedOrMinimized,
            currentMonitor.DpiX,
            targetMonitor.DpiX,
            targetVisible,
            actualVisible))
        {
            insets = MeasureLiveInsets(hwnd);
            outer = WindowPlacementPlanner.ApplyDwmInsets(targetVisible, insets);
            _ops.SetWindowPos(hwnd, outer.Left, outer.Top, outer.Width, outer.Height, noSize: false, out _);
            actualVisible = MeasureLiveVisibleRect(hwnd, targetVisible);
        }

        // 4. Post-clamp for min/max track size constraints
        var clampPlan = LayoutMath.PlanPostClamp(targetMonitor.WorkArea, targetVisible, actualVisible);
        var expectedVisible = targetVisible;

        if (clampPlan.NeedsShift)
        {
            insets = MeasureLiveInsets(hwnd);
            _ops.SetWindowPos(
                hwnd,
                clampPlan.TargetLeft - insets.Left,
                clampPlan.TargetTop - insets.Top,
                0,
                0,
                noSize: true,
                out _);

            expectedVisible = PixelRect.FromXYWH(
                clampPlan.TargetLeft,
                clampPlan.TargetTop,
                actualVisible.Width,
                actualVisible.Height);
        }

        sw.Stop();
        bool shouldAsyncVerify = crossDpi || isFromDragSnap || wasMaximizedOrMinimized;
        var finalOutcome = clampPlan.IsConstrainedByApp
            ? PlacementOutcome.ConstrainedByApp
            : PlacementOutcome.Success;

        return new PlacementExecutionResult(
            finalOutcome,
            expectedVisible,
            clampPlan.IsConstrainedByApp,
            shouldAsyncVerify,
            sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Single +120ms verification pass for async WM_DPICHANGED (Chrome/Electron) or OS Aero Snap intervention.
    /// </summary>
    public bool ExecutePostVerifyPass(
        nint hwnd,
        MonitorSnapshot targetMonitor,
        PixelRect expectedVisible,
        bool isConstrainedByApp)
    {
        if (!_ops.IsWindow(hwnd) || _ops.IsHungAppWindow(hwnd))
            return false;

        // If Aero Snap maximized the window at top edge after drop, restore first
        if (_ops.TryGetWindowShowCmd(hwnd, out uint showCmd) &&
            showCmd == NativeConstants.SW_SHOWMAXIMIZED)
        {
            var primaryWork = _ops.GetPrimaryMonitor()?.WorkArea ?? targetMonitor.WorkArea;
            var rcNormal = WindowPlacementPlanner.ComputeNormalPositionForPlacement(
                expectedVisible,
                primaryWork,
                _ops.IsToolWindow(hwnd));
            _ops.RestoreWithPlacement(hwnd, rcNormal, out _);
        }

        var actualVisible = MeasureLiveVisibleRect(hwnd, expectedVisible);
        if (!WindowPlacementPlanner.ShouldReapplyAfterVerify(expectedVisible, actualVisible, isConstrainedByApp))
            return false;

        var insets = MeasureLiveInsets(hwnd);
        var outer = WindowPlacementPlanner.ApplyDwmInsets(expectedVisible, insets);
        bool ok = _ops.SetWindowPos(hwnd, outer.Left, outer.Top, outer.Width, outer.Height, noSize: false, out _);
        _diagnostics?.Info("Placement", $"Post-verify correction applied (drift={actualVisible.MaxEdgeDelta(expectedVisible)}px, ok={ok}).");
        return ok;
    }

    private FrameInsets MeasureLiveInsets(nint hwnd)
    {
        if (!_ops.TryGetWindowRect(hwnd, out var winRect))
            return FrameInsets.Zero;

        PixelRect? ext = _ops.TryGetExtendedFrameBounds(hwnd, out var extRect) ? extRect : null;
        return WindowPlacementPlanner.MeasureDwmInsets(winRect, ext);
    }

    private PixelRect MeasureLiveVisibleRect(nint hwnd, PixelRect fallback)
    {
        if (_ops.TryGetExtendedFrameBounds(hwnd, out var extRect) && !extRect.IsEmpty)
            return extRect;
        if (_ops.TryGetWindowRect(hwnd, out var winRect) && !winRect.IsEmpty)
            return winRect;
        return fallback;
    }
}
