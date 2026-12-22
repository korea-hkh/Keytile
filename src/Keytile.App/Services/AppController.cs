using System.Windows;
using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Views;

namespace Keytile.App.Services;

/// <summary>
/// Central application orchestrator uniting services, tray, hotkeys, drag-snap,
/// PowerToys checks, and lazy MainWindow lifecycle.
/// </summary>
public sealed class AppController : IDisposable
{
    public DiagnosticsService Diagnostics { get; }
    public ConfigService ConfigService { get; }
    public MonitorService MonitorService { get; }
    public WindowFilterService WindowFilter { get; }
    public WindowCaptureService WindowCapture { get; }
    public Win32WindowOperations WindowOps { get; }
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
    private TrayPopupWindow? _trayPopup;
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
        WindowFilter = new WindowFilterService();
        WindowCapture = new WindowCaptureService(MonitorService, WindowFilter);
        WindowOps = new Win32WindowOperations(MonitorService, WindowFilter);
        WindowManager = new WindowManagerService(WindowOps, Diagnostics);
        PlacementDispatcher = new PlacementDispatcher(WindowOps, WindowManager, Diagnostics);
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
            Diagnostics);
        StartupService = new StartupService(Diagnostics);
        PowerToysDetector = new PowerToysDetector();

        WireEvents();
    }

    public void Start(bool startMinimized)
    {
        // 1. Cold-start config load (with corruption quarantine & recovery dialog if needed)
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

        // 3. Activate Shift+Drag snap (v1.0 Beta) if enabled
        DragSnap.SetEnabled(ConfigService.Current.General.EnableShiftDragSnapBeta);

        // 4. Pre-warm 1x1 monitor overlays at ApplicationIdle so first Shift+Drag displays <= 50ms
        _uiDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (!_disposed && ConfigService.Current.General.EnableShiftDragSnapBeta)
                OverlayManager.PreWarmAllMonitors();
            if (!_disposed && startMinimized)
                TrimIdleMemory();
        });

        // 5. Initial UI display rule: show MainWindow immediately unless started via --minimized auto-start
        if (!startMinimized)
        {
            ShowSettingsWindow();
        }

        // 6. Run PowerToys detection asynchronously once at startup (if Snap is ON)
        if (ConfigService.Current.General.EnableShiftDragSnapBeta)
        {
            RunPowerToysCheckAsync(triggeredByUserToggle: false);
        }

        Diagnostics.Info("App", $"Keytile started (elevated={IsElevated}, minimized={startMinimized}, taskbarFilter={MessageWindow.TaskbarCreatedFilterAllowed}).");
    }

    public void ShowSettingsWindow(int? selectTabIndex = null)
    {
        if (_disposed) return;

        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(this);
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Show();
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

    public void NotifyConfigMutated(bool reconcileHotkeys)
    {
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

        // CRITICAL: Exit current process ONLY AFTER Process.Start(runas) succeeded!
        if (result.Launched)
        {
            ShutdownApplication();
        }

        return result;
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

        Dispose();
        Application.Current?.Shutdown(0);
    }

    private void WireEvents()
    {
        HotkeyService.ActionTriggered += OnHotkeyTriggered;
        TrayIcon.OpenSettingsRequested += () => _uiDispatcher.BeginInvoke(() => ShowSettingsWindow());
        TrayIcon.ContextMenuRequested += (x, y) => _uiDispatcher.BeginInvoke(() => ShowTrayPopup(x, y));
        SingleInstance.ShowSettingsSignaled += () => _uiDispatcher.BeginInvoke(() => ShowSettingsWindow());
        MessageWindow.DisplayOrWorkAreaChanged += OnDisplayOrWorkAreaChanged;
        MessageWindow.SessionEnding += () => ConfigService.FlushSync();
        ConfigService.ConfigSaved += () => _uiDispatcher.BeginInvoke(() => ConfigSaved?.Invoke());
    }

    private void OnHotkeyTriggered(HotkeyActionTarget target)
    {
        if (_disposed) return;

        if (target.SplitPresetId.HasValue)
        {
            _ = PlacementDispatcher.DispatchForegroundSplitAsync(target.SplitPresetId.Value);
        }
        else if (!string.IsNullOrEmpty(target.CustomZoneId))
        {
            var zone = ConfigService.Current.CustomZones
                .FirstOrDefault(z => string.Equals(z.Id, target.CustomZoneId, StringComparison.Ordinal));
            if (zone is not null)
            {
                _ = PlacementDispatcher.DispatchForegroundCustomZoneAsync(zone);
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
        var popup = new TrayPopupWindow(
            isElevated: IsElevated,
            isSnapEnabled: ConfigService.Current.General.EnableShiftDragSnapBeta,
            openSettings: () => ShowSettingsWindow(),
            setSnapEnabled: enabled => SetShiftDragSnapEnabled(enabled, fromUserToggle: true),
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
        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        }

        // Release closed visual tree memory and softly trim idle tray working set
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
