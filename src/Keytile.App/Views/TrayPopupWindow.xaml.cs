using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Keytile.App.Models;

namespace Keytile.App.Views;

public partial class TrayPopupWindow : Window
{
    private readonly Action _openSettings;
    private readonly Action<bool> _setSnapEnabled;
    private readonly Action _exitApp;
    private bool _closing;

    public TrayPopupWindow(
        bool isElevated,
        bool isSnapEnabled,
        Action openSettings,
        Action<bool> setSnapEnabled,
        Action exitApp)
    {
        InitializeComponent();

        _openSettings = openSettings;
        _setSnapEnabled = setSnapEnabled;
        _exitApp = exitApp;

        ModeBadgeText.Text = isElevated ? "관리자 모드" : "일반 모드";
        if (isElevated)
        {
            ModeBadge.Background = (Brush)FindResource("PrimaryTintBrush");
            ModeBadgeText.Foreground = (Brush)FindResource("PrimaryBrush");
        }

        SnapToggle.IsChecked = isSnapEnabled;
    }

    public void PositionNearCursor(int cursorPixelX, int cursorPixelY, MonitorSnapshot? monitor)
    {
        // Measure window height before positioning
        UpdateLayout();
        double scaleX = monitor?.ScaleX ?? 1.0;
        double scaleY = monitor?.ScaleY ?? 1.0;

        double dipX = cursorPixelX / scaleX;
        double dipY = cursorPixelY / scaleY;
        double popupW = Width;
        double popupH = ActualHeight > 0 ? ActualHeight : 210;

        double targetLeft = dipX - popupW + 16;
        double targetTop = dipY - popupH - 4;

        if (monitor is not null)
        {
            double workLeft = monitor.WorkArea.Left / scaleX;
            double workTop = monitor.WorkArea.Top / scaleY;
            double workRight = monitor.WorkArea.Right / scaleX;
            double workBottom = monitor.WorkArea.Bottom / scaleY;

            targetLeft = Math.Clamp(targetLeft, workLeft + 4, Math.Max(workLeft + 4, workRight - popupW - 4));
            targetTop = Math.Clamp(targetTop, workTop + 4, Math.Max(workTop + 4, workBottom - popupH - 4));
        }

        Left = targetLeft;
        Top = targetTop;
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        SafeClose();
        _openSettings();
    }

    private void OnSnapToggleClick(object sender, RoutedEventArgs e)
    {
        bool enabled = SnapToggle.IsChecked == true;
        _setSnapEnabled(enabled);
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        SafeClose();
        _exitApp();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        SafeClose();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose();
        }
    }

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch { }
    }
}
