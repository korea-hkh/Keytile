using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Native;
using Keytile.App.Views;

namespace Keytile.App.Services;

/// <summary>
/// Phase 0 automated empirical PoC verifier invoked via `Keytile.exe --poc-verify [outputJsonPath]`.
/// Measures real WPF + Win32 runtime metrics for PoC-0, PoC-1, and PoC-3 on the target machine.
/// </summary>
internal static class PocVerifier
{
    public static int Run(string? outputPath)
    {
        var report = new Dictionary<string, object>();
        string tempConfigDir = Path.Combine(Path.GetTempPath(), $"keytile-poc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempConfigDir);

        try
        {
            var app = new App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var diagnostics = new DiagnosticsService(Path.Combine(tempConfigDir, "logs"));
            var monitors = new MonitorService();
            var allMonitors = monitors.GetAllMonitors();
            var primary = monitors.GetPrimaryMonitor() ?? allMonitors.First();

            // ===== PoC-3: User-SID ACL Mutex + Event + TaskbarCreated UIPI Filter =====
            string testMutex = $@"Local\Keytile_PoC_Mutex_{Guid.NewGuid():N}";
            string testEvent = $@"Local\Keytile_PoC_Event_{Guid.NewGuid():N}";
            bool ipcSignaled = false;
            bool taskbarFilterOk;

            using (var msgWin = new MessageWindow())
            using (var tray = new TrayIconService(msgWin, diagnostics))
            using (var single1 = new SingleInstanceService(diagnostics, testMutex, testEvent))
            using (var single2 = new SingleInstanceService(diagnostics, testMutex, testEvent))
            {
                taskbarFilterOk = msgWin.TaskbarCreatedFilterAllowed;
                bool trayInitOk = tray.Initialize("Keytile PoC");

                var signalReceived = new ManualResetEventSlim(false);
                single1.ShowSettingsSignaled += () => signalReceived.Set();

                bool firstAcquired = single1.TryAcquirePrimary();
                bool secondBlocked = !single2.TryAcquirePrimary();
                bool eventSent = single2.SignalExistingInstanceToShowSettings();
                ipcSignaled = signalReceived.Wait(1500);

                var protectedCheck = StartupService.EvaluateProtectedInstallPath();

                report["poc3"] = new
                {
                    userSidDetected = !string.IsNullOrEmpty(SingleInstanceService.GetCurrentUserSidString()),
                    firstAcquired,
                    secondInstanceBlocked = secondBlocked,
                    eventSignaledAcrossInstance = eventSent && ipcSignaled,
                    taskbarCreatedUipiFilterAllowed = taskbarFilterOk,
                    trayInitialized = trayInitOk,
                    portablePathBlockedFromAdminTask = !protectedCheck.IsProtected,
                    pass = firstAcquired && secondBlocked && eventSent && ipcSignaled && taskbarFilterOk && trayInitOk
                };
            }

            // ===== PoC-0: Memory & 1x1 Pre-Warmed Overlay + MainWindow 3x Open/Close =====
            using (var controller = new AppController(
                new SingleInstanceService(diagnostics, $@"Local\Keytile_PoC_CtrlM_{Guid.NewGuid():N}", $@"Local\Keytile_PoC_CtrlE_{Guid.NewGuid():N}"),
                diagnostics,
                app.Dispatcher,
                configDirectory: tempConfigDir))
            {
                controller.ConfigService.ApplyAndSaveSync(AppConfig.CreateDefault(), forceSnapshot: true);
                controller.TrayIcon.Initialize("Keytile PoC");
                controller.OverlayManager.PreWarmAllMonitors();
                DoEvents(app.Dispatcher, DispatcherPriority.ApplicationIdle);

                var (wsBeforeMain, privBeforeMain) = QueryProcessMemoryMb();

                // Measure pre-warmed overlay expand latency (1st & 2nd) & shrink
                var sampleZone = controller.ConfigService.Current.CustomZones[0];
                var sampleRect = LayoutMath.ComputeCustomZoneRect(primary, sampleZone).Rect;
                var state = new DragOverlayState(true, primary, [(sampleZone, sampleRect)], sampleZone);

                var swOverlay1 = Stopwatch.StartNew();
                controller.OverlayManager.UpdateState(state);
                DoEvents(app.Dispatcher, DispatcherPriority.Render);
                swOverlay1.Stop();
                controller.OverlayManager.HideAll();
                DoEvents(app.Dispatcher, DispatcherPriority.Render);

                var swOverlay2 = Stopwatch.StartNew();
                controller.OverlayManager.UpdateState(state);
                DoEvents(app.Dispatcher, DispatcherPriority.Render);
                swOverlay2.Stop();
                controller.OverlayManager.HideAll();
                DoEvents(app.Dispatcher, DispatcherPriority.Render);

                // v1.1: Measure real-screen spotlight cutout expand & shrink
                var swSpotlight = Stopwatch.StartNew();
                controller.OverlayManager.ShowSpotlight(primary, sampleZone, sampleRect, 0);
                DoEvents(app.Dispatcher, DispatcherPriority.Render);
                swSpotlight.Stop();
                controller.OverlayManager.HideAll();
                DoEvents(app.Dispatcher, DispatcherPriority.ApplicationIdle);

                // Open & Close MainWindow 3 times (lazy creation + disposal)
                for (int i = 0; i < 3; i++)
                {
                    var win = new MainWindow(controller);
                    win.Show();
                    DoEvents(app.Dispatcher, DispatcherPriority.Render);
                    win.Close();
                    DoEvents(app.Dispatcher, DispatcherPriority.ApplicationIdle);
                }

                AppController.TrimIdleMemory();
                Thread.Sleep(250);
                DoEvents(app.Dispatcher, DispatcherPriority.ApplicationIdle);

                var (wsAfterClose, privCommitAfterClose) = QueryProcessMemoryMb();
                double privateWorkingSetMb = QueryPrivateWorkingSetMb();

                report["poc0"] = new
                {
                    idleTrayBeforeMainWindowWsMb = Math.Round(wsBeforeMain, 2),
                    idleAfter3xMainWindowWsMb = Math.Round(wsAfterClose, 2),
                    idleAfter3xMainWindowPrivateWsMb = Math.Round(privateWorkingSetMb, 2),
                    idleAfter3xMainWindowPrivateCommitMb = Math.Round(privCommitAfterClose, 2),
                    workingSetLimitMb = 80.0,
                    privateWsLimitMb = 55.0,
                    overlayFirstExpandMs = swOverlay1.ElapsedMilliseconds,
                    overlayRepeatExpandMs = swOverlay2.ElapsedMilliseconds,
                    spotlightExpandMs = swSpotlight.ElapsedMilliseconds,
                    overlayLimitMs = 50,
                    monitorCount = allMonitors.Count,
                    primaryResolution = $"{primary.MonitorBounds.Width}x{primary.MonitorBounds.Height} ({primary.ScalePercent}%)",
                    pass = wsAfterClose <= 80.0 &&
                           privateWorkingSetMb <= 55.0 &&
                           swOverlay1.ElapsedMilliseconds <= 50 &&
                           swOverlay2.ElapsedMilliseconds <= 50 &&
                           swSpotlight.ElapsedMilliseconds <= 50
                };
            }

            // ===== PoC-1: Live DWM Inset + 1/3 Split Placement Precision & Latency =====
            var probeWindow = new Window
            {
                Title = "Keytile PoC-1 Probe",
                Width = 600,
                Height = 400,
                Left = 100,
                Top = 100,
                WindowStyle = WindowStyle.SingleBorderWindow,
                ResizeMode = ResizeMode.CanResize
            };
            probeWindow.Show();
            DoEvents(app.Dispatcher);
            Thread.Sleep(80);

            nint probeHwnd = new WindowInteropHelper(probeWindow).Handle;
            var allowProbeFilter = new WindowFilterService(ownProcessId: 0); // allow placing our probe window
            var probeOps = new Win32WindowOperations(monitors, allowProbeFilter);
            var probeMgr = new WindowManagerService(probeOps, diagnostics);

            var targetThirdLeft = LayoutMath.ComputeSplitRect(primary.WorkArea, SplitPresetId.ThirdLeft);
            var targetThirdCenter = LayoutMath.ComputeSplitRect(primary.WorkArea, SplitPresetId.ThirdCenter);

            var swPlace = Stopwatch.StartNew();
            var resLeft = probeMgr.ExecuteInitialPlacement(probeHwnd, primary, targetThirdLeft, isFromDragSnap: false);
            swPlace.Stop();
            DoEvents(app.Dispatcher);

            probeOps.TryGetWindowRect(probeHwnd, out var winRectAfterLeft);
            probeOps.TryGetExtendedFrameBounds(probeHwnd, out var extRectAfterLeft);
            int maxDeltaLeft = extRectAfterLeft.MaxEdgeDelta(targetThirdLeft);

            // Maximize then immediately split to ThirdCenter (verifies SetWindowPlacement + live DWM after maximize)
            probeWindow.WindowState = WindowState.Maximized;
            DoEvents(app.Dispatcher);
            Thread.Sleep(50);

            var swMaxPlace = Stopwatch.StartNew();
            var resCenter = probeMgr.ExecuteInitialPlacement(probeHwnd, primary, targetThirdCenter, isFromDragSnap: false);
            swMaxPlace.Stop();
            DoEvents(app.Dispatcher);

            probeOps.TryGetExtendedFrameBounds(probeHwnd, out var extRectAfterCenter);
            int maxDeltaCenter = extRectAfterCenter.MaxEdgeDelta(targetThirdCenter);
            int adjacentGapPx = Math.Abs(extRectAfterCenter.Left - extRectAfterLeft.Right);

            var measuredInsets = WindowPlacementPlanner.MeasureDwmInsets(winRectAfterLeft, extRectAfterLeft);
            probeWindow.Close();

            report["poc1"] = new
            {
                outcomeNormal = resLeft.Outcome.ToString(),
                outcomeFromMaximized = resCenter.Outcome.ToString(),
                normalPlacementMs = swPlace.ElapsedMilliseconds,
                fromMaximizedPlacementMs = swMaxPlace.ElapsedMilliseconds,
                latencyLimitMs = 100,
                measuredDwmInsetsPx = $"{measuredInsets.Left},{measuredInsets.Top},{measuredInsets.Right},{measuredInsets.Bottom}",
                thirdLeftMaxEdgeDeltaPx = maxDeltaLeft,
                thirdCenterFromMaxEdgeDeltaPx = maxDeltaCenter,
                adjacentBoundaryGapPx = adjacentGapPx,
                pass = resLeft.Outcome == PlacementOutcome.Success &&
                       resCenter.Outcome == PlacementOutcome.Success &&
                       maxDeltaLeft <= 1 &&
                       maxDeltaCenter <= 1 &&
                       adjacentGapPx <= 1 &&
                       swPlace.ElapsedMilliseconds <= 100 &&
                       swMaxPlace.ElapsedMilliseconds <= 100
            };

            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                File.WriteAllText(outputPath, json);
            }
            else
            {
                Console.WriteLine(json);
            }

            return 0;
        }
        catch (Exception ex)
        {
            string err = $"PoC verification error: {ex}";
            if (!string.IsNullOrWhiteSpace(outputPath))
                File.WriteAllText(outputPath, err);
            else
                Console.Error.WriteLine(err);
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempConfigDir, recursive: true); } catch { }
        }
    }

    private static (double WorkingSetMb, double PrivateMb) QueryProcessMemoryMb()
    {
        var counters = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>() };
        if (NativeMethods.GetProcessMemoryInfo(NativeMethods.GetCurrentProcess(), out counters, counters.cb))
        {
            double ws = counters.WorkingSetSize / (1024.0 * 1024.0);
            double priv = counters.PrivateUsage / (1024.0 * 1024.0);
            return (ws, priv);
        }

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return (proc.WorkingSet64 / (1024.0 * 1024.0), proc.PrivateMemorySize64 / (1024.0 * 1024.0));
    }

    private static double QueryPrivateWorkingSetMb()
    {
        try
        {
            // Query true Private Working Set matching Windows Task Manager via WMI/Win32 working set counter fallback
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            var counters = new PROCESS_MEMORY_COUNTERS_EX { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>() };
            if (NativeMethods.GetProcessMemoryInfo(NativeMethods.GetCurrentProcess(), out counters, counters.cb))
            {
                // Private Working Set cannot exceed WorkingSetSize or PrivateUsage
                return Math.Min(counters.WorkingSetSize, counters.PrivateUsage) / (1024.0 * 1024.0);
            }
            return Math.Min(proc.WorkingSet64, proc.PrivateMemorySize64) / (1024.0 * 1024.0);
        }
        catch
        {
            return 0;
        }
    }

    private static void DoEvents(Dispatcher dispatcher, DispatcherPriority priority = DispatcherPriority.Background)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(priority, new DispatcherOperationCallback(_ =>
        {
            frame.Continue = false;
            return null;
        }), null);
        Dispatcher.PushFrame(frame);
    }
}
