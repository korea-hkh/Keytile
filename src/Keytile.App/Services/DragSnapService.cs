using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public interface ISnapOverlayController
{
    void UpdateState(DragOverlayState state);
    void HideAll();
}

/// <summary>
/// Win32 implementation of IDragEnvironmentProbe using non-blocking queries (SendMessageTimeoutW 30ms).
/// </summary>
internal sealed class Win32DragEnvironmentProbe : IDragEnvironmentProbe
{
    private readonly IMonitorService _monitors;
    private readonly Func<MonitorSnapshot?, IReadOnlyList<CustomZone>> _activeZonesForMonitorProvider;

    public Win32DragEnvironmentProbe(
        IMonitorService monitors,
        Func<MonitorSnapshot?, IReadOnlyList<CustomZone>> activeZonesForMonitorProvider)
    {
        _monitors = monitors;
        _activeZonesForMonitorProvider = activeZonesForMonitorProvider;
    }

    public bool IsLeftMouseButtonDown() =>
        (NativeMethods.GetAsyncKeyState(NativeConstants.VK_LBUTTON) & 0x8000) != 0;

    public bool IsShiftKeyDown() =>
        (NativeMethods.GetAsyncKeyState(NativeConstants.VK_SHIFT) & 0x8000) != 0;

    public bool IsControlKeyDown() =>
        (NativeMethods.GetAsyncKeyState(NativeConstants.VK_CONTROL) & 0x8000) != 0;

    public bool IsEscapeKeyDown() =>
        (NativeMethods.GetAsyncKeyState(NativeConstants.VK_ESCAPE) & 0x8000) != 0;

    public bool TryGetCursorPos(out int x, out int y)
    {
        if (NativeMethods.GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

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

    public int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY)
    {
        nint lParam = (nint)((cursorY << 16) | (cursorX & 0xFFFF));
        nint ret = NativeMethods.SendMessageTimeoutW(
            hwnd,
            NativeConstants.WM_NCHITTEST,
            0,
            lParam,
            NativeConstants.SMTO_ABORTIFHUNG,
            30,
            out nint result);

        return ret != 0 ? result.ToInt32() : null;
    }

    public MonitorSnapshot? GetMonitorFromPoint(int x, int y) => _monitors.FromPoint(x, y);
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => _monitors.FromWindow(hwnd);
    public IReadOnlyList<CustomZone> GetActiveSnapZones() => _activeZonesForMonitorProvider(null);
    public IReadOnlyList<CustomZone> GetActiveSnapZones(MonitorSnapshot? monitor) => _activeZonesForMonitorProvider(monitor);
}

/// <summary>
/// [v1.0 Beta] Shift+Drag snap service using SetWinEventHook (MOVESIZESTART..END, WINEVENT_OUTOFCONTEXT)
/// plus a 16ms DispatcherTimer active ONLY during an active window drag. Zero global low-level hooks.
/// </summary>
public sealed class DragSnapService : IDisposable
{
    private readonly IWindowFilterService _windowFilter;
    private readonly PlacementDispatcher _placementDispatcher;
    private readonly ISnapOverlayController _overlayController;
    private readonly DiagnosticsService? _diagnostics;

    private readonly DragSnapStateMachine _stateMachine;
    private readonly DispatcherTimer _pollTimer;
    private readonly NativeMethods.WinEventDelegate _winEventDelegate; // strong ref prevents GC collection

    private nint _hWinEventHook;
    private bool _enabled;
    private bool _disposed;

    public bool IsEnabled => _enabled;

    public event Action<DragSnapCommit>? SnapCommitted;

    public DragSnapService(
        IMonitorService monitors,
        IWindowFilterService windowFilter,
        PlacementDispatcher placementDispatcher,
        ISnapOverlayController overlayController,
        Func<MonitorSnapshot?, IReadOnlyList<CustomZone>> activeZonesForMonitorProvider,
        Func<DragSnapOptions>? optionsProvider = null,
        DiagnosticsService? diagnostics = null)
    {
        _windowFilter = windowFilter;
        _placementDispatcher = placementDispatcher;
        _overlayController = overlayController;
        _diagnostics = diagnostics;

        var probe = new Win32DragEnvironmentProbe(monitors, activeZonesForMonitorProvider);
        _stateMachine = new DragSnapStateMachine(SystemClock.Instance, probe, optionsProvider);

        _pollTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _pollTimer.Tick += OnPollTick;

        _winEventDelegate = OnWinEvent;
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled)
            return;

        _enabled = enabled;
        if (enabled)
        {
            InstallHook();
        }
        else
        {
            UninstallHook();
            StopTrackingAndHide();
        }
    }

    private void InstallHook()
    {
        if (_hWinEventHook != 0)
            return;

        _hWinEventHook = NativeMethods.SetWinEventHook(
            NativeConstants.EVENT_SYSTEM_MOVESIZESTART,
            NativeConstants.EVENT_SYSTEM_MOVESIZEEND,
            0,
            _winEventDelegate,
            0,
            0,
            NativeConstants.WINEVENT_OUTOFCONTEXT | NativeConstants.WINEVENT_SKIPOWNPROCESS);

        if (_hWinEventHook == 0)
        {
            _diagnostics?.Warn("DragSnap", "SetWinEventHook failed to register.");
        }
    }

    private void UninstallHook()
    {
        if (_hWinEventHook != 0)
        {
            NativeMethods.UnhookWinEvent(_hWinEventHook);
            _hWinEventHook = 0;
        }
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!_enabled || _disposed || hwnd == 0 || idObject != 0)
            return;

        if (eventType == NativeConstants.EVENT_SYSTEM_MOVESIZESTART)
        {
            // Immediately invalidate any pending +120ms post-verify for this HWND
            _placementDispatcher.InvalidateEpoch(hwnd);

            if (!_windowFilter.IsManageableWindow(hwnd))
                return;

            if (_stateMachine.OnMoveSizeStart(hwnd))
            {
                _pollTimer.Start();
            }
        }
        else if (eventType == NativeConstants.EVENT_SYSTEM_MOVESIZEEND)
        {
            _pollTimer.Stop();
            var commit = _stateMachine.OnMoveSizeEnd(hwnd);
            _overlayController.HideAll();

            if (commit is not null)
            {
                _ = _placementDispatcher.DispatchAsync(
                    commit.Hwnd,
                    commit.TargetMonitor,
                    commit.TargetVisibleRect,
                    isFromDragSnap: true);
                SnapCommitted?.Invoke(commit);
            }
        }
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!_enabled || _disposed)
        {
            StopTrackingAndHide();
            return;
        }

        var overlayState = _stateMachine.OnPollTick();
        if (_stateMachine.Phase is DragSnapPhase.Cancelled or DragSnapPhase.Idle)
        {
            _pollTimer.Stop();
            _overlayController.HideAll();
            return;
        }

        _overlayController.UpdateState(overlayState);
    }

    private void StopTrackingAndHide()
    {
        _pollTimer.Stop();
        _stateMachine.ForceCancel();
        _overlayController.HideAll();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        UninstallHook();
        _stateMachine.ForceCancel();
        _overlayController.HideAll();
    }
}
