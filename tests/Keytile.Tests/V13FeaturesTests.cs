using System.IO;
using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

internal sealed class FakeWinHotKeyEnv : IWinHotKeyEnvironment
{
    private readonly Dictionary<string, (string Content, DateTime LastWriteUtc)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _candidates = [];

    public void AddFile(string path, string content, DateTime? lastWriteUtc = null)
    {
        _candidates.Add(path);
        _files[path] = (content, lastWriteUtc ?? new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc));
    }

    public void AddMissingCandidate(string path) => _candidates.Add(path);

    public IReadOnlyList<string> GetCandidateConfigPaths() => _candidates;
    public bool FileExists(string path) => _files.ContainsKey(path);
    public DateTime GetLastWriteTimeUtc(string path) => _files.TryGetValue(path, out var v) ? v.LastWriteUtc : DateTime.MinValue;
    public string ReadAllTextShared(string path) => _files[path].Content;
}

internal sealed class MultiMonitorSnapProbe : IDragEnvironmentProbe
{
    public MonitorSnapshot Monitor1 { get; } = new(
        10, @"\\.\DISPLAY1", 0,
        PixelRect.FromXYWH(0, 0, 2560, 1440),
        PixelRect.FromXYWH(0, 0, 2560, 1400),
        96, 96, true);

    public MonitorSnapshot Monitor2Portrait { get; } = new(
        20, @"\\.\DISPLAY2", 1,
        PixelRect.FromXYWH(2560, 0, 1080, 1920),
        PixelRect.FromXYWH(2560, 0, 1080, 1880),
        96, 96, false);

    public AppConfig Config { get; init; } = AppConfig.CreateDefault();
    public bool ShiftDown { get; set; } = true;
    public int CursorX { get; set; } = 300;
    public int CursorY { get; set; } = 300;
    public PixelRect WindowRect { get; set; } = PixelRect.FromXYWH(100, 100, 700, 500);

    public bool IsLeftMouseButtonDown() => true;
    public bool IsShiftKeyDown() => ShiftDown;
    public bool IsEscapeKeyDown() => false;
    public bool TryGetCursorPos(out int x, out int y) { x = CursorX; y = CursorY; return true; }
    public bool TryGetWindowRect(nint hwnd, out PixelRect rect) { rect = WindowRect; return true; }
    public int? QueryNcHitTest(nint hwnd, int cursorX, int cursorY) => 2;
    public MonitorSnapshot? GetMonitorFromPoint(int x, int y) => x >= 2560 ? Monitor2Portrait : Monitor1;
    public MonitorSnapshot? GetMonitorFromWindow(nint hwnd) => WindowRect.Left >= 2560 ? Monitor2Portrait : Monitor1;
    public IReadOnlyList<CustomZone> GetActiveSnapZones() => Config.GetActiveLayout().Zones;
    public IReadOnlyList<CustomZone> GetActiveSnapZones(MonitorSnapshot? monitor) =>
        Config.ResolveLayoutForMonitor(monitor).Zones;
}

public sealed class V13FeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public V13FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"keytile-v13-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void MigrationV2ToV3_PreservesCustomZonesAndSupportsEditableTemplatesAndMultiLayoutRoundTrip()
    {
        string v2Json = """
        {
          "schemaVersion": 2,
          "general": {
            "enableShiftDragSnapBeta": true,
            "theme": "Dark",
            "windowGapPx": 8,
            "screenMarginPx": 6
          },
          "activeProfileId": "profile-default",
          "shortcutProfiles": [
            {
              "id": "profile-default",
              "name": "설정 1",
              "splitHotkeys": {
                "HalfLeft": { "modifiers": ["Alt", "Shift"], "virtualKey": 37, "keyName": "Left" }
              },
              "utilityHotkeys": {}
            }
          ],
          "customZones": [
            {
              "id": "zone-main-editor",
              "name": "에디터",
              "order": 0,
              "unit": "Percentage",
              "x": 0,
              "y": 0,
              "width": 65,
              "height": 100,
              "enableDragSnap": true,
              "accentColor": "#0066CC",
              "hotkey": { "modifiers": ["Control", "Alt"], "virtualKey": 69, "keyName": "E" }
            }
          ]
        }
        """;

        File.WriteAllText(Path.Combine(_tempDir, "config.json"), v2Json);

        using var svc = new ConfigService(_tempDir);
        var load = svc.Load();

        Assert.Equal(ConfigLoadStatus.LoadedExisting, load.Status);
        Assert.Equal(3, load.Config.SchemaVersion);
        Assert.Single(load.Config.LayoutSets);
        Assert.Equal(LayoutSet.DefaultLayoutId, load.Config.ActiveLayoutId);
        Assert.Equal("내 지정 영역", load.Config.LayoutSets[0].Name);
        Assert.Single(load.Config.LayoutSets[0].Zones);
        Assert.Equal("에디터", load.Config.LayoutSets[0].Zones[0].Name);
        Assert.Equal(69, load.Config.LayoutSets[0].Zones[0].Hotkey?.VirtualKey);
        Assert.Equal(SnapTargetMode.PerMonitorLayout, load.Config.General.SnapTarget);
        Assert.True(load.Config.General.EnableWinHotKeyConflictCheck);

        // Apply editable 3-split template to a new layout & materialize a legacy template ID cleanly on load
        var thirdLayout = new LayoutSet
        {
            Id = "layout-thirds",
            Name = "3분할 작업",
            SwitchHotkey = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x33, "3"),
            Zones = LayoutTemplates.CreateZones(LayoutTemplates.ThirdSplitId)
        };
        var portraitLayout = new LayoutSet
        {
            Id = "layout-portrait",
            Name = "세로 모니터용",
            SwitchHotkey = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x32, "2"),
            Zones =
            [
                new CustomZone { Id = "z-top", Name = "상단 문서", Order = 0, X = 0, Y = 0, Width = 100, Height = 60 },
                new CustomZone { Id = "z-bot", Name = "하단 메신저", Order = 1, X = 0, Y = 60, Width = 100, Height = 40 }
            ]
        };
        svc.Current.LayoutSets.Add(thirdLayout);
        svc.Current.LayoutSets.Add(portraitLayout);
        svc.Current.MonitorLayoutBindings[@"\\.\DISPLAY1"] = thirdLayout.Id;
        svc.Current.MonitorLayoutBindings[@"\\.\DISPLAY2"] = portraitLayout.Id;
        svc.ApplyAndSaveSync(svc.Current);

        using var reader = new ConfigService(_tempDir);
        var reloaded = reader.Load();
        Assert.Equal(3, reloaded.Config.LayoutSets.Count);
        Assert.Equal("layout-thirds", reloaded.Config.MonitorLayoutBindings[@"\\.\DISPLAY1"]);
        Assert.Equal("layout-portrait", reloaded.Config.MonitorLayoutBindings[@"\\.\DISPLAY2"]);
        Assert.Equal(0x32, reloaded.Config.GetLayoutSwitchHotkey("layout-portrait")?.VirtualKey);
        Assert.Equal(0x33, reloaded.Config.GetLayoutSwitchHotkey("layout-thirds")?.VirtualKey);

        // TemplateSplitPresetId persists so 3-split template detection & 0px exact fraction math survive restarts!
        var reloadedThird = reloaded.Config.FindLayoutById("layout-thirds")!;
        Assert.Equal(LayoutTemplates.ThirdSplitId, LayoutTemplates.DetectMatchingTemplateId(reloadedThird.Zones));
    }

    [Fact]
    public void EditableSplitTemplates_ComputeExactZeroGapFractionsAndAllowManualEditing()
    {
        // Odd width 1921px where naive 33.3% / 33.4% / 33.3% would drift; exact fractions must produce 0px gaps!
        var oddMonitor = new MonitorSnapshot(
            1, @"\\.\DISPLAY1", 0,
            PixelRect.FromXYWH(0, 0, 1921, 1080),
            PixelRect.FromXYWH(0, 0, 1921, 1040),
            96, 96, true);

        var thirds = LayoutTemplates.CreateZones(LayoutTemplates.ThirdSplitId);
        Assert.Equal(LayoutTemplates.ThirdSplitId, LayoutTemplates.DetectMatchingTemplateId(thirds));

        var r1 = LayoutMath.ComputeCustomZoneRect(oddMonitor, thirds[0], screenMarginDip: 0, windowGapDip: 0).Rect;
        var r2 = LayoutMath.ComputeCustomZoneRect(oddMonitor, thirds[1], screenMarginDip: 0, windowGapDip: 0).Rect;
        var r3 = LayoutMath.ComputeCustomZoneRect(oddMonitor, thirds[2], screenMarginDip: 0, windowGapDip: 0).Rect;

        Assert.Equal(0, r1.Left);
        Assert.Equal(r1.Right, r2.Left);
        Assert.Equal(r2.Right, r3.Left);
        Assert.Equal(1921, r3.Right);

        // With gap=10 and margin=12 at 150% DPI
        var hidpiMonitor = new MonitorSnapshot(
            2, @"\\.\DISPLAY2", 1,
            PixelRect.FromXYWH(0, 0, 2560, 1440),
            PixelRect.FromXYWH(0, 0, 2560, 1400),
            144, 144, false);

        var g1 = LayoutMath.ComputeCustomZoneRect(hidpiMonitor, thirds[0], screenMarginDip: 12, windowGapDip: 10).Rect;
        var g2 = LayoutMath.ComputeCustomZoneRect(hidpiMonitor, thirds[1], screenMarginDip: 12, windowGapDip: 10).Rect;
        var g3 = LayoutMath.ComputeCustomZoneRect(hidpiMonitor, thirds[2], screenMarginDip: 12, windowGapDip: 10).Rect;

        Assert.Equal(18, g1.Left); // 12 * 1.5
        Assert.Equal(2560 - 18, g3.Right);
        Assert.Equal(15, g2.Left - g1.Right); // 10 * 1.5
        Assert.Equal(15, g3.Left - g2.Right);

        // Manually editing zone clears TemplateSplitPresetId -> switches to custom geometry & DetectMatchingTemplateId returns CustomId!
        thirds[0].TemplateSplitPresetId = null;
        thirds[0].Width = 40.0;
        Assert.Equal(LayoutTemplates.CustomId, LayoutTemplates.DetectMatchingTemplateId(thirds));
        var editedRect = LayoutMath.ComputeCustomZoneRect(oddMonitor, thirds[0]).Rect;
        Assert.Equal(LayoutMath.RoundAway(1921 * 0.40), editedRect.Width);
    }

    [Fact]
    public void LegacyReadOnlyTemplateId_InConfig_MaterializesIntoEditableLayoutSet()
    {
        var cfg = AppConfig.CreateDefault();
        cfg.ActiveLayoutId = LayoutTemplates.ThirdSplitId;
        cfg.MonitorLayoutBindings[@"\\.\DISPLAY2"] = LayoutTemplates.QuarterSplitId;

        var report = ConfigValidator.ValidateAndNormalize(cfg);
        var normalized = report.NormalizedConfig;

        Assert.False(normalized.GetActiveLayout().IsBuiltInTemplate);
        Assert.Equal("기본 3분할", normalized.GetActiveLayout().Name);
        Assert.Equal(3, normalized.GetActiveLayout().Zones.Count);

        string mon2BoundId = normalized.MonitorLayoutBindings[@"\\.\DISPLAY2"];
        var mon2Layout = normalized.FindLayoutById(mon2BoundId);
        Assert.NotNull(mon2Layout);
        Assert.False(mon2Layout!.IsBuiltInTemplate);
        Assert.Equal("기본 4분할", mon2Layout.Name);
        Assert.Equal(4, mon2Layout.Zones.Count);
    }

    [Fact]
    public void PerMonitorSnapResolution_SwitchesZonesDynamicallyAcrossLandscapeAndPortraitMonitors()
    {
        var cfg = AppConfig.CreateDefault();
        var thirdsLayout = new LayoutSet
        {
            Id = "layout-mon1-thirds",
            Name = "가로 3분할",
            Zones = LayoutTemplates.CreateZones(LayoutTemplates.ThirdSplitId)
        };
        var portraitLayout = new LayoutSet
        {
            Id = "layout-portrait",
            Name = "세로 2단",
            Zones =
            [
                new CustomZone { Id = "p-top", Name = "상단 문서", Order = 0, X = 0, Y = 0, Width = 100, Height = 60, EnableDragSnap = true },
                new CustomZone { Id = "p-bot", Name = "하단 메신저", Order = 1, X = 0, Y = 60, Width = 100, Height = 40, EnableDragSnap = true }
            ]
        };
        cfg.LayoutSets.Add(thirdsLayout);
        cfg.LayoutSets.Add(portraitLayout);
        cfg.MonitorLayoutBindings[@"\\.\DISPLAY1"] = thirdsLayout.Id;
        cfg.MonitorLayoutBindings[@"\\.\DISPLAY2"] = portraitLayout.Id;
        cfg.General.SnapTarget = SnapTargetMode.PerMonitorLayout;

        var clock = new FakeClock();
        var probe = new MultiMonitorSnapProbe { Config = cfg };
        var sm = new DragSnapStateMachine(clock, probe, () => DragSnapOptions.Default);

        Assert.True(sm.OnMoveSizeStart(500));

        // Cursor on Monitor 1 (x=1200 -> Center 1/3 of 2560px)
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.WindowRect = probe.WindowRect.Offset(60, 20);
        probe.CursorX = 1200;
        probe.CursorY = 400;
        var stMon1 = sm.OnPollTick();
        Assert.True(stMon1.IsVisible);
        Assert.Equal("중앙 1/3", stMon1.HighlightedZone?.Name);

        // Drag cursor onto Monitor 2 Portrait (x=2900, y=1500 -> bottom 40% zone "p-bot")
        clock.Advance(TimeSpan.FromMilliseconds(16));
        probe.CursorX = 2900;
        probe.CursorY = 1500;
        var stMon2 = sm.OnPollTick();
        Assert.True(stMon2.IsVisible);
        Assert.Equal("p-bot", stMon2.HighlightedZone?.Id);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        var commit = sm.OnMoveSizeEnd(500);
        Assert.NotNull(commit);
        Assert.Equal("p-bot", commit!.Zone.Id);
        Assert.Equal(probe.Monitor2Portrait.DeviceName, commit.TargetMonitor.DeviceName);

        // Switch SnapTarget to ActiveLayoutFixed -> both monitors must use ActiveLayoutId ("layout-default")!
        cfg.General.SnapTarget = SnapTargetMode.ActiveLayoutFixed;
        Assert.Equal(LayoutSet.DefaultLayoutId, cfg.ResolveLayoutForMonitor(probe.Monitor1).Id);
        Assert.Equal(LayoutSet.DefaultLayoutId, cfg.ResolveLayoutForMonitor(probe.Monitor2Portrait).Id);
    }

    [Fact]
    public void HotkeyValidator_AndConfigValidator_EnforceLayoutSwitchUniquenessAndAllowCrossLayoutZoneReuse()
    {
        var cfg = AppConfig.CreateDefault();
        var hk1 = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x31, "1");
        var hkZone = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x5A, "Z");

        cfg.LayoutSets[0].SwitchHotkey = hk1;
        cfg.LayoutSets[0].Zones[0].Hotkey = hkZone;

        var layout2 = new LayoutSet
        {
            Id = "layout-2",
            Name = "레이아웃 2",
            Zones = [new CustomZone { Id = "z-b1", Name = "B영역", Order = 0, X = 0, Y = 0, Width = 50, Height = 100 }]
        };
        cfg.LayoutSets.Add(layout2);

        // Layout 2 switch hotkey colliding with Layout 1 switch hotkey -> rejected!
        var dupSwitch = HotkeyValidator.ValidateWithDuplicates(hk1, cfg, excludeLayoutSwitchId: "layout-2");
        Assert.False(dupSwitch.IsValid);
        Assert.Equal(HotkeyValidationError.DuplicateBinding, dupSwitch.Error);

        // Layout 2 zone reusing Layout 1 zone hotkey -> ALLOWED because only active layout's zones are globally registered!
        var crossLayoutZone = HotkeyValidator.ValidateWithDuplicates(hkZone, cfg, targetLayoutId: "layout-2");
        Assert.True(crossLayoutZone.IsValid);

        // Same layout zone duplicating Layout 1 zone hotkey -> REJECTED!
        var sameLayoutZone = HotkeyValidator.ValidateWithDuplicates(hkZone, cfg, targetLayoutId: LayoutSet.DefaultLayoutId);
        Assert.False(sameLayoutZone.IsValid);

        // Stale monitor binding is removed by ConfigValidator
        cfg.MonitorLayoutBindings[@"\\.\DISPLAY9"] = "layout-nonexistent";
        var report = ConfigValidator.ValidateAndNormalize(cfg);
        Assert.False(report.NormalizedConfig.MonitorLayoutBindings.ContainsKey(@"\\.\DISPLAY9"));
    }

    [Fact]
    public void WinHotKeyConflictDetector_FindsExactCollisionsIgnoresDisabledAndWinKeyItemsAndHandlesErrorsSafely()
    {
        string winHotKeyJson = """
        {
          "schemaVersion": 2,
          "items": [
            {
              "id": "1",
              "name": "04.project",
              "type": "folder",
              "hotkey": { "modifiers": ["Alt", "Shift"], "virtualKey": 37 },
              "enabled": true
            },
            {
              "id": "2",
              "name": "https://docs.google.com/spreadsheets/d/very-long-document-identifier-1234567890",
              "type": "url",
              "hotkey": { "modifiers": ["Control", "Alt"], "virtualKey": 69 },
              "enabled": true
            },
            {
              "id": "3",
              "name": "Disabled App",
              "type": "app",
              "hotkey": { "modifiers": ["Alt", "Shift"], "virtualKey": 39 },
              "enabled": false
            },
            {
              "id": "4",
              "name": "WinKey App",
              "type": "app",
              "hotkey": { "modifiers": ["Win", "Shift"], "virtualKey": 83 },
              "enabled": true
            },
            {
              "id": "5",
              "name": "Antigravity",
              "type": "app",
              "hotkey": { "modifiers": ["Control", "Alt"], "virtualKey": 49 },
              "enabled": true
            }
          ]
        }
        """;

        var env = new FakeWinHotKeyEnv();
        env.AddFile(@"C:\Users\test\AppData\Roaming\WinHotKey\config.json", winHotKeyJson);
        var detector = new WinHotKeyConflictDetector(env);

        var cfg = AppConfig.CreateDefault();
        cfg.LayoutSets[0].Zones[0].Hotkey = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 69, "E");
        cfg.LayoutSets[0].SwitchHotkey = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 49, "1");

        var scan = detector.Detect(cfg);

        Assert.True(scan.IsConfigFound);
        Assert.Equal(3, scan.ActiveExternalItemCount);
        Assert.Equal(3, scan.Conflicts.Count);

        var splitConflict = Assert.Single(scan.Conflicts, c => c.OwnerKind == KeytileHotkeyOwnerKind.SplitPreset);
        Assert.Equal("04.project (폴더)", splitConflict.WinHotKeyDisplayName);
        Assert.Equal(0, splitConflict.SuggestedTabIndex);

        var zoneConflict = Assert.Single(scan.Conflicts, c => c.OwnerKind == KeytileHotkeyOwnerKind.CustomZone);
        Assert.Contains("…", zoneConflict.WinHotKeyDisplayName);
        Assert.EndsWith("(웹)", zoneConflict.WinHotKeyDisplayName);
        Assert.Equal(1, zoneConflict.SuggestedTabIndex);

        var switchConflict = Assert.Single(scan.Conflicts, c => c.OwnerKind == KeytileHotkeyOwnerKind.LayoutSwitch);
        Assert.Equal("Antigravity (앱)", switchConflict.WinHotKeyDisplayName);
        Assert.NotEmpty(scan.ConflictFingerprint);

        // Missing config file fails safely
        var emptyEnv = new FakeWinHotKeyEnv();
        emptyEnv.AddMissingCandidate(@"C:\nonexistent\WinHotKey\config.json");
        var emptyScan = new WinHotKeyConflictDetector(emptyEnv).Detect(cfg);
        Assert.False(emptyScan.IsConfigFound);
        Assert.False(emptyScan.HasConflicts);

        // Corrupted JSON fails safely without throwing
        var badEnv = new FakeWinHotKeyEnv();
        badEnv.AddFile(@"C:\bad\WinHotKey\config.json", "{ broken json !!!");
        var badScan = new WinHotKeyConflictDetector(badEnv).Detect(cfg);
        Assert.True(badScan.IsConfigFound);
        Assert.False(badScan.HasConflicts);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
