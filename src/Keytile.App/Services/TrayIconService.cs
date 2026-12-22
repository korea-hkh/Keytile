using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Keytile.App.Native;

namespace Keytile.App.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray icon (zero System.Windows.Forms dependency).
/// Restores automatically on Explorer restart via TaskbarCreated UIPI allowlist in MessageWindow.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int IdiApplicationResourceId = 32512;

    private readonly MessageWindow _messageWindow;
    private readonly DiagnosticsService? _diagnostics;

    private nint _hIcon;
    private bool _ownsIcon;
    private bool _added;
    private bool _disposed;
    private string _tooltip = "Keytile";

    public event Action? OpenSettingsRequested;
    public event Action<int, int>? ContextMenuRequested;

    public TrayIconService(MessageWindow messageWindow, DiagnosticsService? diagnostics = null)
    {
        _messageWindow = messageWindow;
        _diagnostics = diagnostics;
        _messageWindow.TrayMessageReceived += OnTrayMessage;
        _messageWindow.TaskbarCreated += OnTaskbarCreated;
    }

    public bool Initialize(string tooltip = "Keytile — 키보드 창 분할")
    {
        _tooltip = tooltip;
        EnsureIconLoaded();
        return AddOrModifyIcon(NativeConstants.NIM_ADD);
    }

    public void UpdateTooltip(string tooltip)
    {
        _tooltip = tooltip;
        if (_added)
            AddOrModifyIcon(NativeConstants.NIM_MODIFY);
    }

    private void OnTaskbarCreated()
    {
        _diagnostics?.Info("Tray", "TaskbarCreated received; restoring tray icon.");
        _added = false;
        AddOrModifyIcon(NativeConstants.NIM_ADD);
    }

    private void OnTrayMessage(int trayEvent)
    {
        switch (trayEvent)
        {
            case NativeConstants.WM_LBUTTONDBLCLK:
            case NativeConstants.NIN_SELECT:
            case NativeConstants.NIN_KEYSELECT:
                OpenSettingsRequested?.Invoke();
                break;

            case NativeConstants.WM_RBUTTONUP:
            case NativeConstants.WM_CONTEXTMENU:
                NativeMethods.GetCursorPos(out var pt);
                ContextMenuRequested?.Invoke(pt.X, pt.Y);
                break;
        }
    }

    private bool AddOrModifyIcon(uint message)
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow.Handle,
            uID = TrayIconId,
            uFlags = NativeConstants.NIF_MESSAGE | NativeConstants.NIF_ICON | NativeConstants.NIF_TIP,
            uCallbackMessage = NativeConstants.WM_TRAYICON,
            hIcon = _hIcon,
            szTip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        bool ok = NativeMethods.Shell_NotifyIconW(message, ref nid);
        if (ok && message == NativeConstants.NIM_ADD)
        {
            _added = true;
            nid.uTimeoutOrVersion = NativeConstants.NOTIFYICON_VERSION_4;
            NativeMethods.Shell_NotifyIconW(NativeConstants.NIM_SETVERSION, ref nid);
        }
        else if (!ok)
        {
            _diagnostics?.Warn("Tray", $"Shell_NotifyIconW(msg={message}) failed err={Marshal.GetLastWin32Error()}.");
        }

        return ok;
    }

    private void EnsureIconLoaded()
    {
        if (_hIcon != 0)
            return;

        // 1. Load embedded Win32 ApplicationIcon (#32512) at system small-icon DPI size
        int cx = NativeMethods.GetSystemMetrics(49); // SM_CXSMICON
        int cy = NativeMethods.GetSystemMetrics(50); // SM_CYSMICON
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        nint hInst = NativeMethods.GetModuleHandleW(null);
        if (hInst != 0)
        {
            _hIcon = NativeMethods.LoadImageW(
                hInst,
                new nint(IdiApplicationResourceId),
                NativeConstants.IMAGE_ICON,
                cx,
                cy,
                NativeConstants.LR_DEFAULTCOLOR);

            if (_hIcon != 0)
            {
                _ownsIcon = true;
                return;
            }
        }

        // 2. Fallback: extract PNG frame directly from embedded Keytile.App.Assets.keytile.ico resource
        _hIcon = TryCreateIconFromEmbeddedIco(cx, cy);
        if (_hIcon != 0)
        {
            _ownsIcon = true;
            return;
        }

        // 3. Last-resort default Windows application icon
        _hIcon = NativeMethods.LoadImageW(
            0,
            new nint(IdiApplicationResourceId),
            NativeConstants.IMAGE_ICON,
            cx,
            cy,
            NativeConstants.LR_SHARED);
        _ownsIcon = false;
    }

    private static unsafe nint TryCreateIconFromEmbeddedIco(int desiredCx, int desiredCy)
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("Keytile.App.Assets.keytile.ico");
            if (stream is null)
                return 0;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] data = ms.ToArray();
            if (data.Length < 22)
                return 0;

            ushort count = BitConverter.ToUInt16(data, 4);
            if (count == 0)
                return 0;

            // Pick closest icon directory entry >= desiredCx (or largest)
            int bestOffset = -1;
            int bestSize = 0;
            int bestDiff = int.MaxValue;

            for (int i = 0; i < count; i++)
            {
                int entryPos = 6 + i * 16;
                if (entryPos + 16 > data.Length) break;

                int w = data[entryPos] == 0 ? 256 : data[entryPos];
                int bytesInRes = BitConverter.ToInt32(data, entryPos + 8);
                int imgOffset = BitConverter.ToInt32(data, entryPos + 12);
                if (imgOffset <= 0 || bytesInRes <= 0 || imgOffset + bytesInRes > data.Length)
                    continue;

                int diff = Math.Abs(w - desiredCx);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestOffset = imgOffset;
                    bestSize = bytesInRes;
                }
            }

            if (bestOffset < 0)
                return 0;

            fixed (byte* ptr = &data[bestOffset])
            {
                return NativeMethods.CreateIconFromResourceEx(
                    ptr,
                    (uint)bestSize,
                    fIcon: true,
                    dwVer: 0x00030000,
                    cxDesired: desiredCx,
                    cyDesired: desiredCy,
                    flags: NativeConstants.LR_DEFAULTCOLOR);
            }
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _messageWindow.TrayMessageReceived -= OnTrayMessage;
        _messageWindow.TaskbarCreated -= OnTaskbarCreated;

        if (_added)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _messageWindow.Handle,
                uID = TrayIconId,
                szTip = string.Empty,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };
            NativeMethods.Shell_NotifyIconW(NativeConstants.NIM_DELETE, ref nid);
            _added = false;
        }

        if (_hIcon != 0 && _ownsIcon)
        {
            NativeMethods.DestroyIcon(_hIcon);
            _hIcon = 0;
        }
    }
}
