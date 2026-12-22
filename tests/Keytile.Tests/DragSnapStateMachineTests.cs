using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    public void Advance(TimeSpan delta) => UtcNow += delta;
}

internal sealed class FakeDragProbe : IDragEnvironmentProbe
{
    public bool LeftButtonDown { get; set; } = true;
    public bool ShiftDown { get; set; }
    public bool EscapeDown { get; set; }
    public int CursorX { get; set; } = 500;
    public int CursorY { get; set; } = 500;
    public PixelRect WindowRect { get; set; } = PixelRect.FromXYWH(100, 100, 800, 600);
    public int? NcHitTestCode { get; set; } = 2; // HTCAPTION
    public MonitorSnapshot MonitorForWindow { get; set; } = DefaultMonitor;
    public MonitorSnapshot MonitorForPoint { get; set; } = DefaultMonitor;
    public IReadOnlyList<CustomZone> ActiveZones { get; set; } =
    [
        new CustomZone
        {
            Id = "zone-1",
            Name = "집중 작업창",
            Order = 0,
            Unit = ZoneUnit.Percentage,
            X = 10,
            Y = 10,
            Width = 80,
            Height = 80,
            EnableDragSnap = true
        }
    ];

    public static MonitorSnapshot DefaultMonitor => new(
        Handle: 1,
        DeviceName: "DISPLAY1",
        Index: 0,
        MonitorBounds: PixelRect.FromXYWH(0, 0, 1920, 1080),
        WorkArea: PixelRect.FromXYWH(0, 0, 1920, 1040),
        DpiX: 96,
        DpiY: 96,
        IsPrimary: true);

    public bool IsLeftMouseButtonDown() => LeftButtonDown;
    public bool IsShiftKeyDown() => ShiftDown;
    public bool IsEscapeKeyDown() => EscapeDown;
    public bool TryGetCursorPos(out int x, out int y) { x = CursorX; y = CursorY; return true; }
    public bool TryGetWindowRect(nint hwnd, out PixelRect rect) { rect = WindowRect; return true; }
    public int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY) => NcHitTestCode;
    public MonitorSnapshot? GetMonitorFromPoint(int x, int y) => MonitorForPoint;
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => MonitorForWindow;
    public IReadOnlyList<CustomZone> GetActiveSnapZones() => ActiveZones;
}

public sealed class DragSnapStateMachineTests
{
    [Fact]
    public void OnMoveSizeStart_RejectsKeyboardInitiatedMoveWhenLeftMouseButtonNotDown()
    {
        var clock = new FakeClock();
        var probe = new FakeDragProbe { LeftButtonDown = false };
        var sm = new DragSnapStateMachine(clock, probe);

        Assert.False(sm.OnMoveSizeStart(1001));
        Assert.Equal(DragSnapPhase.Idle, sm.Phase);
    }

    [Theory]
    [InlineData(10)] // HTLEFT
    [InlineData(13)] // HTTOPLEFT
    [InlineData(17)] // HTBOTTOMRIGHT
    public void OnMoveSizeStart_RejectsSizingBorderNcHitTest(int borderCode)
    {
        var clock = new FakeClock();
        var probe = new FakeDragProbe { LeftButtonDown = true, NcHitTestCode = borderCode };
        var sm = new DragSnapStateMachine(clock, probe);

        Assert.False(sm.OnMoveSizeStart(1001));
        Assert.Equal(DragSnapPhase.Idle, sm.Phase);
    }

    [Fact]
    public void AeroSnapOrMaximizeRestore_After500msPause_ContinuesMoveAndCommitsSnap()
    {
        var clock = new FakeClock();
        var probe = new FakeDragProbe
        {
            WindowRect = PixelRect.FromXYWH(0, 0, 960, 1040) // Aero-snapped left half
        };
        var sm = new DragSnapStateMachine(clock, probe);

        Assert.True(sm.OnMoveSizeStart(1001));

        // Pause 500ms without moving
        clock.Advance(TimeSpan.FromMilliseconds(500));
        sm.OnPollTick();

        // Single-tick restore jump (even if Left edge stayed 0, width shrank from 960 to 800)
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = PixelRect.FromXYWH(0, 10, 800, 600);
        sm.OnPollTick();
        Assert.NotEqual(DragSnapPhase.Cancelled, sm.Phase);

        // Next tick: pure parallel drag + Shift held over zone
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = PixelRect.FromXYWH(120, 90, 800, 600);
        probe.ShiftDown = true;
        probe.CursorX = 960;
        probe.CursorY = 520;
        var overlay = sm.OnPollTick();

        Assert.True(overlay.IsVisible);
        Assert.Equal("zone-1", overlay.HighlightedZone?.Id);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        var commit = sm.OnMoveSizeEnd(1001);
        Assert.NotNull(commit);
        Assert.Equal("zone-1", commit!.Zone.Id);
    }

    [Fact]
    public void MixedDpiCrossingTick_ExemptsDpiScalingResizeAndCommitsOnTargetMonitor()
    {
        var mon150 = new MonitorSnapshot(1, "DISPLAY1", 0,
            PixelRect.FromXYWH(0, 0, 3840, 2160),
            PixelRect.FromXYWH(0, 0, 3840, 2100), 144, 144, true);
        var mon100 = new MonitorSnapshot(2, "DISPLAY2", 1,
            PixelRect.FromXYWH(3840, 0, 1920, 1080),
            PixelRect.FromXYWH(3840, 0, 1920, 1040), 96, 96, false);

        var clock = new FakeClock();
        var probe = new FakeDragProbe
        {
            MonitorForWindow = mon150,
            MonitorForPoint = mon150,
            WindowRect = PixelRect.FromXYWH(3000, 100, 1200, 900)
        };
        var sm = new DragSnapStateMachine(clock, probe);

        Assert.True(sm.OnMoveSizeStart(2002));

        // Cross into 100% DPI monitor — Windows scales window down from 1200x900 to 800x600
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.MonitorForWindow = mon100;
        probe.MonitorForPoint = mon100;
        probe.WindowRect = PixelRect.FromXYWH(3900, 100, 800, 600);
        probe.ShiftDown = true;
        probe.CursorX = 4800;
        probe.CursorY = 500;
        var overlay = sm.OnPollTick();

        Assert.Equal(DragSnapPhase.OverlayActive, sm.Phase);
        Assert.Equal(mon100.Handle, overlay.Monitor?.Handle);

        clock.Advance(TimeSpan.FromMilliseconds(16));
        var commit = sm.OnMoveSizeEnd(2002);
        Assert.NotNull(commit);
        Assert.Equal(mon100.Handle, commit!.TargetMonitor.Handle);
    }

    [Theory]
    [InlineData(-10, 0, -10, 0)] // Top-Left corner resize (Right & Bottom anchored!)
    [InlineData(0, 12, 0, 0)]    // Right edge resize (Left anchored)
    [InlineData(-8, 0, 0, 0)]    // Left edge resize (Right anchored)
    [InlineData(0, 0, 0, 15)]    // Bottom edge resize (Top anchored)
    [InlineData(0, 0, -9, 0)]    // Top edge resize (Bottom anchored)
    public void AnchoredEdgeResize_TwoConsecutiveResizeSteps_CancelsEvenWithStationaryTickBetween(
        int dL, int dR, int dT, int dB)
    {
        var clock = new FakeClock();
        var start = new PixelRect(200, 200, 1000, 800);
        var probe = new FakeDragProbe
        {
            WindowRect = start,
            ShiftDown = true,
            CursorX = 500,
            CursorY = 500
        };
        var sm = new DragSnapStateMachine(clock, probe);
        Assert.True(sm.OnMoveSizeStart(3003));

        // Step 1 resize tick
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = new PixelRect(start.Left + dL, start.Top + dT, start.Right + dR, start.Bottom + dB);
        sm.OnPollTick();

        // Stationary tick in between (slow mouse resize)
        clock.Advance(TimeSpan.FromMilliseconds(16));
        sm.OnPollTick();

        // Step 2 resize tick -> hits >= 2 anchored resize ticks -> Cancelled!
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = new PixelRect(
            probe.WindowRect.Left + dL,
            probe.WindowRect.Top + dT,
            probe.WindowRect.Right + dR,
            probe.WindowRect.Bottom + dB);
        var overlay = sm.OnPollTick();

        Assert.Equal(DragSnapPhase.Cancelled, sm.Phase);
        Assert.False(overlay.IsVisible);
        Assert.Null(sm.OnMoveSizeEnd(3003));
    }

    [Fact]
    public void EscapeOrReturnToInitialRect_RejectsSnapCommit()
    {
        // Case 1: Esc during poll
        var clock = new FakeClock();
        var probe = new FakeDragProbe { ShiftDown = true, CursorX = 600, CursorY = 500 };
        var sm = new DragSnapStateMachine(clock, probe);

        Assert.True(sm.OnMoveSizeStart(4004));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(100, 80);
        sm.OnPollTick();

        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.EscapeDown = true;
        sm.OnPollTick();
        Assert.Equal(DragSnapPhase.Cancelled, sm.Phase);
        Assert.Null(sm.OnMoveSizeEnd(4004));

        // Case 2: endRect returns to initialRect (±1px) at MOVESIZEEND
        var probe2 = new FakeDragProbe { ShiftDown = true, CursorX = 600, CursorY = 500 };
        var initial = probe2.WindowRect;
        var sm2 = new DragSnapStateMachine(clock, probe2);
        Assert.True(sm2.OnMoveSizeStart(4005));

        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe2.WindowRect = initial.Offset(150, 120);
        sm2.OnPollTick();

        // OS restores window back to initial position (+1px tolerance) on Esc before MOVESIZEEND
        clock.Advance(TimeSpan.FromMilliseconds(10));
        probe2.WindowRect = initial.Offset(1, 0);
        Assert.Null(sm2.OnMoveSizeEnd(4005));
    }

    [Fact]
    public void ShiftLatch_CommitsWithin50msAndRejectsWhenStaleOver50ms()
    {
        var clock = new FakeClock();
        var probe = new FakeDragProbe { ShiftDown = true, CursorX = 600, CursorY = 500 };
        var sm = new DragSnapStateMachine(clock, probe);

        // Within 50ms: Shift released right at MOVESIZEEND still commits via latch
        Assert.True(sm.OnMoveSizeStart(5001));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(120, 50);
        sm.OnPollTick();

        probe.ShiftDown = false; // Released between last poll and MOVESIZEEND
        clock.Advance(TimeSpan.FromMilliseconds(45)); // <= 50ms
        Assert.NotNull(sm.OnMoveSizeEnd(5001));

        // Stale over 50ms: rejected
        var sm2 = new DragSnapStateMachine(clock, probe);
        probe.ShiftDown = true;
        Assert.True(sm2.OnMoveSizeStart(5002));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(120, 50);
        sm2.OnPollTick();

        clock.Advance(TimeSpan.FromMilliseconds(55)); // > 50ms
        Assert.Null(sm2.OnMoveSizeEnd(5002));
    }
}
