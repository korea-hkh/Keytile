using System.Windows;
using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Views;

namespace Keytile.App.Services;

/// <summary>
/// Central application orchestrator uniting services, tray, hotkeys, drag-snap,
/// multi-profile switching, Undo/Cycle/Monitor transfer, theme engine, OSD toast, and lazy MainWindow lifecycle.
/// </summary>
public sealed class AppController : IDisposable
{
    public DiagnosticsService Diagnostics { get; }
    public ConfigService ConfigService { get; }
    public MonitorService MonitorService { get; }
    public WindowFilterService WindowFilter { get; }
    public WindowCaptureService WindowCapture { get; }
    public InstalledAppSearchService InstalledAppSearch { get; }
    public Win32WindowOperations WindowOps { get; }
    public WindowHistoryService WindowHistory { get; }
    public WindowManagerService WindowManager { get; }
    public PlacementDispatcher PlacementDispatcher { get; }
    public MessageWindow MessageWindow { get; }
    public HotkeyService HotkeyService { get; }
    public TrayIconService TrayIcon { get; }
    public SnapOverlayManager OverlayManager { get; }
    public DragSnapService DragSnap { get; }
    public StartupService StartupService { get; }
    public PowerToysDetector PowerToysDetector { get; }
    public SingleInstanceService SingleInstance { get; }

    public bool IsElevated { get; }
    public ProtectedPathStatus ProtectedPath { get; }
    public PowerToysDetectionResult LastPowerToysResult { get; private set; } =
        new(PowerToysConflictStatus.NoConflict, string.Empty);

    private readonly Dispatcher _uiDispatcher;
    private MainWindow? _mainWindow;
    private nint _mainWindowHwnd;
    private TrayPopupWindow? _trayPopup;
    private OsdToastWindow? _osdToast;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action? ConfigSaved;

    public AppController(
        SingleInstanceService singleInstance,
        DiagnosticsService diagnostics,
        Dispatcher uiDispatcher,
        string? configDirectory = null)
    {
        SingleInstance = singleInstance;
        Diagnostics = diagnostics;
        _uiDispatcher = uiDispatcher;

        IsElevated = SingleInstanceService.IsCurrentProcessElevated();
        ProtectedPath = StartupService.EvaluateProtectedInstallPath();

        ConfigService = new ConfigService(configDirectory: configDirectory, diagnostics: Diagnostics);
        MonitorService = new MonitorService();
        WindowFilter = new WindowFilterService(
            excludedProcessesProvider: () => ConfigService.Current.General.ExcludedProcessNames,
            allowedOwnWindowProvider: () => _mainWindowHwnd);
        WindowCapture = new WindowCaptureService(MonitorService, WindowFilter);
        InstalledAppSearch = new InstalledAppSearchService(WindowCapture);
        WindowOps = new Win32WindowOperations(MonitorService, WindowFilter);
        WindowHistory = new WindowHistoryService();
        WindowManager = new WindowManagerService(WindowOps, Diagnostics, WindowHistory);
        PlacementDispatcher = new PlacementDispatcher(WindowOps, WindowManager, Diagnostics, history: WindowHistory);
        MessageWindow = new MessageWindow();
        HotkeyService = new HotkeyService(MessageWindow, Diagnostics);
        TrayIcon = new TrayIconService(MessageWindow, Diagnostics);
        OverlayManager = new SnapOverlayManager(MonitorService);
        DragSnap = new DragSnapService(
            MonitorService,
            WindowFilter,
            PlacementDispatcher,
            OverlayManager,
            () => ConfigService.Current.CustomZones,
            () =>
            {
                var g = ConfigService.Current.General;
                return new DragSnapOptions(g.SnapMode, g.SnapToNearestZone, g.EnableAdjacentZoneMerge, g.ScreenMarginPx);
            },
            Diagnostics);
        StartupService = new StartupService(Diagnostics);
        PowerToysDetector = new PowerToysDetector();

        WireEvents();
    }

    public void Start(bool startMinimized)
    {
        // 1. Cold-start config load (with automatic v1->v2 migration & corruption quarantine)
        var loadResult = ConfigService.Load();
        if (loadResult.Status is ConfigLoadStatus.CorruptedWithBackupAvailable or ConfigLoadStatus.CorruptedNoBackup)
        {
            var dialog = new ConfigRecoveryDialog(loadResult.CorruptedBackupPath, loadResult.RecoverableBackupPath);
            dialog.ShowDialog();
            if (dialog.RestoreFromBackup && loadResult.RecoverableBackupConfig is not null)
            {
                ConfigService.ApplyAndSaveSync(loadResult.RecoverableBackupConfig, forceSnapshot: true);
            }
            else
            {
                ConfigService.ApplyAndSaveSync(AppConfig.CreateDefault(), forceSnapshot: true);
            }
        }

        // Apply saved theme immediately before creating UI
        ThemeManager.Apply(ConfigService.Current.General.Theme);

        // Sync StartupMode config with actual OS registration state
        var actualStartup = StartupService.DetectCurrentStartupMode();
        if (ConfigService.Current.General.StartupMode != actualStartup)
        {
            ConfigService.Current.General.StartupMode = actualStartup;
            ConfigService.RequestSave();
        }

        // 2. Register global hotkeys & tray icon
        HotkeyService.Reconcile(ConfigService.Current);
        TrayIcon.Initialize(IsElevated ? "Keytile (관리자 모드)" : "Keytile");

        // 3. Activate Shift+Drag snap if enabled
        DragSnap.SetEnabled(ConfigService.Current.General.EnableShiftDragSnapBeta);

        // 4. Pre-warm 1x1 monitor overlays at ApplicationIdle
        _uiDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (!_disposed && ConfigService.Current.General.EnableShiftDragSnapBeta)
                OverlayManager.PreWarmAllMonitors();
            if (!_disposed && startMinimized)
                TrimIdleMemory();
        });

        // 5. Show MainWindow immediately unless started via --minimized
        if (!startMinimized)
        {
            ShowSettingsWindow();
        }

        // 6. Run PowerToys detection asynchronously once at startup (if Snap is ON)
        if (ConfigService.Current.General.EnableShiftDragSnapBeta)
        {
            RunPowerToysCheckAsync(triggeredByUserToggle: false);
        }

        Diagnostics.Info("App", $"Keytile v1.2 started (elevated={IsElevated}, minimized={startMinimized}, taskbarFilter={MessageWindow.TaskbarCreatedFilterAllowed}).");
    }

    public void ShowSettingsWindow(int? selectTabIndex = null)
    {
        if (_disposed) return;

        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(this);
            _mainWindow.SourceInitialized += (_, _) =>
            {
                if (_mainWindow is not null)
                    _mainWindowHwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle;
            };
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Show();
            _mainWindowHwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle;
        }
        else
        {
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Show();
        }

        if (selectTabIndex.HasValue)
            _mainWindow.SelectTab(selectTabIndex.Value);

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    public void SetShiftDragSnapEnabled(bool enabled, bool fromUserToggle = true)
    {
        if (ConfigService.Current.General.EnableShiftDragSnapBeta == enabled)
            return;

        ConfigService.Current.General.EnableShiftDragSnapBeta = enabled;
        DragSnap.SetEnabled(enabled);

        if (enabled)
        {
            _uiDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!_disposed)
                    OverlayManager.PreWarmAllMonitors();
            });
            if (fromUserToggle)
                RunPowerToysCheckAsync(triggeredByUserToggle: true);
        }
        else
        {
            OverlayManager.HideAll();
        }

        ConfigService.RequestSave();
        StateChanged?.Invoke();
    }

    public void SetTheme(ThemePreference preference)
    {
        ConfigService.Current.General.Theme = preference;
        ThemeManager.Apply(preference);
        ConfigService.RequestSave();
        StateChanged?.Invoke();
    }

    public void SwitchProfile(string profileId, bool showToast = false)
    {
        var profiles = ConfigService.Current.ShortcutProfiles;
        var target = profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
        if (target is null)
            return;

        ConfigService.Current.ActiveProfileId = target.Id;
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        NotifyConfigMutated(reconcileHotkeys: true);

        if (showToast)
            ShowOsd($"프로필: {target.Name}", MonitorService.GetPrimaryMonitor());
    }

    public ShortcutProfile AddProfile(string name, bool empty)
    {
        string id = $"profile-{Guid.NewGuid():N}"[..16];
        var profile = empty
            ? ShortcutProfile.CreateEmpty(id, name)
            : ShortcutProfile.CreateDefault(id, name);
        ConfigService.Current.ShortcutProfiles.Add(profile);
        ConfigService.Current.ActiveProfileId = profile.Id;
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        NotifyConfigMutated(reconcileHotkeys: true);
        return profile;
    }

    public bool RenameProfile(string profileId, string newName)
    {
        string trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;
        if (trimmed.Length > 32)
            trimmed = trimmed[..32];

        var profile = ConfigService.Current.ShortcutProfiles
            .FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
        if (profile is null)
            return false;

        profile.Name = trimmed;
        NotifyConfigMutated(reconcileHotkeys: false);
        return true;
    }

    public bool DeleteProfile(string profileId)
    {
        var profiles = ConfigService.Current.ShortcutProfiles;
        if (profiles.Count <= 1)
            return false;

        int idx = profiles.FindIndex(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
        if (idx < 0)
            return false;

        profiles.RemoveAt(idx);
        var next = profiles[Math.Min(idx, profiles.Count - 1)];
        ConfigService.Current.ActiveProfileId = next.Id;
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        NotifyConfigMutated(reconcileHotkeys: true);
        return true;
    }

    public (bool Success, string Message) ImportConfigFromFile(string filePath)
    {
        var (ok, imported, warnings, err) = ConfigService.TryImportFromFile(filePath);
        if (!ok || imported is null)
            return (false, err ?? "설정을 가져올 수 없었습니다.");

        ConfigService.ApplyAndSaveSync(imported, forceSnapshot: true);
        ThemeManager.Apply(ConfigService.Current.General.Theme);
        DragSnap.SetEnabled(ConfigService.Current.General.EnableShiftDragSnapBeta);
        HotkeyService.Reconcile(ConfigService.Current);
        StateChanged?.Invoke();

        string suffix = warnings.Count > 0 ? $" (일부 항목 {warnings.Count}건 자동 정규화)" : string.Empty;
        return (true, $"설정을 성공적으로 가져왔습니다.{suffix}");
    }

    public void NotifyConfigMutated(bool reconcileHotkeys)
    {
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        if (reconcileHotkeys)
            HotkeyService.Reconcile(ConfigService.Current);

        ConfigService.RequestSave();
        StateChanged?.Invoke();
    }

    public StartupOperationResult ChangeStartupMode(StartupMode desiredMode)
    {
        var result = StartupService.ApplyStartupMode(desiredMode);
        ConfigService.Current.General.StartupMode = result.AppliedMode;
        ConfigService.RequestSave();
        StateChanged?.Invoke();
        return result;
    }

    public (bool Launched, bool WasUserCancelled, string? ErrorMessage) RestartAsAdministrator()
    {
        if (IsElevated)
            return (false, false, "이미 관리자 모드로 실행 중입니다.");

        ConfigService.FlushSync();
        string exePath = StartupService.GetCurrentExecutablePath();
        var result = SingleInstanceService.TryLaunchElevatedRestart(exePath);

        if (result.Launched)
        {
            ShutdownApplication();
        }

        return result;
    }

    public void ShowOsd(string message, MonitorSnapshot? monitor)
    {
        if (_disposed || !ConfigService.Current.General.EnableOsdToast || string.IsNullOrWhiteSpace(message))
            return;

        _uiDispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _osdToast ??= new OsdToastWindow();
            _osdToast.ShowToast(message, monitor ?? MonitorService.GetPrimaryMonitor());
        });
    }

    public void ShutdownApplication()
    {
        if (_disposed) return;

        Diagnostics.Info("App", "Shutting down Keytile cleanly.");
        ConfigService.FlushSync();

        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            try { _mainWindow.Close(); } catch { }
            _mainWindow = null;
        }

        if (_trayPopup is not null)
        {
            try { _trayPopup.Close(); } catch { }
            _trayPopup = null;
        }

        if (_osdToast is not null)
        {
            try { _osdToast.Close(); } catch { }
            _osdToast = null;
        }

        Dispose();
        Application.Current?.Shutdown(0);
    }

    private void WireEvents()
    {
        HotkeyService.ActionTriggered += OnHotkeyTriggered;
        DragSnap.SnapCommitted += commit =>
        {
            if (!string.IsNullOrWhiteSpace(commit.DisplayLabel))
                ShowOsd($"스냅: {commit.DisplayLabel}", commit.TargetMonitor);
        };
        TrayIcon.OpenSettingsRequested += () => _uiDispatcher.BeginInvoke(() => ShowSettingsWindow());
        TrayIcon.ContextMenuRequested += (x, y) => _uiDispatcher.BeginInvoke(() => ShowTrayPopup(x, y));
        SingleInstance.ShowSettingsSignaled += () => _uiDispatcher.BeginInvoke(() => ShowSettingsWindow());
        MessageWindow.DisplayOrWorkAreaChanged += OnDisplayOrWorkAreaChanged;
        MessageWindow.SystemThemeChanged += OnSystemThemeChanged;
        MessageWindow.SessionEnding += () => ConfigService.FlushSync();
        ConfigService.ConfigSaved += () => _uiDispatcher.BeginInvoke(() => ConfigSaved?.Invoke());
    }

    private void OnSystemThemeChanged()
    {
        if (_disposed) return;
        if (ConfigService.Current.General.Theme == ThemePreference.System)
        {
            _uiDispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    ThemeManager.Apply(ThemePreference.System);
            });
        }
    }

    private void OnHotkeyTriggered(HotkeyActionTarget target)
    {
        if (_disposed) return;

        // Avoid tiling MainWindow while user is actively recording a hotkey inside it
        if (_mainWindow is not null &&
            _mainWindow.IsRecordingHotkey &&
            WindowOps.GetForegroundRootWindow() == _mainWindowHwnd)
        {
            _mainWindow.NotifyExternalOrExistingHotkeyDuringRecord();
            return;
        }

        var gen = ConfigService.Current.General;

        if (target.SplitPresetId.HasValue)
        {
            var requested = target.SplitPresetId.Value;
            _ = Task.Run(async () =>
            {
                var (res, applied, mon) = await PlacementDispatcher.DispatchForegroundSplitWithInfoAsync(
                    requested, gen.ScreenMarginPx, gen.WindowGapPx, gen.EnableSplitCycle).ConfigureAwait(false);
                if (res.Outcome is PlacementOutcome.Success or PlacementOutcome.ConstrainedByApp)
                {
                    string label = SplitPresets.ById.TryGetValue(applied, out var def) ? def.DisplayName : applied.ToString();
                    ShowOsd(label, mon);
                }
            });
        }
        else if (target.UtilityActionId.HasValue)
        {
            var action = target.UtilityActionId.Value;
            _ = Task.Run(async () =>
            {
                var (res, label, mon) = await PlacementDispatcher.DispatchUtilityActionAsync(action, gen.ScreenMarginPx).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(label) &&
                    (res.Outcome is PlacementOutcome.Success or PlacementOutcome.ConstrainedByApp || action == UtilityActionId.UndoPlacement))
                {
                    ShowOsd(label, mon);
                }
            });
        }
        else if (!string.IsNullOrEmpty(target.CustomZoneId))
        {
            var zone = ConfigService.Current.CustomZones
                .FirstOrDefault(z => string.Equals(z.Id, target.CustomZoneId, StringComparison.Ordinal));
            if (zone is not null)
            {
                _ = Task.Run(async () =>
                {
                    var (res, mon) = await PlacementDispatcher.DispatchForegroundCustomZoneWithInfoAsync(zone, gen.ScreenMarginPx).ConfigureAwait(false);
                    if (res.Outcome is PlacementOutcome.Success or PlacementOutcome.ConstrainedByApp)
                        ShowOsd(zone.Name, mon);
                });
            }
        }
    }

    private void OnDisplayOrWorkAreaChanged()
    {
        if (_disposed) return;

        if (ConfigService.Current.General.EnableShiftDragSnapBeta)
        {
            OverlayManager.HideAll();
            OverlayManager.PreWarmAllMonitors();
        }

        _mainWindow?.RefreshMonitors();
    }

    private void ShowTrayPopup(int cursorX, int cursorY)
    {
        if (_disposed) return;

        if (_trayPopup is not null)
        {
            try { _trayPopup.Close(); } catch { }
            _trayPopup = null;
        }

        var monitor = MonitorService.FromPoint(cursorX, cursorY);
        var cfg = ConfigService.Current;
        var popup = new TrayPopupWindow(
            isElevated: IsElevated,
            isSnapEnabled: cfg.General.EnableShiftDragSnapBeta,
            profiles: cfg.ShortcutProfiles,
            activeProfileId: cfg.GetActiveProfile().Id,
            openSettings: () => ShowSettingsWindow(),
            setSnapEnabled: enabled => SetShiftDragSnapEnabled(enabled, fromUserToggle: true),
            switchProfile: id => SwitchProfile(id, showToast: true),
            exitApp: ShutdownApplication);

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_trayPopup, popup))
                _trayPopup = null;
        };

        _trayPopup = popup;
        popup.Show();
        popup.PositionNearCursor(cursorX, cursorY, monitor);
        popup.Activate();
    }

    private void RunPowerToysCheckAsync(bool triggeredByUserToggle)
    {
        _ = Task.Run(() =>
        {
            var result = PowerToysDetector.Detect();
            LastPowerToysResult = result;

            _uiDispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;

                StateChanged?.Invoke();

                if (result.Status == PowerToysConflictStatus.DirectShiftDragConflict ||
                    result.Status == PowerToysConflictStatus.PotentialConflictFallback)
                {
                    if (!triggeredByUserToggle && ConfigService.Current.General.SuppressPowerToysWarning)
                        return;

                    var dlg = new PowerToysWarningDialog(result.Summary);
                    if (_mainWindow is not null && _mainWindow.IsVisible)
                        dlg.Owner = _mainWindow;

                    dlg.ShowDialog();
                    if (dlg.SuppressFutureWarnings)
                    {
                        ConfigService.Current.General.SuppressPowerToysWarning = true;
                        ConfigService.RequestSave();
                    }

                    if (dlg.DisableKeytileSnap)
                    {
                        SetShiftDragSnapEnabled(false, fromUserToggle: false);
                    }
                }
            });
        });
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _mainWindowHwnd = 0;
        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        }

        _uiDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, TrimIdleMemory);
    }

    public static void TrimIdleMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Native.NativeMethods.EmptyWorkingSet(Native.NativeMethods.GetCurrentProcess());
        }
        catch
        {
            // Ignore trim failures.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DragSnap.Dispose();
        OverlayManager.Dispose();
        HotkeyService.Dispose();
        TrayIcon.Dispose();
        PlacementDispatcher.Dispose();
        MessageWindow.Dispose();
        ConfigService.Dispose();
        SingleInstance.Dispose();
    }
}
