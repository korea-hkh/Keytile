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
    private readonly WindowHistoryService _history;
    private readonly IClock _clock;
    private readonly DiagnosticsService? _diagnostics;
    private readonly int _hungTimeoutMs;
    private readonly int _postVerifyDelayMs;

    private readonly ConcurrentDictionary<nint, byte> _inFlightByHwnd = new();
    private readonly ConcurrentDictionary<nint, long> _epochsByHwnd = new();
    private readonly ConcurrentDictionary<nint, CancellationTokenSource> _verifyCtsByHwnd = new();
    private bool _disposed;

    public int InFlightCount => _inFlightByHwnd.Count;
    public WindowHistoryService History => _history;

    public PlacementDispatcher(
        IWindowOperations ops,
        WindowManagerService windowManager,
        DiagnosticsService? diagnostics = null,
        int hungTimeoutMs = DefaultHungTimeoutMs,
        int postVerifyDelayMs = DefaultPostVerifyDelayMs,
        WindowHistoryService? history = null,
        IClock? clock = null)
    {
        _ops = ops;
        _windowManager = windowManager;
        _diagnostics = diagnostics;
        _hungTimeoutMs = hungTimeoutMs;
        _postVerifyDelayMs = postVerifyDelayMs;
        _history = history ?? new WindowHistoryService();
        _clock = clock ?? SystemClock.Instance;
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

    public Task<PlacementExecutionResult> DispatchForegroundSplitAsync(SplitPresetId presetId) =>
        DispatchForegroundSplitWithInfoAsync(presetId, 0, 0, enableCycle: false).ContinueWith(t => t.Result.Result);

    public async Task<(PlacementExecutionResult Result, SplitPresetId AppliedPreset, MonitorSnapshot? Monitor)> DispatchForegroundSplitWithInfoAsync(
        SplitPresetId presetId,
        int screenMarginDip,
        int windowGapDip,
        bool enableCycle)
    {
        nint hwnd = _ops.GetForegroundRootWindow();
        if (hwnd == 0)
            return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), presetId, null);

        var monitor = _ops.GetMonitorFromWindow(hwnd);
        if (monitor is null)
            return (new PlacementExecutionResult(PlacementOutcome.Failed, PixelRect.Empty, false, false, 0), presetId, null);

        var applied = _history.ResolveCyclePreset(hwnd, presetId, enableCycle, _clock.UtcNow);
        var targetRect = LayoutMath.ComputeSplitRect(
            monitor.WorkArea,
            applied,
            monitor.ScaleX,
            monitor.ScaleY,
            screenMarginDip,
            windowGapDip);

        var res = await DispatchAsync(hwnd, monitor, targetRect, isFromDragSnap: false).ConfigureAwait(false);
        return (res, applied, monitor);
    }

    public Task<PlacementExecutionResult> DispatchForegroundCustomZoneAsync(CustomZone zone, int screenMarginDip = 0) =>
        DispatchForegroundCustomZoneWithInfoAsync(zone, screenMarginDip).ContinueWith(t => t.Result.Result);

    public async Task<(PlacementExecutionResult Result, MonitorSnapshot? Monitor)> DispatchForegroundCustomZoneWithInfoAsync(
        CustomZone zone,
        int screenMarginDip = 0)
    {
        nint hwnd = _ops.GetForegroundRootWindow();
        if (hwnd == 0)
            return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), null);

        var monitor = _ops.GetMonitorFromWindow(hwnd);
        if (monitor is null)
            return (new PlacementExecutionResult(PlacementOutcome.Failed, PixelRect.Empty, false, false, 0), null);

        _history.ResetCycle(hwnd);
        var computed = LayoutMath.ComputeCustomZoneRect(monitor, zone, screenMarginDip);
        var res = await DispatchAsync(hwnd, monitor, computed.Rect, isFromDragSnap: false).ConfigureAwait(false);
        return (res, monitor);
    }

    public async Task<(PlacementExecutionResult Result, string? OsdLabel, MonitorSnapshot? Monitor)> DispatchUtilityActionAsync(
        UtilityActionId actionId,
        int screenMarginDip = 0)
    {
        nint hwnd = _ops.GetForegroundRootWindow();
        if (hwnd == 0 || !_ops.IsWindow(hwnd) || !_ops.IsManageableWindow(hwnd))
            return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), null, null);

        var currentMonitor = _ops.GetMonitorFromWindow(hwnd);
        if (currentMonitor is null)
            return (new PlacementExecutionResult(PlacementOutcome.Failed, PixelRect.Empty, false, false, 0), null, null);

        if (_ops.IsWindowFullscreen(hwnd, currentMonitor))
            return (new PlacementExecutionResult(PlacementOutcome.IgnoredFullscreen, PixelRect.Empty, false, false, 0), null, currentMonitor);

        _history.ResetCycle(hwnd);

        switch (actionId)
        {
            case UtilityActionId.CenterWindow:
            {
                PixelRect curRect = _ops.TryGetExtendedFrameBounds(hwnd, out var ext) && !ext.IsEmpty
                    ? ext
                    : (_ops.TryGetWindowRect(hwnd, out var wr) ? wr : PixelRect.Empty);
                var paddedWork = LayoutMath.ApplyScreenMargin(currentMonitor.WorkArea, currentMonitor.ScaleX, currentMonitor.ScaleY, screenMarginDip);
                var centered = LayoutMath.ComputeCenteredRect(paddedWork, curRect);
                var res = await DispatchAsync(hwnd, currentMonitor, centered, isFromDragSnap: false).ConfigureAwait(false);
                return (res, "화면 중앙", currentMonitor);
            }

            case UtilityActionId.MaximizeToggle:
            {
                if (!_inFlightByHwnd.TryAdd(hwnd, 0))
                    return (new PlacementExecutionResult(PlacementOutcome.TargetHung, PixelRect.Empty, false, false, 0), null, currentMonitor);

                InvalidateEpoch(hwnd);
                bool wasMax = _ops.TryGetWindowShowCmd(hwnd, out uint cmd) && cmd == Native.NativeConstants.SW_SHOWMAXIMIZED;
                string label = wasMax ? "이전 크기로 복원" : "최대화";

                Task<PlacementExecutionResult> workTask = Task.Run(() =>
                {
                    try
                    {
                        if (_ops.IsHungAppWindow(hwnd))
                            return new PlacementExecutionResult(PlacementOutcome.TargetHung, PixelRect.Empty, false, false, 0);

                        if (!wasMax)
                        {
                            PixelRect pre = _ops.TryGetExtendedFrameBounds(hwnd, out var ext) && !ext.IsEmpty
                                ? ext
                                : (_ops.TryGetWindowRect(hwnd, out var wr) ? wr : PixelRect.Empty);
                            if (!pre.IsEmpty)
                                _history.RecordSnapshot(hwnd, new WindowStateSnapshot(pre, false, currentMonitor.Handle));

                            bool ok = _ops.ShowWindowMaximize(hwnd);
                            return new PlacementExecutionResult(ok ? PlacementOutcome.Success : PlacementOutcome.Failed, currentMonitor.WorkArea, false, false, 0);
                        }
                        else
                        {
                            bool ok = _ops.ShowWindowRestore(hwnd);
                            return new PlacementExecutionResult(ok ? PlacementOutcome.Success : PlacementOutcome.Failed, currentMonitor.WorkArea, false, false, 0);
                        }
                    }
                    finally
                    {
                        _inFlightByHwnd.TryRemove(hwnd, out _);
                    }
                });

                Task done = await Task.WhenAny(workTask, Task.Delay(_hungTimeoutMs)).ConfigureAwait(false);
                var res = done == workTask
                    ? await workTask.ConfigureAwait(false)
                    : new PlacementExecutionResult(PlacementOutcome.TargetHung, PixelRect.Empty, false, false, _hungTimeoutMs);
                return (res, label, currentMonitor);
            }

            case UtilityActionId.UndoPlacement:
            {
                if (!_history.TryPopUndo(hwnd, out var snap))
                    return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), "되돌릴 기록 없음", currentMonitor);

                var allMonitors = _ops.GetAllMonitors();
                var targetMon = allMonitors.FirstOrDefault(m => m.Handle == snap.MonitorHandle) ?? currentMonitor;
                var res = await DispatchAsync(hwnd, targetMon, snap.VisibleBounds, isFromDragSnap: false, recordUndoSnapshot: false).ConfigureAwait(false);
                if (snap.WasMaximized && (res.Outcome == PlacementOutcome.Success || res.Outcome == PlacementOutcome.ConstrainedByApp))
                {
                    await Task.Run(() => _ops.ShowWindowMaximize(hwnd)).ConfigureAwait(false);
                }
                return (res, "직전 크기 되돌리기", targetMon);
            }

            case UtilityActionId.MoveToPreviousMonitor:
            case UtilityActionId.MoveToNextMonitor:
            {
                var allMonitors = _ops.GetAllMonitors();
                if (allMonitors.Count < 2)
                    return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), "단일 모니터", currentMonitor);

                int curIdx = -1;
                for (int i = 0; i < allMonitors.Count; i++)
                {
                    if (allMonitors[i].Handle == currentMonitor.Handle)
                    {
                        curIdx = i;
                        break;
                    }
                }
                if (curIdx < 0) curIdx = 0;

                int delta = actionId == UtilityActionId.MoveToNextMonitor ? 1 : -1;
                var targetMon = allMonitors[(curIdx + delta + allMonitors.Count) % allMonitors.Count];

                bool wasMax = _ops.TryGetWindowShowCmd(hwnd, out uint cmd) && cmd == Native.NativeConstants.SW_SHOWMAXIMIZED;
                PixelRect curRect = _ops.TryGetExtendedFrameBounds(hwnd, out var ext) && !ext.IsEmpty
                    ? ext
                    : (_ops.TryGetWindowRect(hwnd, out var wr) ? wr : currentMonitor.WorkArea);

                var mapped = LayoutMath.ComputeCrossMonitorTransferRect(curRect, currentMonitor.WorkArea, targetMon.WorkArea);
                var res = await DispatchAsync(hwnd, targetMon, mapped, isFromDragSnap: true).ConfigureAwait(false);
                if (wasMax && (res.Outcome == PlacementOutcome.Success || res.Outcome == PlacementOutcome.ConstrainedByApp))
                {
                    await Task.Run(() => _ops.ShowWindowMaximize(hwnd)).ConfigureAwait(false);
                }
                return (res, $"모니터 {targetMon.Index + 1}로 이동", targetMon);
            }

            default:
                return (new PlacementExecutionResult(PlacementOutcome.IgnoredNotManageable, PixelRect.Empty, false, false, 0), null, currentMonitor);
        }
    }

    public async Task<PlacementExecutionResult> DispatchAsync(
        nint hwnd,
        MonitorSnapshot targetMonitor,
        PixelRect targetVisible,
        bool isFromDragSnap,
        bool recordUndoSnapshot = true)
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
                return _windowManager.ExecuteInitialPlacement(hwnd, targetMonitor, targetVisible, isFromDragSnap, recordUndoSnapshot);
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
