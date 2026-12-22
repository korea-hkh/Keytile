using Keytile.App.Models;
using Keytile.App.Views;

namespace Keytile.App.Services;

/// <summary>
/// Maintains one 1x1 pre-warmed SnapOverlayWindow per connected HMonitor.
/// Expands only the active cursor monitor during Shift+Drag and shrinks back to 1x1 on hide.
/// </summary>
public sealed class SnapOverlayManager : ISnapOverlayController, IDisposable
{
    private readonly IMonitorService _monitors;
    private readonly Dictionary<nint, SnapOverlayWindow> _windowsByMonitor = [];
    private nint _activeMonitorHandle;
    private bool _disposed;

    public SnapOverlayManager(IMonitorService monitors)
    {
        _monitors = monitors;
    }

    public void PreWarmAllMonitors()
    {
        if (_disposed) return;

        var currentMonitors = _monitors.GetAllMonitors();
        var activeHandles = currentMonitors.Select(m => m.Handle).ToHashSet();

        // Dispose overlays for disconnected monitors
        foreach (nint staleHandle in _windowsByMonitor.Keys.Where(h => !activeHandles.Contains(h)).ToList())
        {
            if (_windowsByMonitor.Remove(staleHandle, out var staleWin))
            {
                try { staleWin.Close(); } catch { }
            }
        }

        // Pre-warm 1x1 overlay per connected monitor
        foreach (var mon in currentMonitors)
        {
            if (!_windowsByMonitor.ContainsKey(mon.Handle))
            {
                var win = new SnapOverlayWindow();
                win.PreWarm();
                _windowsByMonitor[mon.Handle] = win;
            }
        }
    }

    public void UpdateState(DragOverlayState state)
    {
        if (_disposed) return;

        if (!state.IsVisible || state.Monitor is null || state.Zones.Count == 0)
        {
            HideAll();
            return;
        }

        nint targetHandle = state.Monitor.Handle;

        // If cursor moved to a different monitor, immediately shrink the previous monitor's overlay
        if (_activeMonitorHandle != 0 && _activeMonitorHandle != targetHandle)
        {
            if (_windowsByMonitor.TryGetValue(_activeMonitorHandle, out var prevWin))
                prevWin.HideAndShrink();
        }

        if (!_windowsByMonitor.TryGetValue(targetHandle, out var targetWin))
        {
            targetWin = new SnapOverlayWindow();
            targetWin.PreWarm();
            _windowsByMonitor[targetHandle] = targetWin;
        }

        _activeMonitorHandle = targetHandle;
        targetWin.ShowZones(state.Monitor, state.Zones, state.HighlightedZone?.Id, SnapOverlayRenderMode.ZonesOverlay, state.MergedRect, state.MergedLabel);
    }

    /// <summary>
    /// Shows a live dimmed spotlight cutout on <paramref name="monitor"/> while dragging/resizing inside preview.
    /// Keeps <paramref name="mainWindowHwnd"/> bright on top when both are on the same monitor.
    /// </summary>
    public void ShowSpotlight(
        MonitorSnapshot monitor,
        CustomZone zone,
        PixelRect zoneRect,
        nint mainWindowHwnd)
    {
        if (_disposed) return;

        nint targetHandle = monitor.Handle;
        if (_activeMonitorHandle != 0 && _activeMonitorHandle != targetHandle)
        {
            if (_windowsByMonitor.TryGetValue(_activeMonitorHandle, out var prevWin))
                prevWin.HideAndShrink();
        }

        if (!_windowsByMonitor.TryGetValue(targetHandle, out var targetWin))
        {
            targetWin = new SnapOverlayWindow();
            targetWin.PreWarm();
            _windowsByMonitor[targetHandle] = targetWin;
        }

        // Only demote beneath MainWindow when MainWindow actually sits on the same monitor;
        // on a secondary monitor, topmost spotlight shows clearly above other apps.
        nint insertAfter = 0;
        if (mainWindowHwnd != 0)
        {
            var mainMon = _monitors.FromWindow(mainWindowHwnd);
            if (mainMon is not null && mainMon.Handle == targetHandle)
                insertAfter = mainWindowHwnd;
        }

        _activeMonitorHandle = targetHandle;
        targetWin.ShowSpotlight(monitor, zone, zoneRect, insertAfter);
    }

    public void HideAll()
    {
        _activeMonitorHandle = 0;
        foreach (var win in _windowsByMonitor.Values)
        {
            win.HideAndShrink();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var win in _windowsByMonitor.Values)
        {
            try
            {
                win.HideAndShrink();
                win.Close();
            }
            catch
            {
                // Ignore shutdown race.
            }
        }
        _windowsByMonitor.Clear();
    }
}
