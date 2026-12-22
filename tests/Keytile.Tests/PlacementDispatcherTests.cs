using System.Collections.Concurrent;
using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

internal sealed class FakeWindowOperations : IWindowOperations
{
    public MonitorSnapshot PrimaryMonitor { get; set; } = new(
        1, "DISPLAY1", 0,
        PixelRect.FromXYWH(0, 0, 1920, 1080),
        PixelRect.FromXYWH(0, 0, 1920, 1040),
        96, 96, true);

    public ConcurrentDictionary<nint, PixelRect> CurrentVisibleRects { get; } = new();
    public ConcurrentDictionary<nint, int> SetWindowPosCallCounts { get; } = new();
    public ConcurrentDictionary<nint, ManualResetEventSlim> BlockingGates { get; } = new();
    public Func<nint, PixelRect, PixelRect>? OnAfterSetWindowPos { get; set; }

    public bool IsWindow(nint hwnd) => hwnd != 0;
    public bool IsHungAppWindow(nint hwnd) => false;
    public bool IsManageableWindow(nint hwnd) => true;
    public bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor) => false;
    public bool IsToolWindow(nint hwnd) => false;
    public nint GetForegroundRootWindow() => 0;
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => PrimaryMonitor;
    public MonitorSnapshot? GetPrimaryMonitor() => PrimaryMonitor;

    public bool TryGetWindowRect(nint hwnd, out PixelRect rect)
    {
        rect = CurrentVisibleRects.GetOrAdd(hwnd, PixelRect.FromXYWH(100, 100, 600, 400));
        return true;
    }

    public bool TryGetExtendedFrameBounds(nint hwnd, out PixelRect rect) => TryGetWindowRect(hwnd, out rect);
    public bool TryGetWindowShowCmd(nint hwnd, out uint showCmd) { showCmd = 1; return true; }
    public bool RestoreWithPlacement(nint hwnd, PixelRect rcNormalPosition, out int lastError) { lastError = 0; return true; }

    public bool SetWindowPos(nint hwnd, int x, int y, int width, int height, bool noSize, out int lastError)
    {
        SetWindowPosCallCounts.AddOrUpdate(hwnd, 1, (_, c) => c + 1);

        if (BlockingGates.TryGetValue(hwnd, out var gate))
        {
            gate.Wait(TimeSpan.FromSeconds(5));
        }

        var next = noSize
            ? PixelRect.FromXYWH(x, y, CurrentVisibleRects[hwnd].Width, CurrentVisibleRects[hwnd].Height)
            : PixelRect.FromXYWH(x, y, width, height);

        if (OnAfterSetWindowPos is not null)
            next = OnAfterSetWindowPos(hwnd, next);

        CurrentVisibleRects[hwnd] = next;
        lastError = 0;
        return true;
    }
}

public sealed class PlacementDispatcherTests
{
    [Fact]
    public async Task HungHwndIsolation_ZeroThreadAccumulationAndHealthyHwndUnaffected()
    {
        var ops = new FakeWindowOperations();
        var gate = new ManualResetEventSlim(false);
        const nint hungHwnd = 100;
        const nint healthyHwnd = 200;
        ops.BlockingGates[hungHwnd] = gate;

        var mgr = new WindowManagerService(ops);
        using var dispatcher = new PlacementDispatcher(ops, mgr, hungTimeoutMs: 120, postVerifyDelayMs: 60);

        var target = PixelRect.FromXYWH(0, 0, 960, 1040);

        // 1. First call on hung HWND times out at 120ms and returns TargetHung
        var firstHung = await dispatcher.DispatchAsync(hungHwnd, ops.PrimaryMonitor, target, isFromDragSnap: false);
        Assert.Equal(PlacementOutcome.TargetHung, firstHung.Outcome);
        Assert.True(dispatcher.IsHwndInFlight(hungHwnd));

        // 2. Repeated rapid calls on same hung HWND return immediately WITHOUT spawning new SetWindowPos calls!
        for (int i = 0; i < 10; i++)
        {
            var retryHung = await dispatcher.DispatchAsync(hungHwnd, ops.PrimaryMonitor, target, isFromDragSnap: false);
            Assert.Equal(PlacementOutcome.TargetHung, retryHung.Outcome);
        }
        Assert.Equal(1, ops.SetWindowPosCallCounts[hungHwnd]);

        // 3. Meanwhile, healthy HWND succeeds immediately with 0 blocking!
        var healthyResult = await dispatcher.DispatchAsync(healthyHwnd, ops.PrimaryMonitor, target, isFromDragSnap: false);
        Assert.Equal(PlacementOutcome.Success, healthyResult.Outcome);
        Assert.Equal(target, ops.CurrentVisibleRects[healthyHwnd]);

        // 4. Release hung HWND gate -> recovers automatically
        gate.Set();
        await Task.Delay(60);
        Assert.False(dispatcher.IsHwndInFlight(hungHwnd));

        var recovered = await dispatcher.DispatchAsync(hungHwnd, ops.PrimaryMonitor, target, isFromDragSnap: false);
        Assert.Equal(PlacementOutcome.Success, recovered.Outcome);
    }

    [Fact]
    public async Task PlacementEpoch_CancelsPendingPostVerifyOnNewHotkeyOrDragStart()
    {
        var ops = new FakeWindowOperations();
        const nint hwnd = 300;
        int callNum = 0;
        var target = PixelRect.FromXYWH(0, 0, 640, 1040);

        // Simulate Chrome async DPI drift: after initial placement, window drifts by +5px
        ops.OnAfterSetWindowPos = (_, rect) =>
        {
            if (Interlocked.Increment(ref callNum) == 1)
                return rect.Offset(5, 0);
            return rect;
        };

        var mgr = new WindowManagerService(ops);
        using var dispatcher = new PlacementDispatcher(ops, mgr, hungTimeoutMs: 500, postVerifyDelayMs: 90);

        // Case A: Uninterrupted -> +90ms post-verify fires and corrects the 5px drift (total 2 calls)
        var res = await dispatcher.DispatchAsync(hwnd, ops.PrimaryMonitor, target, isFromDragSnap: true);
        Assert.Equal(PlacementOutcome.Success, res.Outcome);
        await Task.Delay(160);
        Assert.Equal(2, ops.SetWindowPosCallCounts[hwnd]);

        // Case B: InvalidateEpoch (simulating MOVESIZESTART) before delay expires -> post-verify cancelled!
        callNum = 0;
        ops.SetWindowPosCallCounts[hwnd] = 0;
        await dispatcher.DispatchAsync(hwnd, ops.PrimaryMonitor, target, isFromDragSnap: true);
        dispatcher.InvalidateEpoch(hwnd);
        await Task.Delay(160);

        Assert.Equal(1, ops.SetWindowPosCallCounts[hwnd]);
    }
}
