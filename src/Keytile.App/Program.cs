using Keytile.App.Services;

namespace Keytile.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var diagnostics = new DiagnosticsService();

        // 1. CLI Maintenance Router (MUST execute BEFORE SingleInstanceService mutex acquisition)
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (string.Equals(arg, "--apply-startup-admin", StringComparison.OrdinalIgnoreCase))
                return new StartupService(diagnostics).ExecuteCliApplyStartupAdmin();

            if (string.Equals(arg, "--cleanup-startup-admin", StringComparison.OrdinalIgnoreCase))
                return new StartupService(diagnostics).ExecuteCliCleanupStartupAdmin();

            if (string.Equals(arg, "--cleanup-all-startup", StringComparison.OrdinalIgnoreCase))
                return new StartupService(diagnostics).ExecuteCliCleanupAllStartup();

            if (string.Equals(arg, "--poc-verify", StringComparison.OrdinalIgnoreCase))
            {
                string? outPath = (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ? args[i + 1]
                    : null;
                return PocVerifier.Run(outPath);
            }
        }

        // 2. Parse startup flags (--wait-pid <pid>, --minimized, --show-settings)
        bool startMinimized = false;
        bool forceShowSettings = false;
        int waitPid = 0;

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--minimized", StringComparison.OrdinalIgnoreCase))
            {
                startMinimized = true;
            }
            else if (string.Equals(args[i], "--show-settings", StringComparison.OrdinalIgnoreCase))
            {
                forceShowSettings = true;
            }
            else if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[i + 1], out int parsedPid))
            {
                waitPid = parsedPid;
                i++;
            }
        }

        if (waitPid > 0)
        {
            SingleInstanceService.WaitForPreviousProcessExit(waitPid, timeoutMs: 3000);
        }

        // 3. Single-Instance Acquisition (User-SID ACL Mutex + Event across Standard <-> Elevated)
        using var singleInstance = new SingleInstanceService(diagnostics);
        if (!singleInstance.TryAcquirePrimary())
        {
            singleInstance.SignalExistingInstanceToShowSettings();
            return 0;
        }

        // 4. Start WPF App Host
        bool minimized = startMinimized && !forceShowSettings;
        var app = new App(singleInstance, diagnostics, minimized);
        app.InitializeComponent();
        return app.Run();
    }
}
