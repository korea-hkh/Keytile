using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Keytile.App.Models;
using Keytile.App.Native;
using Microsoft.Win32;

namespace Keytile.App.Services;

public sealed record ProtectedPathStatus(
    bool IsProtected,
    string ExePath,
    string Reason);

public sealed record StartupOperationResult(
    bool Success,
    StartupMode AppliedMode,
    bool WasUserCancelled = false,
    string? ErrorMessage = null);

/// <summary>
/// Manages Windows auto-start across:
/// - None
/// - CurrentUserRegistry (HKCU\Software\Microsoft\Windows\CurrentVersion\Run -> --minimized)
/// - AdminTaskScheduler (Keytile_AutoStart, RunLevel=HighestAvailable, strictly gated to Program Files non-user-writable paths,
///   registered directly from memory via Task Scheduler 2.0 COM API to prevent %TEMP% TOCTOU and console flashes).
/// </summary>
public sealed class StartupService
{
    public const string RegistryRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RegistryValueName = "Keytile";
    public const string ScheduledTaskName = "Keytile_AutoStart";

    private readonly DiagnosticsService? _diagnostics;

    public StartupService(DiagnosticsService? diagnostics = null)
    {
        _diagnostics = diagnostics;
    }

    public static string GetCurrentExecutablePath() =>
        Environment.ProcessPath
        ?? Process.GetCurrentProcess().MainModule?.FileName
        ?? Path.Combine(AppContext.BaseDirectory, "Keytile.exe");

    /// <summary>
    /// Security boundary check: AdminTaskScheduler is permitted ONLY if the executable resides under
    /// Program Files or Program Files (x86) AND its directory does not grant write access to non-admin users.
    /// </summary>
    public static ProtectedPathStatus EvaluateProtectedInstallPath(string? exePath = null)
    {
        string path = exePath ?? GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(path))
            return new ProtectedPathStatus(false, string.Empty, "실행 파일 경로를 확인할 수 없습니다.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            return new ProtectedPathStatus(false, path, "유효하지 않은 실행 파일 경로입니다.");
        }

        string pf = EnsureTrailingSeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string pf86 = EnsureTrailingSeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        bool underProgramFiles =
            (!string.IsNullOrEmpty(pf) && fullPath.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(pf86) && fullPath.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));

        if (!underProgramFiles)
        {
            return new ProtectedPathStatus(
                false,
                fullPath,
                "포터블(비보호) 경로에서는 보안상 관리자 자동 시작을 사용할 수 없습니다. Program Files에 배치한 경우에만 활성화됩니다.");
        }

        // Verify directory ACL does not grant standard users Write/Modify rights
        string? dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return new ProtectedPathStatus(false, fullPath, "설치 디렉터리를 확인할 수 없습니다.");

        if (HasNonAdminWriteAccess(dir))
        {
            return new ProtectedPathStatus(
                false,
                fullPath,
                "설치 폴더에 일반 사용자 쓰기 권한이 허용되어 있어 보안상 관리자 자동 시작이 차단되었습니다.");
        }

        return new ProtectedPathStatus(true, fullPath, "Program Files 보호 경로로 확인되었습니다.");
    }

    private static bool HasNonAdminWriteAccess(string directoryPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            DirectorySecurity acl = dirInfo.GetAccessControl();
            AuthorizationRuleCollection rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));

            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

            const FileSystemRights dangerousWriteRights =
                FileSystemRights.WriteData |
                FileSystemRights.AppendData |
                FileSystemRights.CreateFiles |
                FileSystemRights.CreateDirectories |
                FileSystemRights.Write |
                FileSystemRights.Modify |
                FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership;

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                    continue;

                if (rule.IdentityReference is not SecurityIdentifier sid)
                    continue;

                if (sid == usersSid || sid == authUsersSid || sid == worldSid)
                {
                    if ((rule.FileSystemRights & dangerousWriteRights) != 0)
                        return true;
                }
            }

            return false;
        }
        catch
        {
            // Fail closed if ACL cannot be inspected.
            return true;
        }
    }

    public StartupMode DetectCurrentStartupMode()
    {
        if (IsAdminScheduledTaskRegistered())
            return StartupMode.AdminTaskScheduler;
        if (IsRegistryRunRegistered())
            return StartupMode.CurrentUserRegistry;
        return StartupMode.None;
    }

    public StartupOperationResult ApplyStartupMode(StartupMode desiredMode, string? exePath = null)
    {
        string path = exePath ?? GetCurrentExecutablePath();
        bool isElevated = SingleInstanceService.IsCurrentProcessElevated();

        switch (desiredMode)
        {
            case StartupMode.None:
                RemoveRegistryRun();
                if (IsAdminScheduledTaskRegistered())
                {
                    var cleanup = CleanupAdminTask(isElevated, path);
                    if (!cleanup.Success)
                        return new StartupOperationResult(false, DetectCurrentStartupMode(), cleanup.WasUserCancelled, cleanup.ErrorMessage);
                }
                return new StartupOperationResult(true, StartupMode.None);

            case StartupMode.CurrentUserRegistry:
                if (IsAdminScheduledTaskRegistered())
                {
                    var cleanup = CleanupAdminTask(isElevated, path);
                    if (!cleanup.Success)
                        return new StartupOperationResult(false, DetectCurrentStartupMode(), cleanup.WasUserCancelled, cleanup.ErrorMessage);
                }
                SetRegistryRun(path);
                return new StartupOperationResult(true, StartupMode.CurrentUserRegistry);

            case StartupMode.AdminTaskScheduler:
                var protection = EvaluateProtectedInstallPath(path);
                if (!protection.IsProtected)
                {
                    return new StartupOperationResult(false, DetectCurrentStartupMode(), false, protection.Reason);
                }

                // Clean opposite registration first
                RemoveRegistryRun();

                if (isElevated)
                {
                    bool ok = RegisterAdminScheduledTaskDirect(protection.ExePath, out string? err);
                    return ok
                        ? new StartupOperationResult(true, StartupMode.AdminTaskScheduler)
                        : new StartupOperationResult(false, DetectCurrentStartupMode(), false, err ?? "작업 스케줄러 등록에 실패했습니다.");
                }
                else
                {
                    var helper = RunElevatedStartupHelper(protection.ExePath, "--apply-startup-admin");
                    return helper.Success
                        ? new StartupOperationResult(true, StartupMode.AdminTaskScheduler)
                        : new StartupOperationResult(false, DetectCurrentStartupMode(), helper.WasUserCancelled, helper.ErrorMessage);
                }

            default:
                return new StartupOperationResult(false, DetectCurrentStartupMode(), false, "알 수 없는 자동 시작 모드입니다.");
        }
    }

    /// <summary>
    /// CLI handler: --apply-startup-admin (runs inside elevated helper process, returns 0 on success).
    /// </summary>
    public int ExecuteCliApplyStartupAdmin()
    {
        string exePath = GetCurrentExecutablePath();
        var protection = EvaluateProtectedInstallPath(exePath);
        if (!protection.IsProtected)
        {
            _diagnostics?.Warn("Startup", $"CLI --apply-startup-admin rejected: {protection.Reason}");
            return 2;
        }

        RemoveRegistryRun();
        bool ok = RegisterAdminScheduledTaskDirect(protection.ExePath, out string? err);
        if (!ok)
            _diagnostics?.Error("Startup", $"CLI --apply-startup-admin failed: {err}");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// CLI handler: --cleanup-startup-admin (returns 0 on success).
    /// </summary>
    public int ExecuteCliCleanupStartupAdmin()
    {
        bool ok = DeleteAdminScheduledTaskDirect(out string? err);
        if (!ok)
            _diagnostics?.Error("Startup", $"CLI --cleanup-startup-admin failed: {err}");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// CLI handler: --cleanup-all-startup (clears HKCU Run + Admin scheduled task if present).
    /// </summary>
    public int ExecuteCliCleanupAllStartup()
    {
        RemoveRegistryRun();
        if (!IsAdminScheduledTaskRegistered())
            return 0;

        bool isElevated = SingleInstanceService.IsCurrentProcessElevated();
        var res = CleanupAdminTask(isElevated, GetCurrentExecutablePath());
        return res.Success ? 0 : 1;
    }

    public static bool IsRegistryRunRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryRunKeyPath, writable: false);
            return key?.GetValue(RegistryValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetRegistryRun(string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryRunKeyPath, writable: true);
        key?.SetValue(RegistryValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
    }

    public static void RemoveRegistryRun()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryRunKeyPath, writable: true);
            if (key?.GetValue(RegistryValueName) is not null)
                key.DeleteValue(RegistryValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore if absent.
        }
    }

    public static bool IsAdminScheduledTaskRegistered()
    {
        try
        {
            var comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is null)
                return false;

            dynamic service = Activator.CreateInstance(comType)!;
            service.Connect();
            dynamic rootFolder = service.GetFolder("\\");
            try
            {
                _ = rootFolder.GetTask(ScheduledTaskName);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (unchecked((uint)ex.HResult) == 0x80070002)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static string BuildScheduledTaskXml(string exePath)
    {
        string escapedPath = SecurityElement.Escape(exePath) ?? exePath;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Keytile elevated auto-start task</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedPath}</Command>
                  <Arguments>--minimized</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private bool RegisterAdminScheduledTaskDirect(string exePath, out string? error)
    {
        error = null;
        string xml = BuildScheduledTaskXml(exePath);

        try
        {
            var comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is not null)
            {
                dynamic service = Activator.CreateInstance(comType)!;
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                // 6 = TASK_CREATE_OR_UPDATE, 3 = TASK_LOGON_INTERACTIVE_TOKEN
                rootFolder.RegisterTask(ScheduledTaskName, xml, 6, null, null, 3, null);
                _diagnostics?.Info("Startup", "Registered Keytile_AutoStart via Task Scheduler COM API.");
                return true;
            }
        }
        catch (Exception ex)
        {
            _diagnostics?.Warn("Startup", $"Task Scheduler COM RegisterTask failed: {ex.Message}");
            error = ex.Message;
        }

        // Secure fallback: write XML only inside an Administrators/SYSTEM-only directory before invoking schtasks.exe
        return RegisterViaSchtasksSecureFallback(xml, out error);
    }

    private bool DeleteAdminScheduledTaskDirect(out string? error)
    {
        error = null;
        try
        {
            var comType = Type.GetTypeFromProgID("Schedule.Service");
            if (comType is not null)
            {
                dynamic service = Activator.CreateInstance(comType)!;
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                try
                {
                    rootFolder.DeleteTask(ScheduledTaskName, 0);
                }
                catch (FileNotFoundException)
                {
                    // Already deleted
                }
                catch (System.Runtime.InteropServices.COMException ex) when (unchecked((uint)ex.HResult) == 0x80070002)
                {
                    // Already deleted
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            _diagnostics?.Warn("Startup", $"Task Scheduler COM DeleteTask failed: {ex.Message}");
            error = ex.Message;
        }

        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{ScheduledTaskName}\" /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc is not null && proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool RegisterViaSchtasksSecureFallback(string xml, out string? error)
    {
        error = null;
        string secureDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Keytile",
            $"task-{Guid.NewGuid():N}");

        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            Directory.CreateDirectory(secureDir);
            new DirectoryInfo(secureDir).SetAccessControl(security);

            string xmlPath = Path.Combine(secureDir, "task.xml");
            File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);

            var psi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"{ScheduledTaskName}\" /XML \"{xmlPath}\" /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            if (proc is not null && proc.ExitCode == 0)
                return true;

            error = $"schtasks exited with code {proc?.ExitCode}.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(secureDir))
                    Directory.Delete(secureDir, recursive: true);
            }
            catch
            {
                // Ignore cleanup error.
            }
        }
    }

    private (bool Success, bool WasUserCancelled, string? ErrorMessage) CleanupAdminTask(bool isElevated, string exePath)
    {
        if (isElevated)
        {
            bool ok = DeleteAdminScheduledTaskDirect(out string? err);
            return (ok, false, err);
        }

        return RunElevatedStartupHelper(exePath, "--cleanup-startup-admin");
    }

    private static (bool Success, bool WasUserCancelled, string? ErrorMessage) RunElevatedStartupHelper(
        string exePath,
        string argument)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = argument,
                UseShellExecute = true,
                Verb = "runas"
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, false, "자동 시작 설정 도우미를 실행할 수 없었습니다.");

            proc.WaitForExit(10000);
            return proc.ExitCode == 0
                ? (true, false, null)
                : (false, false, $"자동 시작 설정 도우미가 오류 코드({proc.ExitCode})로 종료되었습니다.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == NativeConstants.ERROR_CANCELLED)
        {
            return (false, true, null);
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string full = Path.GetFullPath(path);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }
}
