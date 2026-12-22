using System.Diagnostics;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public interface IWindowFilterService
{
    bool IsManageableWindow(nint hwnd);
    bool IsManageableWindowIgnoringExclusions(nint hwnd) => IsManageableWindow(hwnd);
    bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor);
}

/// <summary>
/// Filters target windows (UWP/WinUI 3 aware, cloaked/shell exclusion)
/// and detects fullscreen scoped strictly to the target window & monitor.
/// </summary>
public sealed class WindowFilterService : IWindowFilterService
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Xaml_WindowedPopupClass",
        "MultitaskingViewFrame",
        "TaskListThumbnailWnd",
        "ForegroundStaging",
        "IME",
        "MSCTFIME UI"
    };

    private readonly uint _ownProcessId;
    private readonly Func<IReadOnlyCollection<string>>? _excludedProcessesProvider;
    private readonly Func<nint>? _allowedOwnWindowProvider;

    public WindowFilterService(
        uint? ownProcessId = null,
        Func<IReadOnlyCollection<string>>? excludedProcessesProvider = null,
        Func<nint>? allowedOwnWindowProvider = null)
    {
        _ownProcessId = ownProcessId ?? (uint)Environment.ProcessId;
        _excludedProcessesProvider = excludedProcessesProvider;
        _allowedOwnWindowProvider = allowedOwnWindowProvider;
    }

    public bool IsManageableWindow(nint hwnd) => IsManageableWindowCore(hwnd, applyExclusions: true);

    public bool IsManageableWindowIgnoringExclusions(nint hwnd) => IsManageableWindowCore(hwnd, applyExclusions: false);

    private bool IsManageableWindowCore(nint hwnd, bool applyExclusions)
    {
        if (hwnd == 0)
            return false;

        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            return false;

        if (NativeMethods.GetAncestor(hwnd, NativeConstants.GA_ROOT) != hwnd)
            return false;

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return false;

        if (pid == _ownProcessId)
        {
            // Allow tiling Keytile's own MainWindow (while strictly blocking overlays, tray popup, OSD, MessageWindow)
            nint allowedOwn = _allowedOwnWindowProvider?.Invoke() ?? 0;
            if (allowedOwn == 0 || hwnd != allowedOwn)
                return false;
        }
        else if (applyExclusions && _excludedProcessesProvider is not null && IsProcessExcluded(pid))
        {
            return false;
        }

        string className = GetClassName(hwnd);
        if (string.IsNullOrEmpty(className) || ExcludedClasses.Contains(className))
            return false;

        // Exclude UWP/virtual-desktop cloaked windows
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeConstants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
            cloaked != 0)
        {
            return false;
        }

        uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(hwnd, NativeConstants.GWL_STYLE));
        uint exStyle = unchecked((uint)NativeMethods.GetWindowLongPtr(hwnd, NativeConstants.GWL_EXSTYLE));

        if ((style & NativeConstants.WS_CHILD) != 0)
            return false;

        bool isToolWindow = (exStyle & NativeConstants.WS_EX_TOOLWINDOW) != 0;
        bool hasThickFrame = (style & NativeConstants.WS_THICKFRAME) != 0;
        bool hasMaximizeBox = (style & NativeConstants.WS_MAXIMIZEBOX) != 0;

        // Tool windows without resize border (popups, floating tooltips) are excluded
        if (isToolWindow && !hasThickFrame)
            return false;

        // Allow standard resizable windows, UWP ApplicationFrameWindow, or WinUI 3 top-level windows with maximize box
        if (hasThickFrame || hasMaximizeBox || string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal))
            return true;

        return false;
    }

    /// <summary>
    /// Scoped fullscreen check: only treats the target window itself as fullscreen
    /// so a fullscreen game on a secondary monitor never blocks hotkeys on the primary monitor.
    /// </summary>
    public bool IsWindowFullscreen(nint hwnd, MonitorSnapshot monitor)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var winRect))
            return false;

        var bounds = winRect.ToPixelRect();
        var monBounds = monitor.MonitorBounds;

        bool coversFullMonitor =
            bounds.Left <= monBounds.Left &&
            bounds.Top <= monBounds.Top &&
            bounds.Right >= monBounds.Right &&
            bounds.Bottom >= monBounds.Bottom;

        if (!coversFullMonitor)
            return false;

        uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(hwnd, NativeConstants.GWL_STYLE));
        bool borderless = (style & (NativeConstants.WS_CAPTION | NativeConstants.WS_THICKFRAME)) == 0;
        if (borderless)
            return true;

        // Exclusive D3D fullscreen only when this window is the foreground window covering this monitor
        if (NativeMethods.GetForegroundWindow() == hwnd &&
            NativeMethods.SHQueryUserNotificationState(out var quns) == 0 &&
            quns == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            return true;
        }

        return false;
    }

    private bool IsProcessExcluded(uint pid)
    {
        var excluded = _excludedProcessesProvider?.Invoke();
        if (excluded is null || excluded.Count == 0)
            return false;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string name = ConfigValidator.NormalizeProcessName(proc.ProcessName);
            return excluded.Any(e => string.Equals(ConfigValidator.NormalizeProcessName(e), name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static string GetClassName(nint hwnd)
    {
        var buffer = new char[256];
        int len = NativeMethods.GetClassNameW(hwnd, buffer, buffer.Length);
        return len > 0 ? new string(buffer, 0, len) : string.Empty;
    }
}
