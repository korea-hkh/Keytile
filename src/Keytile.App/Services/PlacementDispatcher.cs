using System.Collections.Concurrent;
using Keytile.App.Models;

namespace Keytile.App.Services;

/// <summary>
/// ThreadPool-isolated placement dispatcher:
/// 1) _inFlightByHwnd prevents spawning any second worker thread for an already-hung HWND (0 thread accumulation).
/// 2) 500ms timeout isolates hung HWNDs without blocking healthy HWNDs.
/// 3) Monotonic PlacementEpoch cancels pending +120ms verification on new hotkey or MOVESIZESTART.
/// </summary>
public sealed class PlacementDispatcher : IDisposable
{
    public const int DefaultHungTimeoutMs = 500;
    public const int DefaultPostVerifyDelayMs = 120;

    private readonly IWindowOperations _ops;
    private readonly WindowManagerService _windowManager;
    private readonly DiagnosticsService? _diagnostics;
    private readonly int _hungTimeoutMs;
    private readonly int _postVerifyDelayMs;

    private readonly ConcurrentDictionary<nint, byte> _inFlightByHwnd = new();
    private readonly ConcurrentDictionary<nint, long> _epochsByHwnd = new();
    private readonly ConcurrentDictionary<nint, CancellationTokenSource> _verifyCtsByHwnd = new();
    private bool _disposed;

    public int InFlightCount => _inFlightByHwnd.Count;

    public PlacementDispatcher(
        IWindowOperations ops,
        WindowManagerService windowManager,
        DiagnosticsService? diagnostics = null,
        int hungTimeoutMs = DefaultHungTimeoutMs,
        int postVerifyDelayMs = DefaultPostVerifyDelayMs)
    {
        _ops = ops;
        _windowManager = windowManager;
        _diagnostics = diagnostics;
        _hungTimeoutMs = hungTimeoutMs;
        _postVerifyDelayMs = postVerifyDelayMs;
    }

    /// <summary>
    /// Increments the HWND's epoch and cancels any pending +120ms post-verification task.
    /// Must be called on MOVESIZESTART and before every new placement.
    /// </summary>
    public long InvalidateEpoch(nint hwnd)
    {
        long nextEpoch = _epochsByHwnd.AddOrUpdate(hwnd, 1, (_, prev) => prev + 1);
        if (_verifyCtsByHwnd.TryRemove(hwnd, out var prevCts))
        {
            try
            {
                prevCts.Cancel();
                prevCts.Dispose();
            }
            catch
            {
                // Ignore race disposal.
            }
        }
        return nextEpoch;
    }

    public long GetCurrentEpoch(nint hwnd) =>
        _epochsByHwnd.TryGetValue(hwnd, out var epoch) ? epoch : 0;

    public bool IsHwndInFlight(nint hwnd) => _inFlightByHwnd.ContainsKey(hwnd);

    public Task<PlacementExecutionResult> DispatchForegroundSplitAsync(SplitPresetId presetId)
    {
        nint hwnd = _ops.GetForegroundRootWindow();
        if (hwnd == 0)
            return Task.FromResult(new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0));

        var monitor = _ops.GetMonitorFromWindow(hwnd);
        if (monitor is null)
            return Task.FromResult(new PlacementExecutionResult(PlacementOutcome.Failed, PixelRect.Empty, false, false, 0));

        var targetRect = LayoutMath.ComputeSplitRect(monitor.WorkArea, presetId);
        return DispatchAsync(hwnd, monitor, targetRect, isFromDragSnap: false);
    }

    public Task<PlacementExecutionResult> DispatchForegroundCustomZoneAsync(CustomZone zone)
    {
        nint hwnd = _ops.GetForegroundRootWindow();
        if (hwnd == 0)
            return Task.FromResult(new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0));

        var monitor = _ops.GetMonitorFromWindow(hwnd);
        if (monitor is null)
            return Task.FromResult(new PlacementExecutionResult(PlacementOutcome.Failed, PixelRect.Empty, false, false, 0));

        var computed = LayoutMath.ComputeCustomZoneRect(monitor, zone);
        return DispatchAsync(hwnd, monitor, computed.Rect, isFromDragSnap: false);
    }

    public async Task<PlacementExecutionResult> DispatchAsync(
        nint hwnd,
        MonitorSnapshot targetMonitor,
        PixelRect targetVisible,
        bool isFromDragSnap)
    {
        if (_disposed || hwnd == 0 || targetVisible.IsEmpty)
            return new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, targetVisible, false, false, 0);

        long epoch = InvalidateEpoch(hwnd);

        // Non-accumulating in-flight guard: never spawn another thread while this HWND is already executing/hung.
        if (!_inFlightByHwnd.TryAdd(hwnd, 0))
        {
            _diagnostics?.Warn("Placement", "Rejected re-entrant placement on in-flight/hung HWND.");
            return new PlacementExecutionResult(PlacementOutcome.TargetHung, targetVisible, false, false, 0);
        }

        if (_ops.IsHungAppWindow(hwnd))
        {
            _inFlightByHwnd.TryRemove(hwnd, out _);
            _diagnostics?.Warn("Placement", "Skipped placement: target HWND reported hung.");
            return new PlacementExecutionResult(PlacementOutcome.TargetHung, targetVisible, false, false, 0);
        }

        // Run synchronously on an isolated ThreadPool work item so hung HWNDs never stall UI or healthy HWNDs.
        Task<PlacementExecutionResult> workTask = Task.Run(() =>
        {
            try
            {
                return _windowManager.ExecuteInitialPlacement(hwnd, targetMonitor, targetVisible, isFromDragSnap);
            }
            catch (Exception ex)
            {
                _diagnostics?.Error("Placement", "Unexpected error during window placement.", ex);
                return new PlacementExecutionResult(PlacementOutcome.Failed, targetVisible, false, false, 0);
            }
            finally
            {
                // Release in-flight lock ONLY when the actual Win32 call has returned.
                _inFlightByHwnd.TryRemove(hwnd, out _);
            }
        });

        Task completed = await Task.WhenAny(workTask, Task.Delay(_hungTimeoutMs)).ConfigureAwait(false);
        if (completed != workTask)
        {
            // Keep hwnd in _inFlightByHwnd until workTask eventually unblocks!
            _diagnostics?.Warn("Placement", $"Placement timed out after {_hungTimeoutMs}ms; isolated hung HWND.");
            return new PlacementExecutionResult(PlacementOutcome.TargetHung, targetVisible, false, false, _hungTimeoutMs);
        }

        var result = await workTask.ConfigureAwait(false);

        if ((result.Outcome == PlacementOutcome.Success || result.Outcome == PlacementOutcome.ConstrainedByApp) &&
            result.ShouldScheduleAsyncVerify &&
            !_disposed)
        {
            SchedulePostVerify(hwnd, epoch, targetMonitor, result.ExpectedVisibleRect, result.IsConstrainedByApp);
        }

        return result;
    }

    private void SchedulePostVerify(
        nint hwnd,
        long capturedEpoch,
        MonitorSnapshot targetMonitor,
        PixelRect expectedVisible,
        bool isConstrainedByApp)
    {
        var cts = new CancellationTokenSource();
        var prev = _verifyCtsByHwnd.AddOrUpdate(hwnd, cts, (_, old) =>
        {
            try { old.Cancel(); old.Dispose(); } catch { }
            return cts;
        });

        // If another epoch superseded us before AddOrUpdate finished, cancel immediately.
        if (GetCurrentEpoch(hwnd) != capturedEpoch)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_postVerifyDelayMs, cts.Token).ConfigureAwait(false);

                if (cts.IsCancellationRequested || _disposed)
                    return;

                if (GetCurrentEpoch(hwnd) != capturedEpoch)
                    return;

                if (!_inFlightByHwnd.TryAdd(hwnd, 0))
                    return;

                try
                {
                    if (GetCurrentEpoch(hwnd) != capturedEpoch)
                        return;

                    _windowManager.ExecutePostVerifyPass(hwnd, targetMonitor, expectedVisible, isConstrainedByApp);
                }
                finally
                {
                    _inFlightByHwnd.TryRemove(hwnd, out _);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded by a newer hotkey or MOVESIZESTART.
            }
            catch (Exception ex)
            {
                _diagnostics?.Error("Placement", "Post-verify pass error.", ex);
            }
            finally
            {
                if (_verifyCtsByHwnd.TryGetValue(hwnd, out var current) && ReferenceEquals(current, cts))
                    _verifyCtsByHwnd.TryRemove(hwnd, out _);
                try { cts.Dispose(); } catch { }
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _verifyCtsByHwnd)
        {
            try
            {
                kv.Value.Cancel();
                kv.Value.Dispose();
            }
            catch
            {
                // Ignore disposal error.
            }
        }
        _verifyCtsByHwnd.Clear();
    }
}
