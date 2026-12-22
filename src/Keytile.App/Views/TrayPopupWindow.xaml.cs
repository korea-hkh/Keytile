using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Keytile.App.Models;

namespace Keytile.App.Views;

public partial class TrayPopupWindow : Window
{
    private readonly Action _openSettings;
    private readonly Action<bool> _setSnapEnabled;
    private readonly Action<string> _switchLayout;
    private readonly Action<string> _switchProfile;
    private readonly Action _exitApp;
    private readonly IReadOnlyList<LayoutSet> _layouts;
    private readonly IReadOnlyList<ShortcutProfile> _profiles;
    private string _activeLayoutId;
    private string _activeProfileId;
    private bool _closing;

    public TrayPopupWindow(
        bool isElevated,
        bool isSnapEnabled,
        IReadOnlyList<LayoutSet> layouts,
        string activeLayoutId,
        IReadOnlyList<ShortcutProfile> profiles,
        string activeProfileId,
        Action openSettings,
        Action<bool> setSnapEnabled,
        Action<string> switchLayout,
        Action<string> switchProfile,
        Action exitApp)
    {
        InitializeComponent();

        _layouts = layouts;
        _activeLayoutId = activeLayoutId;
        _profiles = profiles;
        _activeProfileId = activeProfileId;
        _openSettings = openSettings;
        _setSnapEnabled = setSnapEnabled;
        _switchLayout = switchLayout;
        _switchProfile = switchProfile;
        _exitApp = exitApp;

        TrayVersionText.Text = $"v{Services.UpdateService.FormatVersion(Services.UpdateService.GetCurrentAppVersion())}";
        ModeBadgeText.Text = isElevated ? "관리자 모드" : "일반 모드";
        if (isElevated)
        {
            ModeBadge.SetResourceReference(Border.BackgroundProperty, "PrimaryTintBrush");
            ModeBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
        }

        SnapToggle.IsChecked = isSnapEnabled;

        if (_layouts.Count >= 2)
        {
            LayoutSwitchRow.Visibility = Visibility.Visible;
            UpdateLayoutLabel();
        }
        else
        {
            LayoutSwitchRow.Visibility = Visibility.Collapsed;
        }

        if (_profiles.Count >= 2)
        {
            ProfileSwitchRow.Visibility = Visibility.Visible;
            UpdateProfileLabel();
        }
    }

    private void UpdateLayoutLabel()
    {
        if (_layouts.Count == 0) return;
        var active = _layouts.FirstOrDefault(l => l.Id == _activeLayoutId) ?? _layouts[0];
        string shortName = active.IsBuiltInTemplate ? LayoutTemplates.GetShortName(active.Id) : active.Name;
        string text = $"{shortName} ↻";

        if (LayoutSwitchRow.Template?.FindName("ActiveLayoutText", LayoutSwitchRow) is TextBlock tb)
        {
            tb.Text = text;
        }
        else
        {
            LayoutSwitchRow.Loaded += (_, _) =>
            {
                if (LayoutSwitchRow.Template?.FindName("ActiveLayoutText", LayoutSwitchRow) is TextBlock loadedTb)
                    loadedTb.Text = text;
            };
        }
    }

    private void UpdateProfileLabel()
    {
        if (_profiles.Count == 0) return;
        var active = _profiles.FirstOrDefault(p => p.Id == _activeProfileId) ?? _profiles[0];
        if (ProfileSwitchRow.Template?.FindName("ActiveProfileText", ProfileSwitchRow) is TextBlock tb)
        {
            tb.Text = $"{active.Name} ↻";
        }
        else
        {
            ProfileSwitchRow.Loaded += (_, _) =>
            {
                if (ProfileSwitchRow.Template?.FindName("ActiveProfileText", ProfileSwitchRow) is TextBlock loadedTb)
                    loadedTb.Text = $"{active.Name} ↻";
            };
        }
    }

    public void PositionNearCursor(int cursorPixelX, int cursorPixelY, MonitorSnapshot? monitor)
    {
        UpdateLayout();
        double scaleX = monitor?.ScaleX ?? 1.0;
        double scaleY = monitor?.ScaleY ?? 1.0;

        double dipX = cursorPixelX / scaleX;
        double dipY = cursorPixelY / scaleY;
        double popupW = Width;
        double popupH = ActualHeight > 0 ? ActualHeight : 250;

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

    private void OnCycleLayoutClick(object sender, RoutedEventArgs e)
    {
        if (_layouts.Count < 2) return;
        int cur = -1;
        for (int i = 0; i < _layouts.Count; i++)
        {
            if (_layouts[i].Id == _activeLayoutId)
            {
                cur = i;
                break;
            }
        }
        var next = _layouts[(cur + 1) % _layouts.Count];
        _activeLayoutId = next.Id;
        _switchLayout(next.Id);
        UpdateLayoutLabel();
    }

    private void OnCycleProfileClick(object sender, RoutedEventArgs e)
    {
        if (_profiles.Count < 2) return;
        int cur = -1;
        for (int i = 0; i < _profiles.Count; i++)
        {
            if (_profiles[i].Id == _activeProfileId)
            {
                cur = i;
                break;
            }
        }
        var next = _profiles[(cur + 1) % _profiles.Count];
        _activeProfileId = next.Id;
        _switchProfile(next.Id);
        UpdateProfileLabel();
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
