using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Views;

/// <summary>
/// Lightweight non-activating click-through OSD toast pill showing applied placement actions (v1.2).
/// Auto-hides cleanly after 950ms and stays out of focus/taskbar.
/// </summary>
public sealed class OsdToastWindow : Window
{
    private readonly Border _pillBorder;
    private readonly TextBlock _labelText;
    private readonly DispatcherTimer _hideTimer;
    private nint _hwnd;

    public OsdToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        _labelText = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Malgun Gothic"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(0x3B, 0x9E, 0xFF)),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(dot);
        row.Children.Add(_labelText);

        _pillBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x1D, 0x1D, 0x1F)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 9, 16, 9),
            Margin = new Thickness(8),
            Child = row
        };

        Content = _pillBorder;

        _hideTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(950)
        };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (_hwnd != 0)
                NativeMethods.ShowWindow(_hwnd, NativeConstants.SW_HIDE);
            else
                Hide();
        };
    }

    public void ShowToast(string message, MonitorSnapshot? monitor)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        _hideTimer.Stop();
        _labelText.Text = message;

        if (_hwnd == 0)
        {
            var helper = new WindowInteropHelper(this);
            _hwnd = helper.EnsureHandle();
            ApplyNonActivatingStyles();
        }

        // Measure desired size
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Arrange(new Rect(DesiredSize));

        double scaleX = monitor?.ScaleX ?? 1.0;
        double scaleY = monitor?.ScaleY ?? 1.0;
        int toastW = Math.Max(120, Services.LayoutMath.RoundAway(DesiredSize.Width * scaleX));
        int toastH = Math.Max(40, Services.LayoutMath.RoundAway(DesiredSize.Height * scaleY));

        int x = 100;
        int y = 100;
        if (monitor is not null && !monitor.WorkArea.IsEmpty)
        {
            var work = monitor.WorkArea;
            x = work.Left + (work.Width - toastW) / 2;
            y = work.Bottom - toastH - Services.LayoutMath.RoundAway(28 * scaleY);
        }

        if (!IsVisible)
            Show();

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeConstants.HWND_TOPMOST,
            x,
            y,
            toastW,
            toastH,
            NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_SHOWWINDOW);

        _hideTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyNonActivatingStyles();
    }

    private void ApplyNonActivatingStyles()
    {
        if (_hwnd == 0) return;
        nint ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE);
        nint updated = (nint)((long)ex |
            NativeConstants.WS_EX_TRANSPARENT |
            NativeConstants.WS_EX_NOACTIVATE |
            NativeConstants.WS_EX_TOOLWINDOW);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE, updated);
    }
}
