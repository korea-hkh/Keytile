using System.Windows;
using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Views;

namespace Keytile.App.Services;

/// <summary>
/// Central application orchestrator uniting services, tray, hotkeys, drag-snap,
/// multi-profile & multi-layout switching, per-monitor layout mapping,
/// WinHotKey/PowerToys conflict detection, Undo/Cycle/Monitor transfer, theme engine,
/// OSD toast, and lazy MainWindow lifecycle.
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
    public WinHotKeyConflictDetector WinHotKeyDetector { get; }
    public UpdateService UpdateService { get; }
    public SingleInstanceService SingleInstance { get; }

    public bool IsElevated { get; }
    public ProtectedPathStatus ProtectedPath { get; }
    public PowerToysDetectionResult LastPowerToysResult { get; private set; } =
        new(PowerToysConflictStatus.NoConflict, string.Empty);
    public WinHotKeyScanResult LastWinHotKeyScan { get; private set; } = WinHotKeyScanResult.Empty;
    public UpdateCheckResult? LastUpdateCheck { get; private set; }
    public bool IsCheckingForUpdates { get; private set; }

    private readonly Dispatcher _uiDispatcher;
    private MainWindow? _mainWindow;
    private nint _mainWindowHwnd;
    private TrayPopupWindow? _trayPopup;
    private OsdToastWindow? _osdToast;
    private string _lastWarnedWinHotKeyFingerprint = string.Empty;
    private bool _updateDialogOpen;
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
            monitor => ConfigService.Current.ResolveLayoutForMonitor(monitor).Zones,
            () =>
            {
                var g = ConfigService.Current.General;
                return new DragSnapOptions(g.SnapMode, g.SnapToNearestZone, g.EnableAdjacentZoneMerge, g.ScreenMarginPx, g.WindowGapPx);
            },
            Diagnostics);
        StartupService = new StartupService(Diagnostics);
        PowerToysDetector = new PowerToysDetector();
        WinHotKeyDetector = new WinHotKeyConflictDetector();
        UpdateService = new UpdateService(diagnostics: Diagnostics);

        WireEvents();
    }

    public void Start(bool startMinimized)
    {
        // 1. Cold-start config load (with automatic v1->v2->v3 migration & corruption quarantine)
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

        // 6. Run PowerToys, WinHotKey & background GitHub Release update checks asynchronously
        if (ConfigService.Current.General.EnableShiftDragSnapBeta)
        {
            RunPowerToysCheckAsync(triggeredByUserToggle: false);
        }
        RunWinHotKeyCheckAsync(allowPopup: true);

        if (ConfigService.Current.General.EnableAutoUpdateCheck)
        {
            _ = RunStartupUpdateCheckAsync();
        }

        Diagnostics.Info("App", $"Keytile v1.3 started (elevated={IsElevated}, minimized={startMinimized}, taskbarFilter={MessageWindow.TaskbarCreatedFilterAllowed}).");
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

    public void SetWinHotKeyConflictCheckEnabled(bool enabled)
    {
        ConfigService.Current.General.EnableWinHotKeyConflictCheck = enabled;
        if (enabled)
            ConfigService.Current.General.SuppressWinHotKeyWarning = false;

        ConfigService.RequestSave();
        if (enabled)
        {
            _lastWarnedWinHotKeyFingerprint = string.Empty;
            RunWinHotKeyCheckAsync(allowPopup: true);
        }
        else
        {
            StateChanged?.Invoke();
        }
    }

    public void SetAutoUpdateCheckEnabled(bool enabled)
    {
        ConfigService.Current.General.EnableAutoUpdateCheck = enabled;
        ConfigService.RequestSave();
        StateChanged?.Invoke();
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool showDialogIfAvailable, Window? owner = null)
    {
        if (IsCheckingForUpdates)
        {
            return LastUpdateCheck ?? new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                UpdateService.CurrentVersion,
                null,
                "업데이트를 확인하는 중입니다...");
        }

        IsCheckingForUpdates = true;
        StateChanged?.Invoke();

        UpdateCheckResult result;
        try
        {
            result = await UpdateService.CheckForUpdateAsync().ConfigureAwait(false);
        }
        finally
        {
            IsCheckingForUpdates = false;
        }

        LastUpdateCheck = result;
        await _uiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            StateChanged?.Invoke();

            if (showDialogIfAvailable &&
                result.Status == UpdateCheckStatus.UpdateAvailable &&
                result.LatestRelease is not null)
            {
                ShowUpdateDialog(result.LatestRelease, owner);
            }
        });

        return result;
    }

    public void ShowUpdateDialog(UpdateReleaseInfo release, Window? owner = null)
    {
        if (_disposed || _updateDialogOpen)
            return;

        _updateDialogOpen = true;
        try
        {
            var dialog = new UpdateAvailableDialog(
                UpdateService,
                UpdateService.CurrentVersion,
                release,
                preferInstaller: ProtectedPath.IsProtected,
                applyCallback: ApplyDownloadedUpdate);

            var resolvedOwner = owner ?? (_mainWindow is not null && _mainWindow.IsVisible ? _mainWindow : null);
            if (resolvedOwner is not null)
            {
                dialog.Owner = resolvedOwner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            dialog.ShowDialog();

            if (dialog.SkipThisVersion)
            {
                ConfigService.Current.General.SkippedUpdateVersion = release.VersionText;
                ConfigService.RequestSave();
                StateChanged?.Invoke();
            }
        }
        finally
        {
            _updateDialogOpen = false;
        }
    }

    public UpdateApplyResult ApplyDownloadedUpdate(UpdateDownloadResult download)
    {
        if (!download.Success || string.IsNullOrWhiteSpace(download.DownloadedFilePath))
            return new UpdateApplyResult(false, false, download.ErrorMessage ?? "다운로드된 업데이트 파일이 없습니다.");

        ConfigService.FlushSync();
        SingleInstance.ReleaseMutexForHandoff();

        UpdateApplyResult result;
        if (download.IsInstallerPackage)
        {
            result = UpdateService.LaunchVerifiedInstaller(download.DownloadedFilePath);
        }
        else
        {
            string exePath = StartupService.GetCurrentExecutablePath();
            string appDir = System.IO.Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            result = UpdateService.LaunchPortableZipUpdater(download.DownloadedFilePath, appDir, Environment.ProcessId);
        }

        if (!result.Launched)
        {
            SingleInstance.TryReacquireMutexAfterCancelledHandoff();
            return result;
        }

        Diagnostics.Info("Update", $"Launched updater (installer={download.IsInstallerPackage}); exiting current Keytile process.");
        _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, ShutdownApplication);
        return result;
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);
            if (_disposed || !ConfigService.Current.General.EnableAutoUpdateCheck)
                return;

            var result = await UpdateService.CheckForUpdateAsync().ConfigureAwait(false);
            LastUpdateCheck = result;

            await _uiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                StateChanged?.Invoke();

                if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is not null)
                {
                    string? skipped = ConfigService.Current.General.SkippedUpdateVersion;
                    if (string.Equals(skipped, result.LatestRelease.VersionText, StringComparison.OrdinalIgnoreCase))
                        return;

                    // Avoid interrupting an exclusive fullscreen game/presentation
                    nint fg = WindowOps.GetForegroundRootWindow();
                    if (fg != 0 && fg != _mainWindowHwnd)
                    {
                        var mon = MonitorService.FromWindow(fg);
                        if (mon is not null && WindowFilter.IsWindowFullscreen(fg, mon))
                            return;
                    }

                    ShowUpdateDialog(result.LatestRelease);
                }
            });
        }
        catch (Exception ex)
        {
            Diagnostics.Warn("Update", $"Startup update check skipped: {ex.Message}");
        }
    }

    // =========================================================================
    // Shortcut Profile Management (v1.2)
    // =========================================================================

    public void SwitchProfile(string profileId, bool showToast = false)
    {
        var profiles = ConfigService.Current.ShortcutProfiles;
        var target = profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
        if (target is null)
            return;

        ConfigService.Current.ActiveProfileId = target.Id;
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        NotifyConfigMutated(reconcileHotkeys: true);
        RunWinHotKeyCheckAsync(allowPopup: true);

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

    // =========================================================================
    // Multi-Layout Set & Per-Monitor Mapping Management (v1.3)
    // =========================================================================

    public void SwitchLayout(string layoutId, bool showToast = false)
    {
        var cfg = ConfigService.Current;
        var target = cfg.FindLayoutById(layoutId);
        if (target is null)
            return;

        cfg.ActiveLayoutId = target.Id;
        cfg.SyncActiveLayoutToLegacyCustomZones();
        NotifyConfigMutated(reconcileHotkeys: true);

        if (showToast)
        {
            string label = target.IsBuiltInTemplate ? LayoutTemplates.GetShortName(target.Id) : target.Name;
            ShowOsd($"레이아웃: {label}", MonitorService.GetPrimaryMonitor());
        }
    }

    public LayoutSet AddLayoutSet(string name, LayoutSet? cloneFrom = null, bool activateGlobally = true)
    {
        var cfg = ConfigService.Current;
        string newId = $"layout-{Guid.NewGuid():N}"[..16];
        LayoutSet created;

        if (cloneFrom is not null)
        {
            created = cloneFrom.DeepClone(newId: newId, newName: name, clearHotkeys: true);
        }
        else
        {
            created = new LayoutSet
            {
                Id = newId,
                Name = name,
                SwitchHotkey = null,
                Zones =
                [
                    new CustomZone
                    {
                        Id = $"zone-{Guid.NewGuid():N}"[..17],
                        Name = "영역 1",
                        Order = 0,
                        Unit = ZoneUnit.Percentage,
                        X = 10.0,
                        Y = 10.0,
                        Width = 80.0,
                        Height = 80.0,
                        EnableDragSnap = true,
                        AccentColor = CustomZone.DefaultAccentColor,
                        Hotkey = null
                    }
                ]
            };
        }

        cfg.LayoutSets.Add(created);
        if (activateGlobally)
            cfg.ActiveLayoutId = created.Id;
        cfg.SyncActiveLayoutToLegacyCustomZones();
        NotifyConfigMutated(reconcileHotkeys: true);
        return created;
    }

    public bool RenameLayoutSet(string layoutId, string newName)
    {
        if (LayoutTemplates.IsBuiltInTemplateId(layoutId))
            return false;

        string trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;
        if (trimmed.Length > 32)
            trimmed = trimmed[..32];

        var layout = ConfigService.Current.LayoutSets
            .FirstOrDefault(l => string.Equals(l.Id, layoutId, StringComparison.Ordinal));
        if (layout is null)
            return false;

        layout.Name = trimmed;
        NotifyConfigMutated(reconcileHotkeys: false);
        return true;
    }

    public bool DeleteLayoutSet(string layoutId)
    {
        if (LayoutTemplates.IsBuiltInTemplateId(layoutId))
            return false;

        var cfg = ConfigService.Current;
        if (cfg.LayoutSets.Count <= 1)
            return false;

        int idx = cfg.LayoutSets.FindIndex(l => string.Equals(l.Id, layoutId, StringComparison.Ordinal));
        if (idx < 0)
            return false;

        cfg.LayoutSets.RemoveAt(idx);

        // Clean up any monitor bindings pointing to the deleted layout
        foreach (var monKey in cfg.MonitorLayoutBindings.Keys.ToList())
        {
            if (string.Equals(cfg.MonitorLayoutBindings[monKey], layoutId, StringComparison.Ordinal))
                cfg.MonitorLayoutBindings.Remove(monKey);
        }

        if (string.Equals(cfg.ActiveLayoutId, layoutId, StringComparison.Ordinal))
        {
            var next = cfg.LayoutSets[Math.Min(idx, cfg.LayoutSets.Count - 1)];
            cfg.ActiveLayoutId = next.Id;
        }
        cfg.SyncActiveLayoutToLegacyCustomZones();
        NotifyConfigMutated(reconcileHotkeys: true);
        return true;
    }

    public void SetMonitorLayoutBinding(string monitorDeviceName, string? layoutId)
    {
        if (string.IsNullOrWhiteSpace(monitorDeviceName))
            return;

        var cfg = ConfigService.Current;
        if (string.IsNullOrWhiteSpace(layoutId))
        {
            cfg.MonitorLayoutBindings.Remove(monitorDeviceName);
        }
        else if (cfg.FindLayoutById(layoutId) is not null)
        {
            cfg.MonitorLayoutBindings[monitorDeviceName] = layoutId;
        }

        NotifyConfigMutated(reconcileHotkeys: false);
    }

    // =========================================================================
    // WinHotKey Conflict Detection & Modal (v1.3)
    // =========================================================================

    public void RefreshWinHotKeyScanSync()
    {
        if (_disposed) return;
        LastWinHotKeyScan = WinHotKeyDetector.Detect(ConfigService.Current);
    }

    public void ShowWinHotKeyWarningModal(Window? owner = null)
    {
        RefreshWinHotKeyScanSync();
        if (!LastWinHotKeyScan.HasConflicts)
            return;

        var dlg = new WinHotKeyWarningDialog(
            LastWinHotKeyScan.Conflicts,
            initialSuppress: ConfigService.Current.General.SuppressWinHotKeyWarning);

        var resolvedOwner = owner ?? (_mainWindow is not null && _mainWindow.IsVisible ? _mainWindow : null);
        if (resolvedOwner is not null)
            dlg.Owner = resolvedOwner;

        dlg.ShowDialog();
        if (dlg.SuppressFutureWarnings != ConfigService.Current.General.SuppressWinHotKeyWarning)
        {
            ConfigService.Current.General.SuppressWinHotKeyWarning = dlg.SuppressFutureWarnings;
            ConfigService.RequestSave();
        }

        if (dlg.GoToSettingsRequested)
        {
            ShowSettingsWindow(selectTabIndex: dlg.SuggestedTabIndex);
        }
    }

    private void RunWinHotKeyCheckAsync(bool allowPopup)
    {
        var snapshot = ConfigService.Current.DeepClone();
        _ = Task.Run(() =>
        {
            var scan = WinHotKeyDetector.Detect(snapshot);
            LastWinHotKeyScan = scan;

            _uiDispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                StateChanged?.Invoke();

                if (!allowPopup ||
                    !ConfigService.Current.General.EnableWinHotKeyConflictCheck ||
                    ConfigService.Current.General.SuppressWinHotKeyWarning ||
                    !scan.HasConflicts)
                {
                    return;
                }

                string fp = scan.ConflictFingerprint;
                if (string.Equals(fp, _lastWarnedWinHotKeyFingerprint, StringComparison.Ordinal))
                    return;

                _lastWarnedWinHotKeyFingerprint = fp;
                ShowWinHotKeyWarningModal();
            });
        });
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
        _lastWarnedWinHotKeyFingerprint = string.Empty;
        RunWinHotKeyCheckAsync(allowPopup: true);
        StateChanged?.Invoke();

        string suffix = warnings.Count > 0 ? $" (일부 항목 {warnings.Count}건 자동 정규화)" : string.Empty;
        return (true, $"설정을 성공적으로 가져왔습니다.{suffix}");
    }

    public void NotifyConfigMutated(bool reconcileHotkeys)
    {
        ConfigService.Current.SyncActiveProfileToLegacySplitHotkeys();
        ConfigService.Current.SyncActiveLayoutToLegacyCustomZones();
        if (reconcileHotkeys)
        {
            HotkeyService.Reconcile(ConfigService.Current);
            LastWinHotKeyScan = WinHotKeyDetector.Detect(ConfigService.Current);
        }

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

        if (!string.IsNullOrEmpty(target.LayoutSwitchId))
        {
            string targetId = target.LayoutSwitchId;
            _uiDispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    SwitchLayout(targetId, showToast: true);
            });
            return;
        }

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
            var activeLayout = ConfigService.Current.GetActiveLayout();
            var zone = activeLayout.Zones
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
            layouts: cfg.GetAllSelectableLayouts(),
            activeLayoutId: cfg.GetActiveLayout().Id,
            profiles: cfg.ShortcutProfiles,
            activeProfileId: cfg.GetActiveProfile().Id,
            openSettings: () => ShowSettingsWindow(),
            setSnapEnabled: enabled => SetShiftDragSnapEnabled(enabled, fromUserToggle: true),
            switchLayout: id => SwitchLayout(id, showToast: true),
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
        UpdateService.Dispose();
        ConfigService.Dispose();
        SingleInstance.Dispose();
    }
}
