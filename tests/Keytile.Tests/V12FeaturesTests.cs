using System.IO;
using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

internal sealed class FakeCtrlDragProbe : IDragEnvironmentProbe
{
    public bool LeftButtonDown { get; set; } = true;
    public bool ShiftDown { get; set; }
    public bool ControlDown { get; set; }
    public bool EscapeDown { get; set; }
    public int CursorX { get; set; } = 300;
    public int CursorY { get; set; } = 300;
    public PixelRect WindowRect { get; set; } = PixelRect.FromXYWH(50, 50, 500, 400);
    public MonitorSnapshot Monitor { get; set; } = FakeDragProbe.DefaultMonitor;
    public IReadOnlyList<CustomZone> ActiveZones { get; set; } =
    [
        new CustomZone { Id = "z1", Name = "좌측", Order = 0, Unit = ZoneUnit.Percentage, X = 0, Y = 0, Width = 30, Height = 100, EnableDragSnap = true },
        new CustomZone { Id = "z2", Name = "중앙", Order = 1, Unit = ZoneUnit.Percentage, X = 35, Y = 0, Width = 30, Height = 100, EnableDragSnap = true }
    ];

    public bool IsLeftMouseButtonDown() => LeftButtonDown;
    public bool IsShiftKeyDown() => ShiftDown;
    public bool IsControlKeyDown() => ControlDown;
    public bool IsEscapeKeyDown() => EscapeDown;
    public bool TryGetCursorPos(out int x, out int y) { x = CursorX; y = CursorY; return true; }
    public bool TryGetWindowRect(nint hwnd, out PixelRect rect) { rect = WindowRect; return true; }
    public int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY) => 2;
    public MonitorSnapshot? GetMonitorFromPoint(int x, int y) => Monitor;
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => Monitor;
    public IReadOnlyList<CustomZone> GetActiveSnapZones() => ActiveZones;
}

internal sealed class MultiMonitorFakeOps : IWindowOperations
{
    public IReadOnlyList<MonitorSnapshot> Monitors { get; init; } =
    [
        new(1, "DISPLAY1", 0, PixelRect.FromXYWH(0, 0, 1920, 1080), PixelRect.FromXYWH(0, 0, 1920, 1040), 96, 96, true),
        new(2, "DISPLAY2", 1, PixelRect.FromXYWH(1920, 0, 2560, 1440), PixelRect.FromXYWH(1920, 0, 2560, 1400), 144, 144, false)
    ];

    public nint ForegroundHwnd { get; set; } = 777;
    public PixelRect CurrentRect { get; set; } = PixelRect.FromXYWH(200, 100, 800, 600);
    public uint ShowCmd { get; set; } = 1; // SW_SHOWNORMAL
    public int CurrentMonitorIndex { get; set; }

    public bool IsWindow(nint hwnd) => hwnd != 0;
    public bool IsHungAppWindow(nint hwnd) => false;
    public bool IsManageableWindow(nint hwnd) => true;
    public bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor) => false;
    public bool IsToolWindow(nint hwnd) => false;
    public nint GetForegroundRootWindow() => ForegroundHwnd;
    public IReadOnlyList<MonitorSnapshot> GetAllMonitors() => Monitors;
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => Monitors[CurrentMonitorIndex];
    public MonitorSnapshot? GetPrimaryMonitor() => Monitors[0];
    public bool TryGetWindowRect(nint hwnd, out PixelRect rect) { rect = CurrentRect; return true; }
    public bool TryGetExtendedFrameBounds(nint hwnd, out PixelRect rect) { rect = CurrentRect; return true; }
    public bool TryGetWindowShowCmd(nint hwnd, out uint showCmd) { showCmd = ShowCmd; return true; }
    public bool RestoreWithPlacement(nint hwnd, PixelRect rcNormalPosition, out int lastError) { ShowCmd = 1; lastError = 0; return true; }

    public bool SetWindowPos(nint hwnd, int x, int y, int width, int height, bool noSize, out int lastError)
    {
        CurrentRect = noSize
            ? PixelRect.FromXYWH(x, y, CurrentRect.Width, CurrentRect.Height)
            : PixelRect.FromXYWH(x, y, width, height);
        CurrentMonitorIndex = CurrentRect.Left >= 1920 ? 1 : 0;
        lastError = 0;
        return true;
    }

    public bool ShowWindowMaximize(nint hwnd) { ShowCmd = 3; return true; }
    public bool ShowWindowRestore(nint hwnd) { ShowCmd = 1; return true; }
}

public sealed class V12FeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public V12FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"keytile-v12-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData(1.0, 12, 8)]
    [InlineData(1.5, 10, 11)]
    public void ComputeSplitRect_WithGapAndMargin_ProducesExactInteriorGapAndOuterMargin(
        double scale, int marginDip, int gapDip)
    {
        var work = PixelRect.FromXYWH(0, 0, 1920, 1040);
        int expectedMargin = LayoutMath.RoundAway(marginDip * scale);
        int expectedGap = LayoutMath.RoundAway(gapDip * scale);

        var t1 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdLeft, scale, scale, marginDip, gapDip);
        var t2 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdCenter, scale, scale, marginDip, gapDip);
        var t3 = LayoutMath.ComputeSplitRect(work, SplitPresetId.ThirdRight, scale, scale, marginDip, gapDip);

        Assert.Equal(work.Left + expectedMargin, t1.Left);
        Assert.Equal(work.Right - expectedMargin, t3.Right);
        Assert.Equal(work.Top + expectedMargin, t1.Top);
        Assert.Equal(work.Bottom - expectedMargin, t1.Bottom);
        Assert.Equal(expectedGap, t2.Left - t1.Right);
        Assert.Equal(expectedGap, t3.Left - t2.Right);
    }

    [Fact]
    public void WindowHistoryService_CyclesSplitFamilyWithinWindowAndResetsAfterTimeout()
    {
        var history = new WindowHistoryService();
        var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(SplitPresetId.HalfLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, true, t0));
        Assert.Equal(SplitPresetId.ThirdLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, true, t0.AddSeconds(0.5)));
        Assert.Equal(SplitPresetId.TwoThirdsLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, true, t0.AddSeconds(1.0)));
        Assert.Equal(SplitPresetId.HalfLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, true, t0.AddSeconds(1.5)));

        // After > 2.5s window expires, starts fresh at HalfLeft
        Assert.Equal(SplitPresetId.HalfLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, true, t0.AddSeconds(5.0)));
        // When cycle disabled, never cycles
        Assert.Equal(SplitPresetId.HalfLeft, history.ResolveCyclePreset(100, SplitPresetId.HalfLeft, false, t0.AddSeconds(5.2)));
    }

    [Fact]
    public async Task UtilityActions_CenterMaximizeUndoAndCrossMonitorTransfer_WorkEndToEnd()
    {
        var ops = new MultiMonitorFakeOps();
        var history = new WindowHistoryService();
        var mgr = new WindowManagerService(ops, history: history);
        using var dispatcher = new PlacementDispatcher(ops, mgr, history: history, postVerifyDelayMs: 40);

        var original = ops.CurrentRect;

        // 1. Center window
        var (centerRes, _, _) = await dispatcher.DispatchUtilityActionAsync(UtilityActionId.CenterWindow);
        Assert.Equal(PlacementOutcome.Success, centerRes.Outcome);
        Assert.Equal((1920 - 800) / 2, ops.CurrentRect.Left);
        Assert.Equal((1040 - 600) / 2, ops.CurrentRect.Top);

        // 2. Undo restores exact original rect!
        var (undoRes, _, _) = await dispatcher.DispatchUtilityActionAsync(UtilityActionId.UndoPlacement);
        Assert.Equal(PlacementOutcome.Success, undoRes.Outcome);
        Assert.Equal(original, ops.CurrentRect);

        // 3. Maximize toggle ON then OFF
        await dispatcher.DispatchUtilityActionAsync(UtilityActionId.MaximizeToggle);
        Assert.Equal(3u, ops.ShowCmd);
        await dispatcher.DispatchUtilityActionAsync(UtilityActionId.MaximizeToggle);
        Assert.Equal(1u, ops.ShowCmd);

        // 4. Move to Next Monitor (Monitor 1 -> Monitor 2), then Previous Monitor (back to Monitor 1)
        var (nextRes, nextLabel, nextMon) = await dispatcher.DispatchUtilityActionAsync(UtilityActionId.MoveToNextMonitor);
        Assert.Equal(PlacementOutcome.Success, nextRes.Outcome);
        Assert.Equal(1, ops.CurrentMonitorIndex);
        Assert.Equal(1, nextMon?.Index);
        Assert.Contains("모니터 2", nextLabel);

        var (prevRes, _, prevMon) = await dispatcher.DispatchUtilityActionAsync(UtilityActionId.MoveToPreviousMonitor);
        Assert.Equal(PlacementOutcome.Success, prevRes.Outcome);
        Assert.Equal(0, ops.CurrentMonitorIndex);
        Assert.Equal(0, prevMon?.Index);
    }

    [Fact]
    public void DragSnap_ToggleShiftTap_StaysActiveAfterShiftReleaseAndTogglesOffOnSecondTap()
    {
        var clock = new FakeClock();
        var probe = new FakeCtrlDragProbe { CursorX = 200, CursorY = 300 };
        var opts = new DragSnapOptions(SnapActivationMode.ToggleShiftTap, false, false);
        var sm = new DragSnapStateMachine(clock, probe, () => opts);

        Assert.True(sm.OnMoveSizeStart(901));

        // Tap Shift down
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(80, 40);
        probe.ShiftDown = true;
        var st1 = sm.OnPollTick();
        Assert.True(st1.IsVisible);

        // Release Shift -> MUST stay active in ToggleShiftTap mode!
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.ShiftDown = false;
        var st2 = sm.OnPollTick();
        Assert.True(st2.IsVisible);
        Assert.Equal("z1", st2.HighlightedZone?.Id);

        // Drop -> commits z1!
        clock.Advance(TimeSpan.FromMilliseconds(10));
        var commit = sm.OnMoveSizeEnd(901);
        Assert.NotNull(commit);
        Assert.Equal("z1", commit!.Zone.Id);

        // Second tap toggles OFF
        Assert.True(sm.OnMoveSizeStart(902));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(80, 40);
        probe.ShiftDown = true;
        Assert.True(sm.OnPollTick().IsVisible);
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.ShiftDown = false;
        Assert.True(sm.OnPollTick().IsVisible);
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.ShiftDown = true; // 2nd tap -> turns OFF
        Assert.False(sm.OnPollTick().IsVisible);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Null(sm.OnMoveSizeEnd(902));
    }

    [Fact]
    public void DragSnap_NearestZoneAndShiftCtrlMerge_ProduceExpectedBounds()
    {
        var clock = new FakeClock();
        var probe = new FakeCtrlDragProbe
        {
            ShiftDown = true,
            // Cursor at x=1800 (empty space to the right of z2 [35%..65% = 672..1248])
            CursorX = 1800,
            CursorY = 500
        };
        var opts = new DragSnapOptions(SnapActivationMode.HoldShift, SnapToNearestZone: true, EnableAdjacentZoneMerge: true);
        var sm = new DragSnapStateMachine(clock, probe, () => opts);

        // 1. Nearest zone fallback hits z2
        Assert.True(sm.OnMoveSizeStart(910));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(100, 50);
        var nearestState = sm.OnPollTick();
        Assert.Equal("z2", nearestState.HighlightedZone?.Id);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal("z2", sm.OnMoveSizeEnd(910)?.Zone.Id);

        // 2. Shift+Ctrl merge across z1 (0..30%) and z2 (35..65%) -> union [0..65%] (width = 1248)
        Assert.True(sm.OnMoveSizeStart(911));
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(100, 50);
        probe.ControlDown = true;
        probe.CursorX = 200; // inside z1
        sm.OnPollTick();

        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.CursorX = 900; // inside z2
        var mergedOverlay = sm.OnPollTick();
        Assert.NotNull(mergedOverlay.MergedRect);
        Assert.Equal(0, mergedOverlay.MergedRect!.Value.Left);
        Assert.Equal(LayoutMath.RoundAway(1920 * 0.65), mergedOverlay.MergedRect!.Value.Right);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        var mergedCommit = sm.OnMoveSizeEnd(911);
        Assert.NotNull(mergedCommit);
        Assert.Equal(mergedOverlay.MergedRect!.Value, mergedCommit!.TargetVisibleRect);
    }

    [Fact]
    public void MigrationV1ToV2_AndExportImport_PreserveUserDataAndNormalizeExclusions()
    {
        // Legacy v1.0 config JSON (no shortcutProfiles)
        string v1Json = """
        {
          "schemaVersion": 1,
          "general": {
            "enableShiftDragSnapBeta": false,
            "startupMode": "CurrentUserRegistry",
            "hasDismissedQuickStart": true,
            "suppressPowerToysWarning": true
          },
          "splitHotkeys": {
            "HalfLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 37, "keyName": "Left" }
          },
          "customZones": [
            {
              "id": "zone-legacy",
              "name": "기존 영역",
              "order": 0,
              "unit": "Percentage",
              "x": 20,
              "y": 10,
              "width": 60,
              "height": 80,
              "enableDragSnap": true,
              "accentColor": "#0066CC",
              "hotkey": null
            }
          ]
        }
        """;

        File.WriteAllText(Path.Combine(_tempDir, "config.json"), v1Json);

        using var svc = new ConfigService(_tempDir);
        var load = svc.Load();

        Assert.Equal(ConfigLoadStatus.LoadedExisting, load.Status);
        Assert.Equal(AppConfig.CurrentSchemaVersion, load.Config.SchemaVersion);
        Assert.Single(load.Config.ShortcutProfiles);
        Assert.Equal("설정 1", load.Config.GetActiveProfile().Name);
        Assert.Equal(37, load.Config.GetActiveProfile().SplitHotkeys[SplitPresetId.HalfLeft]?.VirtualKey);
        Assert.Equal("기존 영역", load.Config.CustomZones[0].Name);

        // Mutate v1.2 settings -> Export -> Import into fresh ConfigService (preserving target StartupMode)
        svc.Current.General.Theme = ThemePreference.Dark;
        svc.Current.General.WindowGapPx = 10;
        svc.Current.General.ExcludedProcessNames = ["mstsc.exe", "OBS64", "mstsc"];
        svc.ApplyAndSaveSync(svc.Current);

        string exportFile = Path.Combine(_tempDir, "exported.json");
        svc.ExportToFile(exportFile);

        string secondDir = Path.Combine(_tempDir, "pc2");
        Directory.CreateDirectory(secondDir);
        using var svcPc2 = new ConfigService(secondDir);
        svcPc2.Load();
        svcPc2.Current.General.StartupMode = StartupMode.None;

        var (ok, imported, _, err) = svcPc2.TryImportFromFile(exportFile);
        Assert.True(ok, err);
        Assert.NotNull(imported);
        Assert.Equal(ThemePreference.Dark, imported!.General.Theme);
        Assert.Equal(10, imported.General.WindowGapPx);
        Assert.Equal(StartupMode.None, imported.General.StartupMode); // machine-specific startup preserved
        Assert.Equal(["mstsc", "OBS64"], imported.General.ExcludedProcessNames);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\Kakao\\KakaoTalk\\KakaoTalk.exe\",0", "KakaoTalk")]
    [InlineData("C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe", "chrome")]
    [InlineData("\"C:\\Users\\user\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe\" --arg", "Code")]
    [InlineData("not-an-exe.dll,1", "")]
    public void InstalledAppSearch_ExtractExeProcessName_ParsesDisplayIconsAndPathsCleanly(string raw, string expected)
    {
        Assert.Equal(expected, InstalledAppSearchService.ExtractExeProcessName(raw));
    }

    [Theory]
    [InlineData("계산기 (Calculator)", "CalculatorApp", "ㄱㅅㄱ", true)]
    [InlineData("카카오톡", "KakaoTalk", "ㅋㅋㅇㅌ", true)]
    [InlineData("카카오톡", "KakaoTalk", "ㅋㅇ", true)]
    [InlineData("구글 크롬", "chrome", "ㅋㄹ", true)]
    [InlineData("메모장 (Notepad)", "notepad", "ㅁㅁㅈ", true)]
    [InlineData("Visual Studio Code", "Code", "code", true)]
    [InlineData("메모장 (Notepad)", "notepad", "ㄱㅅㄱ", false)]
    public void InstalledAppSearch_MatchesQuery_SupportsKoreanChoseongAndSubstring(
        string displayName, string procName, string query, bool expectedMatch)
    {
        var entry = new AppSearchEntry(procName, displayName, false);
        Assert.Equal(expectedMatch, InstalledAppSearchService.MatchesQuery(entry, query));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
