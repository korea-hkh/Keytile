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
    private static readonly SolidColorBrush DimBackdropBrush = CreateFrozenBrush(Color.FromArgb(0x8A, 0x0F, 0x17, 0x2A));
    private static readonly Pen IdlePen = CreateFrozenPen(Color.FromArgb(0x90, 0x00, 0x66, 0xCC), 1.5, dashed: true);
    private static readonly Pen HoverPen = CreateFrozenPen(Color.FromRgb(0x00, 0x66, 0xCC), 2.5, dashed: false);
    private static readonly Pen SpotlightInnerPen = CreateFrozenPen(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), 1.0, dashed: false);
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI, Malgun Gothic"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private MonitorSnapshot? _monitor;
    private IReadOnlyList<(CustomZone Zone, PixelRect Rect)> _zones = [];
    private string? _highlightedZoneId;
    private PixelRect? _mergedRect;
    private string? _mergedLabel;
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
        SnapOverlayRenderMode mode = SnapOverlayRenderMode.ZonesOverlay,
        PixelRect? mergedRect = null,
        string? mergedLabel = null)
    {
        _monitor = monitor;
        _zones = zones;
        _highlightedZoneId = highlightedZoneId;
        _renderMode = mode;
        _mergedRect = mergedRect;
        _mergedLabel = mergedLabel;
        InvalidateVisual();
    }

    public void ClearScene()
    {
        _monitor = null;
        _zones = [];
        _highlightedZoneId = null;
        _mergedRect = null;
        _mergedLabel = null;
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
                var drawCutout = new Rect(
                    Math.Max(1, cutout.X),
                    Math.Max(1, cutout.Y),
                    Math.Max(4, cutout.Width - 2),
                    Math.Max(4, cutout.Height - 2));

                var combined = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    new RectangleGeometry(fullRect),
                    new RectangleGeometry(drawCutout, 10, 10));
                dc.DrawGeometry(DimBackdropBrush, null, combined);

                // Crisp double border: white inner edge + #0066CC outer ring
                if (drawCutout.Width > 8 && drawCutout.Height > 8)
                {
                    var inner = new Rect(drawCutout.X + 1.5, drawCutout.Y + 1.5, drawCutout.Width - 3, drawCutout.Height - 3);
                    dc.DrawRoundedRectangle(null, SpotlightInnerPen, inner, 8.5, 8.5);
                }
                dc.DrawRoundedRectangle(null, HoverPen, drawCutout, 10, 10);

                // Floating size & name pill label
                string pillText = $"#{target.Zone.Order + 1} {target.Zone.Name}  ·  {target.Rect.Width}×{target.Rect.Height} px";
                var formatted = new FormattedText(
                    pillText,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    LabelTypeface,
                    13.0,
                    Brushes.White,
                    dpi);

                double pillW = Math.Min(fullRect.Width - 24, formatted.Width + 22);
                double pillH = formatted.Height + 10;
                double pillX = Math.Clamp(
                    drawCutout.X + (drawCutout.Width - pillW) / 2.0,
                    12,
                    Math.Max(12, fullRect.Width - pillW - 12));
                double pillY = drawCutout.Y >= pillH + 14
                    ? drawCutout.Y - pillH - 8
                    : drawCutout.Y + 12;

                var pillRect = new Rect(pillX, pillY, pillW, pillH);
                dc.DrawRoundedRectangle(HoverPillBgBrush, null, pillRect, pillH / 2.0, pillH / 2.0);
                dc.DrawText(formatted, new Point(pillX + (pillW - formatted.Width) / 2.0, pillY + 5));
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

        if (hoveredItem is not null && !_mergedRect.HasValue)
        {
            DrawZone(dc, hoveredItem.Value.Zone, hoveredItem.Value.Rect, work, scaleX, scaleY, dpi, isHighlighted: true);
        }

        // v1.2: Draw Shift+Ctrl merged union rectangle prominently on top
        if (_mergedRect.HasValue && !_mergedRect.Value.IsEmpty)
        {
            var mergedDip = ToDipRect(_mergedRect.Value, work, scaleX, scaleY);
            var drawRect = new Rect(
                mergedDip.X + 2,
                mergedDip.Y + 2,
                Math.Max(4, mergedDip.Width - 4),
                Math.Max(4, mergedDip.Height - 4));

            dc.DrawRoundedRectangle(HoverFillBrush, HoverPen, drawRect, 10, 10);

            string labelText = _mergedLabel ?? "병합 영역";
            var formatted = new FormattedText(
                labelText,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                14.0,
                Brushes.White,
                dpi);
            double pillW = Math.Min(drawRect.Width - 16, formatted.Width + 24);
            double pillH = formatted.Height + 10;
            if (pillW > 20 && drawRect.Height >= pillH + 8)
            {
                double pillX = drawRect.X + (drawRect.Width - pillW) / 2.0;
                double pillY = drawRect.Y + (drawRect.Height - pillH) / 2.0;
                dc.DrawRoundedRectangle(HoverPillBgBrush, null, new Rect(pillX, pillY, pillW, pillH), pillH / 2.0, pillH / 2.0);
                dc.DrawText(formatted, new Point(pillX + (pillW - formatted.Width) / 2.0, pillY + 5));
            }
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
    private bool _isInSpotlightBand;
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
        SnapOverlayRenderMode mode = SnapOverlayRenderMode.ZonesOverlay,
        PixelRect? mergedRect = null,
        string? mergedLabel = null)
    {
        if (_hwnd == 0)
            PreWarm();

        var work = monitor.WorkArea;
        _canvas.UpdateScene(monitor, zones, highlightedZoneId, mode, mergedRect, mergedLabel);

        if (!_isExpanded || _lastBounds != work || _isInSpotlightBand)
        {
            _lastBounds = work;
            _isExpanded = true;
            _isInSpotlightBand = false;
            Topmost = true;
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

    /// <summary>
    /// Displays the real-screen spotlight cutout (dimmed monitor with bright cutout on zoneRect).
    /// When <paramref name="insertAfterHwnd"/> is provided (MainWindow on same monitor),
    /// demotes overlay from topmost band and places it directly below MainWindow so MainWindow stays bright.
    /// </summary>
    public void ShowSpotlight(
        MonitorSnapshot monitor,
        CustomZone zone,
        PixelRect zoneRect,
        nint insertAfterHwnd)
    {
        if (_hwnd == 0)
            PreWarm();

        var work = monitor.WorkArea;
        _canvas.UpdateScene(monitor, [(zone, zoneRect)], zone.Id, SnapOverlayRenderMode.SpotlightCutout);

        bool placeBelowOwner = insertAfterHwnd != 0;
        if (!_isExpanded || _lastBounds != work || _isInSpotlightBand != placeBelowOwner)
        {
            _lastBounds = work;
            _isExpanded = true;
            _isInSpotlightBand = placeBelowOwner;
            Width = work.Width / monitor.ScaleX;
            Height = work.Height / monitor.ScaleY;

            if (placeBelowOwner)
            {
                // Must leave topmost band before SetWindowPos can place overlay beneath a non-topmost MainWindow
                Topmost = false;
                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeConstants.HWND_NOTOPMOST,
                    work.Left,
                    work.Top,
                    work.Width,
                    work.Height,
                    NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_SHOWWINDOW);
                NativeMethods.SetWindowPos(
                    _hwnd,
                    insertAfterHwnd,
                    0,
                    0,
                    0,
                    0,
                    NativeConstants.SWP_NOMOVE | NativeConstants.SWP_NOSIZE | NativeConstants.SWP_NOACTIVATE);
            }
            else
            {
                Topmost = true;
                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeConstants.HWND_TOPMOST,
                    work.Left,
                    work.Top,
                    work.Width,
                    work.Height,
                    NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_SHOWWINDOW);
            }
        }
        else if (placeBelowOwner)
        {
            // Keep spotlight cleanly beneath MainWindow while dragging
            NativeMethods.SetWindowPos(
                _hwnd,
                insertAfterHwnd,
                0,
                0,
                0,
                0,
                NativeConstants.SWP_NOMOVE | NativeConstants.SWP_NOSIZE | NativeConstants.SWP_NOACTIVATE);
        }
    }

    public void HideAndShrink()
    {
        _canvas.ClearScene();
        _isExpanded = false;
        _isInSpotlightBand = false;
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
                NativeConstants.HWND_TOPMOST,
                -32000,
                -32000,
                1,
                1,
                NativeConstants.SWP_NOACTIVATE | NativeConstants.SWP_HIDEWINDOW);
            Topmost = true;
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
