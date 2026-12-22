using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Keytile.App.Native;

namespace Keytile.App.Services;

/// <summary>
/// Manages single-instance coordination and Split-Token (Standard <-> Elevated) IPC
/// using symmetric Current-User-SID SDDL ACLs on BOTH Mutex and ShowSettings Event.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    public const string DefaultMutexName = @"Local\Keytile_SingleInstance_Mutex_v1";
    public const string DefaultShowEventName = @"Local\Keytile_ShowSettings_Event_v1";

    private readonly string _mutexName;
    private readonly string _showEventName;
    private readonly DiagnosticsService? _diagnostics;

    private nint _hMutex;
    private nint _hShowEvent;
    private nint _hShutdownEvent;
    private Thread? _listenerThread;
    private bool _ownsMutex;
    private bool _disposed;

    public bool IsPrimaryInstance => _ownsMutex;
    public event Action? ShowSettingsSignaled;

    public SingleInstanceService(
        DiagnosticsService? diagnostics = null,
        string mutexName = DefaultMutexName,
        string showEventName = DefaultShowEventName)
    {
        _diagnostics = diagnostics;
        _mutexName = mutexName;
        _showEventName = showEventName;
    }

    /// <summary>
    /// Checks whether the current process token is elevated (Administrator).
    /// </summary>
    public static bool IsCurrentProcessElevated()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeConstants.TOKEN_QUERY, out nint hToken))
            return false;

        try
        {
            int size = Marshal.SizeOf<TOKEN_ELEVATION>();
            nint buf = Marshal.AllocHGlobal(size);
            try
            {
                if (NativeMethods.GetTokenInformation(hToken, NativeConstants.TokenElevation, buf, (uint)size, out _))
                {
                    var elev = Marshal.PtrToStructure<TOKEN_ELEVATION>(buf);
                    return elev.TokenIsElevated != 0;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }

        return false;
    }

    /// <summary>
    /// Retrieves the current user's SID string (e.g., S-1-5-21-...) from the process token.
    /// Shared across standard and elevated tokens for the same Split-Token account.
    /// </summary>
    public static string? GetCurrentUserSidString()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeConstants.TOKEN_QUERY, out nint hToken))
            return null;

        try
        {
            NativeMethods.GetTokenInformation(hToken, NativeConstants.TokenUser, 0, 0, out uint required);
            if (required == 0)
                return null;

            nint buf = Marshal.AllocHGlobal((int)required);
            try
            {
                if (!NativeMethods.GetTokenInformation(hToken, NativeConstants.TokenUser, buf, required, out _))
                    return null;

                var tokenUser = Marshal.PtrToStructure<TOKEN_USER>(buf);
                if (!NativeMethods.ConvertSidToStringSidW(tokenUser.User.Sid, out nint pStrSid) || pStrSid == 0)
                    return null;

                try
                {
                    return Marshal.PtrToStringUni(pStrSid);
                }
                finally
                {
                    NativeMethods.LocalFree(pStrSid);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }
    }

    /// <summary>
    /// Builds a symmetric User-SID SDDL granting full access to Current User SID, SYSTEM, and Administrators.
    /// Enables bidirectional IPC between elevated and standard instances under the same Split-Token user.
    /// </summary>
    public static string BuildUserSidSddl()
    {
        string? userSid = GetCurrentUserSidString();
        return string.IsNullOrEmpty(userSid)
            ? "D:(A;;GA;;;AU)(A;;GA;;;SY)(A;;GA;;;BA)"
            : $"D:(A;;GA;;;{userSid})(A;;GA;;;SY)(A;;GA;;;BA)";
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for a previous instance PID to exit (used with --wait-pid).
    /// </summary>
    public static void WaitForPreviousProcessExit(int pid, int timeoutMs = 3000)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return;

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                proc.WaitForExit(timeoutMs);
        }
        catch
        {
            // Process already exited or inaccessible.
        }
    }

    /// <summary>
    /// Attempts to become the primary instance.
    /// Returns true if this process now owns the Mutex; false if another instance already owns it.
    /// </summary>
    public bool TryAcquirePrimary()
    {
        string sddl = BuildUserSidSddl();
        nint pSd = 0;

        try
        {
            if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl, NativeConstants.SDDL_REVISION_1, out pSd, out _))
            {
                pSd = 0;
            }

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = pSd,
                bInheritHandle = false
            };

            _hMutex = NativeMethods.CreateMutexW(ref sa, bInitialOwner: true, _mutexName);
            int mutexErr = Marshal.GetLastWin32Error();

            if (_hMutex == 0)
            {
                _diagnostics?.Warn("SingleInstance", $"CreateMutexW failed err={mutexErr}.");
                return false;
            }

            if (mutexErr == NativeConstants.ERROR_ALREADY_EXISTS)
            {
                // Another instance holds the mutex
                NativeMethods.CloseHandle(_hMutex);
                _hMutex = 0;
                _ownsMutex = false;
                return false;
            }

            _ownsMutex = true;

            // Create symmetrically ACL'd ShowSettings Event
            _hShowEvent = NativeMethods.CreateEventW(ref sa, bManualReset: false, bInitialState: false, _showEventName);
            if (_hShowEvent == 0)
            {
                _diagnostics?.Warn("SingleInstance", $"CreateEventW(ShowSettings) failed err={Marshal.GetLastWin32Error()}.");
            }

            // Local unnamed shutdown event to wake the MTA listener thread cleanly on dispose
            var localSa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = 0,
                bInheritHandle = false
            };
            _hShutdownEvent = NativeMethods.CreateEventW(ref localSa, bManualReset: true, bInitialState: false, null);

            StartListenerThread();
            return true;
        }
        finally
        {
            if (pSd != 0)
                NativeMethods.LocalFree(pSd);
        }
    }

    /// <summary>
    /// Signals the existing primary instance to bring its settings window to the foreground.
    /// Works across Standard <-> Elevated instances of the same user account.
    /// </summary>
    public bool SignalExistingInstanceToShowSettings()
    {
        nint hEvent = NativeMethods.OpenEventW(
            NativeConstants.EVENT_MODIFY_STATE | NativeConstants.SYNCHRONIZE,
            bInheritHandle: false,
            _showEventName);

        if (hEvent == 0)
        {
            _diagnostics?.Warn("SingleInstance", $"OpenEventW failed err={Marshal.GetLastWin32Error()}.");
            return false;
        }

        try
        {
            return NativeMethods.SetEvent(hEvent);
        }
        finally
        {
            NativeMethods.CloseHandle(hEvent);
        }
    }

    /// <summary>
    /// Safely launches an elevated copy of Keytile passing --wait-pid &lt;pid&gt; --show-settings.
    /// Returns (Launched: true) ONLY if Process.Start(runas) succeeded; returns (Launched: false, WasUserCancelled: true)
    /// when the user cancels UAC (ERROR_CANCELLED = 1223), leaving the current process alive.
    /// </summary>
    public static (bool Launched, bool WasUserCancelled, string? ErrorMessage) TryLaunchElevatedRestart(string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--wait-pid {Environment.ProcessId} --show-settings",
                UseShellExecute = true,
                Verb = "runas"
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, false, "관리자 모드 프로세스를 시작할 수 없었습니다.");

            return (true, false, null);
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

    private void StartListenerThread()
    {
        if (_hShowEvent == 0 || _hShutdownEvent == 0)
            return;

        _listenerThread = new Thread(ListenLoop)
        {
            Name = "Keytile_SingleInstance_IPC",
            IsBackground = true
        };
        _listenerThread.Start();
    }

    private void ListenLoop()
    {
        var handles = new[] { _hShowEvent, _hShutdownEvent };
        while (!_disposed)
        {
            uint waitResult = NativeMethods.WaitForMultipleObjects(2, handles, bWaitAll: false, NativeConstants.INFINITE);
            if (waitResult == NativeConstants.WAIT_OBJECT_0)
            {
                try
                {
                    ShowSettingsSignaled?.Invoke();
                }
                catch (Exception ex)
                {
                    _diagnostics?.Error("SingleInstance", "Error handling ShowSettings IPC signal.", ex);
                }
            }
            else
            {
                // Shutdown event or wait failure
                break;
            }
        }
    }

    /// <summary>
    /// Temporarily releases the single-instance mutex right before launching an in-place updater/installer
    /// so Inno Setup's AppMutex check does not block the upgrade.
    /// </summary>
    public void ReleaseMutexForHandoff()
    {
        if (_hMutex != 0)
        {
            if (_ownsMutex)
            {
                NativeMethods.ReleaseMutex(_hMutex);
                _ownsMutex = false;
            }
            NativeMethods.CloseHandle(_hMutex);
            _hMutex = 0;
        }
    }

    /// <summary>
    /// Re-acquires the single-instance mutex if an installer/updater handoff was cancelled (e.g. UAC cancelled).
    /// </summary>
    public bool TryReacquireMutexAfterCancelledHandoff()
    {
        if (_disposed || _hMutex != 0)
            return true;

        string sddl = BuildUserSidSddl();
        nint sd = 0;
        try
        {
            if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl, NativeConstants.SDDL_REVISION_1, out sd, out _))
            {
                sd = 0;
            }

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false
            };

            _hMutex = NativeMethods.CreateMutexW(ref sa, bInitialOwner: true, _mutexName);
            if (_hMutex == 0)
                return false;

            int err = Marshal.GetLastWin32Error();
            if (err == NativeConstants.ERROR_ALREADY_EXISTS)
            {
                NativeMethods.CloseHandle(_hMutex);
                _hMutex = 0;
                _ownsMutex = false;
                return false;
            }

            _ownsMutex = true;
            return true;
        }
        finally
        {
            if (sd != 0)
                NativeMethods.LocalFree(sd);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hShutdownEvent != 0)
            NativeMethods.SetEvent(_hShutdownEvent);

        try
        {
            _listenerThread?.Join(500);
        }
        catch
        {
            // Ignore join interruption.
        }

        if (_hShowEvent != 0)
        {
            NativeMethods.CloseHandle(_hShowEvent);
            _hShowEvent = 0;
        }

        if (_hShutdownEvent != 0)
        {
            NativeMethods.CloseHandle(_hShutdownEvent);
            _hShutdownEvent = 0;
        }

        if (_hMutex != 0)
        {
            if (_ownsMutex)
            {
                NativeMethods.ReleaseMutex(_hMutex);
                _ownsMutex = false;
            }
            NativeMethods.CloseHandle(_hMutex);
            _hMutex = 0;
        }
    }
}
