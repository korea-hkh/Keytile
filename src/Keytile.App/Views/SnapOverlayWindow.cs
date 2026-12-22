using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Views;

public enum SnapOverlayRenderMode
{
    /// <summary>v1.0 Shift+Drag snap zone overlay.</summary>
    ZonesOverlay,
    /// <summary>Reserved for v1.1 preview drag spotlight cutout (CombinedGeometry.Exclude).</summary>
    SpotlightCutout
}

internal sealed class SnapOverlayCanvas : FrameworkElement
{
    private static readonly SolidColorBrush IdleFillBrush = CreateFrozenBrush(Color.FromArgb(0x14, 0x00, 0x66, 0xCC));
    private static readonly SolidColorBrush HoverFillBrush = CreateFrozenBrush(Color.FromArgb(0x2B, 0x00, 0x66, 0xCC));
    private static readonly SolidColorBrush PillBgBrush = CreateFrozenBrush(Color.FromArgb(0xE8, 0x1D, 0x1D, 0x1F));
    private static readonly SolidColorBrush HoverPillBgBrush = CreateFrozenBrush(Color.FromArgb(0xF2, 0x00, 0x66, 0xCC));
    private static readonly SolidColorBrush DimBackdropBrush = CreateFrozenBrush(Color.FromArgb(0x88, 0x00, 0x00, 0x00));
    private static readonly Pen IdlePen = CreateFrozenPen(Color.FromArgb(0x90, 0x00, 0x66, 0xCC), 1.5, dashed: true);
    private static readonly Pen HoverPen = CreateFrozenPen(Color.FromRgb(0x00, 0x66, 0xCC), 2.5, dashed: false);
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI, Malgun Gothic"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private MonitorSnapshot? _monitor;
    private IReadOnlyList<(CustomZone Zone, PixelRect Rect)> _zones = [];
    private string? _highlightedZoneId;
    private SnapOverlayRenderMode _renderMode = SnapOverlayRenderMode.ZonesOverlay;

    private static bool _textPipelineWarmed;

    public static void WarmTextPipeline()
    {
        if (_textPipelineWarmed) return;
        _textPipelineWarmed = true;
        _ = new FormattedText(
            "#1 지정 영역",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            LabelTypeface,
            13.0,
            Brushes.White,
            1.0).Width;
    }

    public void UpdateScene(
        MonitorSnapshot monitor,
        IReadOnlyList<(CustomZone Zone, PixelRect Rect)> zones,
        string? highlightedZoneId,
        SnapOverlayRenderMode mode = SnapOverlayRenderMode.ZonesOverlay)
    {
        _monitor = monitor;
        _zones = zones;
        _highlightedZoneId = highlightedZoneId;
        _renderMode = mode;
        InvalidateVisual();
    }

    public void ClearScene()
    {
        _monitor = null;
        _zones = [];
        _highlightedZoneId = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_monitor is null || _zones.Count == 0)
            return;

        double scaleX = _monitor.ScaleX;
        double scaleY = _monitor.ScaleY;
        var work = _monitor.WorkArea;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (_renderMode == SnapOverlayRenderMode.SpotlightCutout && _highlightedZoneId is not null)
        {
            var target = _zones.FirstOrDefault(z => z.Zone.Id == _highlightedZoneId);
            if (target.Zone is not null)
            {
                var fullRect = new Rect(0, 0, work.Width / scaleX, work.Height / scaleY);
                var cutout = ToDipRect(target.Rect, work, scaleX, scaleY);
                var combined = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    new RectangleGeometry(fullRect),
                    new RectangleGeometry(cutout, 10, 10));
                dc.DrawGeometry(DimBackdropBrush, null, combined);
                dc.DrawRoundedRectangle(null, HoverPen, cutout, 10, 10);
                return;
            }
        }

        // Draw non-highlighted zones first (reverse Order so higher-priority Order stays visible on top),
        // then draw the highlighted zone on top.
        var ordered = _zones
            .OrderByDescending(item => item.Zone.Order)
            .ToList();

        (CustomZone Zone, PixelRect Rect)? hoveredItem = null;
        foreach (var item in ordered)
        {
            if (string.Equals(item.Zone.Id, _highlightedZoneId, StringComparison.Ordinal))
            {
                hoveredItem = item;
                continue;
            }
            DrawZone(dc, item.Zone, item.Rect, work, scaleX, scaleY, dpi, isHighlighted: false);
        }

        if (hoveredItem is not null)
        {
            DrawZone(dc, hoveredItem.Value.Zone, hoveredItem.Value.Rect, work, scaleX, scaleY, dpi, isHighlighted: true);
        }
    }

    private static void DrawZone(
        DrawingContext dc,
        CustomZone zone,
        PixelRect rect,
        PixelRect work,
        double scaleX,
        double scaleY,
        double pixelsPerDip,
        bool isHighlighted)
    {
        var dipRect = ToDipRect(rect, work, scaleX, scaleY);
        if (dipRect.Width < 4 || dipRect.Height < 4)
            return;

        // Inset slightly so adjacent zone borders don't clip at monitor edges
        var drawRect = new Rect(
            dipRect.X + 2,
            dipRect.Y + 2,
            Math.Max(1, dipRect.Width - 4),
            Math.Max(1, dipRect.Height - 4));

        dc.DrawRoundedRectangle(
            isHighlighted ? HoverFillBrush : IdleFillBrush,
            isHighlighted ? HoverPen : IdlePen,
            drawRect,
            10,
            10);

        string labelText = $"#{zone.Order + 1} {zone.Name}";
        var formatted = new FormattedText(
            labelText,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            LabelTypeface,
            isHighlighted ? 14.0 : 12.5,
            Brushes.White,
            pixelsPerDip);

        double pillW = Math.Min(drawRect.Width - 16, formatted.Width + 20);
        double pillH = formatted.Height + 10;
        if (pillW <= 20 || drawRect.Height < pillH + 8)
            return;

        formatted.MaxTextWidth = Math.Max(10, pillW - 16);
        formatted.Trimming = TextTrimming.CharacterEllipsis;

        double pillX = drawRect.X + (drawRect.Width - pillW) / 2.0;
        double pillY = drawRect.Y + (drawRect.Height - pillH) / 2.0;
        var pillRect = new Rect(pillX, pillY, pillW, pillH);

        dc.DrawRoundedRectangle(isHighlighted ? HoverPillBgBrush : PillBgBrush, null, pillRect, pillH / 2.0, pillH / 2.0);
        dc.DrawText(formatted, new Point(pillX + (pillW - formatted.Width) / 2.0, pillY + 5));
    }

    private static Rect ToDipRect(PixelRect rect, PixelRect work, double scaleX, double scaleY) =>
        new(
            (rect.Left - work.Left) / scaleX,
            (rect.Top - work.Top) / scaleY,
            rect.Width / scaleX,
            rect.Height / scaleY);

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Color color, double thickness, bool dashed)
    {
        var b = CreateFrozenBrush(color);
        var p = new Pen(b, thickness);
        if (dashed)
            p.DashStyle = new DashStyle([6, 4], 0);
        p.Freeze();
        return p;
    }
}

/// <summary>
/// Click-through, no-activate, per-monitor transparent overlay window.
/// Idle state is shrunk to 1x1 physical pixel (~4 bytes backbuffer) so 4K multi-monitor setups consume ~0MB idle RAM.
/// </summary>
public sealed class SnapOverlayWindow : Window
{
    private readonly SnapOverlayCanvas _canvas = new();
    private nint _hwnd;
    private bool _isExpanded;
    private PixelRect _lastBounds;

    public SnapOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        Width = 1;
        Height = 1;
        Left = -32000;
        Top = -32000;
        Content = _canvas;
    }

    /// <summary>
    /// Pre-warms HWND, DirectWrite text pipeline, and WPF layered render pipeline at 1x1 size without displaying to user.
    /// </summary>
    public void PreWarm()
    {
        if (_hwnd != 0)
            return;

        SnapOverlayCanvas.WarmTextPipeline();
        var helper = new WindowInteropHelper(this);
        _hwnd = helper.EnsureHandle();
        ApplyClickThroughExtendedStyles();

        // Briefly show & hide at 1x1 offscreen so WPF initializes MIL composition surface
        Show();
        HideAndShrink();
    }

    public void ShowZones(
        MonitorSnapshot monitor,
        IReadOnlyList<(CustomZone Zone, PixelRect Rect)> zones,
        string? highlightedZoneId,
        SnapOverlayRenderMode mode = SnapOverlayRenderMode.ZonesOverlay)
    {
        if (_hwnd == 0)
            PreWarm();

        var work = monitor.WorkArea;
        _canvas.UpdateScene(monitor, zones, highlightedZoneId, mode);

        if (!_isExpanded || _lastBounds != work)
        {
            _lastBounds = work;
            _isExpanded = true;
            Width = work.Width / monitor.ScaleX;
            Height = work.Height / monitor.ScaleY;
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeConstants.HWND_TOPMOST,
                work.Left,
                work.Top,
                work.Width,
                work.Height,
                NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_SHOWWINDOW);
        }
        else if (!IsVisible)
        {
            NativeMethods.ShowWindow(_hwnd, NativeConstants.SW_SHOWNOACTIVATE);
        }
    }

    public void HideAndShrink()
    {
        _canvas.ClearScene();
        _isExpanded = false;
        _lastBounds = PixelRect.Empty;

        Width = 1;
        Height = 1;
        Left = -32000;
        Top = -32000;

        if (_hwnd != 0)
        {
            NativeMethods.ShowWindow(_hwnd, NativeConstants.SW_HIDE);
            // Shrink immediately back to 1x1 so WPF releases the full-monitor AllowsTransparency backbuffer
            NativeMethods.SetWindowPos(
                _hwnd,
                0,
                -32000,
                -32000,
                1,
                1,
                NativeConstants.SWP_NOZORDER | NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_HIDEWINDOW);
        }
        else
        {
            Hide();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyClickThroughExtendedStyles();
    }

    private void ApplyClickThroughExtendedStyles()
    {
        if (_hwnd == 0) return;
        nint exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE);
        nint updated = (nint)((long)exStyle |
            NativeConstants.WS_EX_TRANSPARENT |
            NativeConstants.WS_EX_NOACTIVATE |
            NativeConstants.WS_EX_TOOLWINDOW);
        NativeMethods.SetWindowLongPtr(_hwnd, NativeConstants.GWL_EXSTYLE, updated);
    }
}
