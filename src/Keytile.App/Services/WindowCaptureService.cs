using System.Diagnostics;
using System.Runtime.InteropServices;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public sealed record CapturedWindowInfo(
    nint Hwnd,
    string ProcessName,
    string Title,
    PixelRect VisibleBounds,
    MonitorSnapshot Monitor)
{
    public string MenuLabel
    {
        get
        {
            string shortTitle = Title.Length > 34 ? Title[..34] + "…" : Title;
            string header = string.IsNullOrWhiteSpace(shortTitle)
                ? ProcessName
                : (string.Equals(ProcessName, shortTitle, StringComparison.OrdinalIgnoreCase)
                    ? shortTitle
                    : $"{ProcessName} — {shortTitle}");
            return $"{header}  ({VisibleBounds.Width}×{VisibleBounds.Height})";
        }
    }
}

/// <summary>
/// Enumerates visible, non-minimized manageable external windows in Win32 Z-order
/// (most-recently-active external window first) and converts a selected window's visible
/// DWM bounds into a CustomZone. Never logs window titles to disk.
/// </summary>
public sealed class WindowCaptureService
{
    private readonly IMonitorService _monitors;
    private readonly IWindowFilterService _filter;

    public WindowCaptureService(IMonitorService monitors, IWindowFilterService filter)
    {
        _monitors = monitors;
        _filter = filter;
    }

    public IReadOnlyList<CapturedWindowInfo> GetCapturableWindows(int maxCount = 14)
    {
        var allMonitors = _monitors.GetAllMonitors();
        var results = new List<CapturedWindowInfo>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (results.Count >= maxCount)
                return false;

            if (NativeMethods.IsIconic(hwnd))
                return true;

            if (!_filter.IsManageableWindow(hwnd))
                return true;

            if (!TryGetVisibleBounds(hwnd, out var bounds) || bounds.Width < 80 || bounds.Height < 80)
                return true;

            var mon = _monitors.FromWindow(hwnd);
            if (mon is null)
                return true;

            // Match consistent Index from allMonitors
            var matchedMon = allMonitors.FirstOrDefault(m => m.Handle == mon.Handle) ?? mon;

            string title = ReadWindowTitle(hwnd);
            string procName = ReadProcessName(hwnd);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(procName))
                return true;

            results.Add(new CapturedWindowInfo(hwnd, procName, title, bounds, matchedMon));
            return true;
        }, 0);

        return results;
    }

    public static CustomZone CreateZoneFromWindow(
        CapturedWindowInfo info,
        ZoneUnit unit,
        int order)
    {
        var coords = LayoutMath.PixelRectToZoneCoordinates(info.VisibleBounds, info.Monitor, unit);
        string rawName = string.IsNullOrWhiteSpace(info.ProcessName)
            ? "캡처한 영역"
            : $"{info.ProcessName} 영역";
        if (rawName.Length > 36)
            rawName = rawName[..36];

        return new CustomZone
        {
            Id = $"zone-{Guid.NewGuid():N}"[..17],
            Name = rawName,
            Order = order,
            Unit = unit,
            X = coords.X,
            Y = coords.Y,
            Width = coords.Width,
            Height = coords.Height,
            EnableDragSnap = true,
            AccentColor = CustomZone.DefaultAccentColor,
            Hotkey = null
        };
    }

    private static bool TryGetVisibleBounds(nint hwnd, out PixelRect rect)
    {
        int hr = NativeMethods.DwmGetWindowAttribute(
            hwnd,
            NativeConstants.DWMWA_EXTENDED_FRAME_BOUNDS,
            out RECT ext,
            Marshal.SizeOf<RECT>());
        if (hr == 0)
        {
            rect = ext.ToPixelRect();
            if (!rect.IsEmpty)
                return true;
        }

        if (NativeMethods.GetWindowRect(hwnd, out RECT win))
        {
            rect = win.ToPixelRect();
            return !rect.IsEmpty;
        }

        rect = PixelRect.Empty;
        return false;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        int len = NativeMethods.GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var buf = new char[Math.Min(len + 1, 256)];
        int read = NativeMethods.GetWindowTextW(hwnd, buf, buf.Length);
        return read > 0 ? new string(buf, 0, read).Trim() : string.Empty;
    }

    private static string ReadProcessName(nint hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return string.Empty;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
