using System.Runtime.InteropServices;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public interface IMonitorService
{
    IReadOnlyList<MonitorSnapshot> GetAllMonitors();
    MonitorSnapshot? GetPrimaryMonitor();
    MonitorSnapshot? FromWindow(nint hwnd);
    MonitorSnapshot? FromPoint(int x, int y);
}

/// <summary>
/// Real-time Win32 monitor query service (no stale WorkArea cache; < 0.1ms per query).
/// </summary>
public sealed class MonitorService : IMonitorService
{
    public IReadOnlyList<MonitorSnapshot> GetAllMonitors()
    {
        var raw = new List<(nint Handle, MONITORINFOEXW Info, uint DpiX, uint DpiY)>();

        NativeMethods.EnumDisplayMonitors(
            0,
            0,
            (nint hMon, nint _, ref RECT _, nint _) =>
            {
                if (TryQueryMonitorInfo(hMon, out var info, out uint dpiX, out uint dpiY))
                    raw.Add((hMon, info, dpiX, dpiY));
                return true;
            },
            0);

        // Stable ordering: primary monitor first, then left-to-right, top-to-bottom.
        raw.Sort((a, b) =>
        {
            bool aPrimary = (a.Info.dwFlags & NativeConstants.MONITORINFOF_PRIMARY) != 0;
            bool bPrimary = (b.Info.dwFlags & NativeConstants.MONITORINFOF_PRIMARY) != 0;
            if (aPrimary != bPrimary) return aPrimary ? -1 : 1;
            int leftCmp = a.Info.rcMonitor.Left.CompareTo(b.Info.rcMonitor.Left);
            if (leftCmp != 0) return leftCmp;
            return a.Info.rcMonitor.Top.CompareTo(b.Info.rcMonitor.Top);
        });

        var result = new List<MonitorSnapshot>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var (handle, info, dpiX, dpiY) = raw[i];
            result.Add(new MonitorSnapshot(
                Handle: handle,
                DeviceName: info.szDevice ?? $"DISPLAY{i + 1}",
                Index: i,
                MonitorBounds: info.rcMonitor.ToPixelRect(),
                WorkArea: info.rcWork.ToPixelRect(),
                DpiX: dpiX,
                DpiY: dpiY,
                IsPrimary: (info.dwFlags & NativeConstants.MONITORINFOF_PRIMARY) != 0));
        }

        return result;
    }

    public MonitorSnapshot? GetPrimaryMonitor()
    {
        var all = GetAllMonitors();
        return all.FirstOrDefault(m => m.IsPrimary) ?? all.FirstOrDefault();
    }

    public MonitorSnapshot? FromWindow(nint hwnd)
    {
        if (hwnd == 0) return GetPrimaryMonitor();
        nint hMon = NativeMethods.MonitorFromWindow(hwnd, NativeConstants.MONITOR_DEFAULTTONEAREST);
        return BuildSnapshotForHandle(hMon);
    }

    public MonitorSnapshot? FromPoint(int x, int y)
    {
        nint hMon = NativeMethods.MonitorFromPoint(
            new POINT { X = x, Y = y },
            NativeConstants.MONITOR_DEFAULTTONEAREST);
        return BuildSnapshotForHandle(hMon);
    }

    private MonitorSnapshot? BuildSnapshotForHandle(nint hMon)
    {
        if (hMon == 0)
            return GetPrimaryMonitor();

        if (!TryQueryMonitorInfo(hMon, out var info, out uint dpiX, out uint dpiY))
            return GetPrimaryMonitor();

        bool isPrimary = (info.dwFlags & NativeConstants.MONITORINFOF_PRIMARY) != 0;
        return new MonitorSnapshot(
            Handle: hMon,
            DeviceName: info.szDevice ?? "DISPLAY",
            Index: isPrimary ? 0 : 1,
            MonitorBounds: info.rcMonitor.ToPixelRect(),
            WorkArea: info.rcWork.ToPixelRect(),
            DpiX: dpiX,
            DpiY: dpiY,
            IsPrimary: isPrimary);
    }

    private static bool TryQueryMonitorInfo(
        nint hMonitor,
        out MONITORINFOEXW info,
        out uint dpiX,
        out uint dpiY)
    {
        info = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        dpiX = 96;
        dpiY = 96;

        if (!NativeMethods.GetMonitorInfoW(hMonitor, ref info))
            return false;

        try
        {
            if (NativeMethods.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint x, out uint y) == 0 &&
                x >= 48 && y >= 48)
            {
                dpiX = x;
                dpiY = y;
            }
        }
        catch
        {
            dpiX = 96;
            dpiY = 96;
        }

        return true;
    }
}
