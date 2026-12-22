using System.Runtime.InteropServices;
using System.Windows.Interop;
using Keytile.App.Native;

namespace Keytile.App.Services;

/// <summary>
/// Hidden top-level Win32 message window (WS_POPUP, WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE).
/// Explicitly allows WM_TASKBARCREATED through UIPI so elevated instances restore tray icons after Explorer restart.
/// </summary>
public sealed class MessageWindow : IDisposable
{
    private readonly HwndSource _hwndSource;
    private readonly uint _wmTaskbarCreated;
    private bool _disposed;

    public nint Handle => _hwndSource.Handle;
    public bool TaskbarCreatedFilterAllowed { get; }

    public event Action<int>? HotkeyPressed;
    public event Action<int>? TrayMessageReceived;
    public event Action? TaskbarCreated;
    public event Action? DisplayOrWorkAreaChanged;
    public event Action? SystemThemeChanged;
    public event Action? SessionEnding;

    public MessageWindow()
    {
        var parameters = new HwndSourceParameters("Keytile_MessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = unchecked((int)NativeConstants.WS_POPUP),
            ExtendedWindowStyle = unchecked((int)(NativeConstants.WS_EX_TOOLWINDOW | NativeConstants.WS_EX_NOACTIVATE))
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _wmTaskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        if (_wmTaskbarCreated != 0)
        {
            var filter = new CHANGEFILTERSTRUCT { cbSize = (uint)Marshal.SizeOf<CHANGEFILTERSTRUCT>() };
            TaskbarCreatedFilterAllowed = NativeMethods.ChangeWindowMessageFilterEx(
                _hwndSource.Handle,
                _wmTaskbarCreated,
                NativeConstants.MSGFLT_ALLOW,
                ref filter);
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeConstants.WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(wParam.ToInt32());
            handled = true;
            return 0;
        }

        if (msg == NativeConstants.WM_TRAYICON)
        {
            int trayEvent = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            TrayMessageReceived?.Invoke(trayEvent);
            handled = true;
            return 0;
        }

        if (_wmTaskbarCreated != 0 && unchecked((uint)msg) == _wmTaskbarCreated)
        {
            TaskbarCreated?.Invoke();
            handled = true;
            return 0;
        }

        if (msg == NativeConstants.WM_DISPLAYCHANGE ||
            msg == NativeConstants.WM_DPICHANGED ||
            (msg == NativeConstants.WM_SETTINGCHANGE && wParam.ToInt32() == NativeConstants.SPI_SETWORKAREA))
        {
            DisplayOrWorkAreaChanged?.Invoke();
        }
        else if (msg == NativeConstants.WM_SETTINGCHANGE && lParam != 0)
        {
            string? area = Marshal.PtrToStringUni(lParam);
            if (string.Equals(area, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                SystemThemeChanged?.Invoke();
        }
        else if (msg == NativeConstants.WM_QUERYENDSESSION || msg == NativeConstants.WM_ENDSESSION)
        {
            SessionEnding?.Invoke();
        }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
