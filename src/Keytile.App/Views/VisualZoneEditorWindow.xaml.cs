using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Keytile.App.Models;
using Keytile.App.Native;
using Keytile.App.Services;

namespace Keytile.App.Views;

/// <summary>
/// Full-screen translucent B-plan visual designated-area editor for a single target monitor.
/// - Dimmed backdrop with live cutout spotlight on the selected/drawing zone
/// - Drag empty space to create a new zone; drag body to move; drag 8 handles to resize
/// - Magnetic snapping to 1/4, 1/3, 1/2, 2/3, 3/4 guides & sibling edges (hold Alt to disable)
/// - Works on deep-cloned CustomZones so Esc discards cleanly and Enter/Apply commits
/// </summary>
public partial class VisualZoneEditorWindow : Window
{
    private const double HandleVisualSize = 10.0;
    private const double HandleHitRadiusDip = 9.0;

    private static readonly SolidColorBrush DimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x8E, 0x0F, 0x17, 0x2A)));
    private static readonly SolidColorBrush UnselectedFill = Freeze(new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush PrimaryBrushFrozen = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x66, 0xCC)));
    private static readonly SolidColorBrush HandleFillBrush = Freeze(new SolidColorBrush(Colors.White));
    private static readonly SolidColorBrush PillBgDark = Freeze(new SolidColorBrush(Color.FromArgb(0xDC, 0x1D, 0x1D, 0x1F)));
    private static readonly Pen GuidePen = FreezePen(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF), 1.0, dashed: true);
    private static readonly Pen UnselectedPen = FreezePen(Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF), 1.5, dashed: true);
    private static readonly Pen SelectedPen = FreezePen(Color.FromRgb(0x00, 0x66, 0xCC), 2.5, dashed: false);
    private static readonly Pen SelectedInnerPen = FreezePen(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), 1.0, dashed: false);
    private static readonly Pen HandlePen = FreezePen(Color.FromRgb(0x00, 0x66, 0xCC), 1.8, dashed: false);
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI, Malgun Gothic"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly MonitorSnapshot _monitor;
    private readonly ZoneUnit _defaultNewZoneUnit;
    private readonly List<CustomZone> _zones;
    private readonly EditorDrawingLayer _drawingLayer = new();

    private string? _selectedZoneId;
    private bool _showGuides = true;

    // Active drag state
    private bool _isCreatingNew;
    private ZoneDragHandle _activeHandle = ZoneDragHandle.None;
    private Point _dragStartDip;
    private PixelRect _dragInitialRect;
    private PixelRect _creatingRect;

    public IReadOnlyList<CustomZone> EditedZones => _zones;
    public string? SelectedZoneId => _selectedZoneId;

    public VisualZoneEditorWindow(
        MonitorSnapshot monitor,
        IEnumerable<CustomZone> existingZones,
        string? initialSelectedZoneId,
        ZoneUnit defaultNewZoneUnit = ZoneUnit.Percentage)
    {
        InitializeComponent();

        _monitor = monitor;
        _defaultNewZoneUnit = defaultNewZoneUnit;
        _zones = existingZones.OrderBy(z => z.Order).Select(z => z.Clone()).ToList();
        _selectedZoneId = initialSelectedZoneId is not null && _zones.Any(z => z.Id == initialSelectedZoneId)
            ? initialSelectedZoneId
            : _zones.FirstOrDefault()?.Id;

        MonitorBadgeText.Text = monitor.DisplayLabel;

        // Place full-canvas drawing layer inside EditorCanvas
        _drawingLayer.IsHitTestVisible = false;
        EditorCanvas.Children.Add(_drawingLayer);

        SourceInitialized += OnSourceInitializedPosition;
        Loaded += (_, _) =>
        {
            SyncLayerSize();
            Redraw();
            Focus();
        };
        SizeChanged += (_, _) =>
        {
            SyncLayerSize();
            Redraw();
        };
    }

    private void OnSourceInitializedPosition(object? sender, EventArgs e)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        var work = _monitor.WorkArea;
        Width = work.Width / _monitor.ScaleX;
        Height = work.Height / _monitor.ScaleY;

        NativeMethods.SetWindowPos(
            hwnd,
            NativeConstants.HWND_TOPMOST,
            work.Left,
            work.Top,
            work.Width,
            work.Height,
            NativeConstants.SWP_SHOWWINDOW);
    }

    private void SyncLayerSize()
    {
        _drawingLayer.Width = EditorCanvas.ActualWidth > 0 ? EditorCanvas.ActualWidth : Width;
        _drawingLayer.Height = EditorCanvas.ActualHeight > 0 ? EditorCanvas.ActualHeight : Height;
    }

    private void Redraw()
    {
        var projected = _zones
            .OrderBy(z => z.Order)
            .Select(z => (Zone: z, Rect: LayoutMath.ComputeCustomZoneRect(_monitor, z).Rect))
            .ToList();

        _drawingLayer.RenderScene(
            _monitor,
            projected,
            _selectedZoneId,
            _isCreatingNew ? _creatingRect : null,
            _showGuides);
    }

    private void OnCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point dipPt = e.GetPosition(EditorCanvas);
        var (px, py) = DipToMonitorPixel(dipPt);

        // 1. Check 8 resize handles of the currently selected zone first
        var selected = GetSelectedZone();
        if (selected is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(_monitor, selected).Rect;
            var handle = HitTestResizeHandle(dipPt, selRect);
            if (handle != ZoneDragHandle.None)
            {
                BeginExistingZoneDrag(selected, selRect, handle, dipPt);
                e.Handled = true;
                return;
            }
        }

        // 2. Hit-test existing zones (same nested-inner + Order priority rule)
        var projected = _zones
            .Select(z => (Zone: z, Rect: LayoutMath.ComputeCustomZoneRect(_monitor, z).Rect))
            .ToList();
        var hit = PickZoneAtPoint(projected, px, py);
        if (hit is not null)
        {
            _selectedZoneId = hit.Value.Zone.Id;
            BeginExistingZoneDrag(hit.Value.Zone, hit.Value.Rect, ZoneDragHandle.Move, dipPt);
            Redraw();
            e.Handled = true;
            return;
        }

        // 3. Empty space drag: start rubber-band creation of a brand new zone!
        _isCreatingNew = true;
        _activeHandle = ZoneDragHandle.BottomRight;
        _dragStartDip = dipPt;
        _creatingRect = PixelRect.FromXYWH(px, py, 1, 1);
        FloatingToolbar.Opacity = 0.28;
        FloatingToolbar.IsHitTestVisible = false;
        EditorCanvas.CaptureMouse();
        Redraw();
        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        Point dipPt = e.GetPosition(EditorCanvas);

        if (_isCreatingNew)
        {
            var (sx, sy) = DipToMonitorPixel(_dragStartDip);
            var (cx, cy) = DipToMonitorPixel(dipPt);
            var work = _monitor.WorkArea;

            int l = Math.Clamp(Math.Min(sx, cx), work.Left, work.Right - 1);
            int t = Math.Clamp(Math.Min(sy, cy), work.Top, work.Bottom - 1);
            int r = Math.Clamp(Math.Max(sx, cx), l + 1, work.Right);
            int b = Math.Clamp(Math.Max(sy, cy), t + 1, work.Bottom);
            var raw = new PixelRect(l, t, r, b);

            bool disableSnap = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            if (!disableSnap)
            {
                var siblings = _zones.Select(z => LayoutMath.ComputeCustomZoneRect(_monitor, z).Rect).ToList();
                var snapHandle = (cx >= sx ? (cy >= sy ? ZoneDragHandle.BottomRight : ZoneDragHandle.TopRight)
                                           : (cy >= sy ? ZoneDragHandle.BottomLeft : ZoneDragHandle.TopLeft));
                raw = LayoutMath.SnapToMagneticGuides(raw, snapHandle, work, siblings, thresholdPx: 12);
            }

            _creatingRect = raw;
            Redraw();
            return;
        }

        if (_activeHandle != ZoneDragHandle.None)
        {
            var selected = GetSelectedZone();
            if (selected is null) return;

            int dxPx = LayoutMath.RoundAway((dipPt.X - _dragStartDip.X) * _monitor.ScaleX);
            int dyPx = LayoutMath.RoundAway((dipPt.Y - _dragStartDip.Y) * _monitor.ScaleY);

            var updated = LayoutMath.ApplyInteractiveDrag(
                _dragInitialRect,
                _activeHandle,
                dxPx,
                dyPx,
                _monitor.WorkArea,
                _monitor.ScaleX,
                _monitor.ScaleY,
                selected.Unit);

            bool disableSnap = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            if (!disableSnap)
            {
                var siblings = _zones
                    .Where(z => z.Id != selected.Id)
                    .Select(z => LayoutMath.ComputeCustomZoneRect(_monitor, z).Rect)
                    .ToList();
                updated = LayoutMath.SnapToMagneticGuides(updated, _activeHandle, _monitor.WorkArea, siblings, thresholdPx: 12);
                // Re-enforce minimum dimensions after magnetic snap
                updated = LayoutMath.ApplyInteractiveDrag(
                    updated,
                    ZoneDragHandle.Move,
                    0,
                    0,
                    _monitor.WorkArea,
                    _monitor.ScaleX,
                    _monitor.ScaleY,
                    selected.Unit);
            }

            var coords = LayoutMath.PixelRectToZoneCoordinates(updated, _monitor, selected.Unit);
            if (dxPx != 0 || dyPx != 0)
                selected.TemplateSplitPresetId = null;
            selected.X = coords.X;
            selected.Y = coords.Y;
            selected.Width = coords.Width;
            selected.Height = coords.Height;

            Redraw();
            return;
        }

        // Hover cursor update
        UpdateHoverCursor(dipPt);
    }

    private void OnCanvasMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isCreatingNew)
        {
            _isCreatingNew = false;
            _activeHandle = ZoneDragHandle.None;
            FloatingToolbar.Opacity = 1.0;
            FloatingToolbar.IsHitTestVisible = true;
            EditorCanvas.ReleaseMouseCapture();

            int minW = Math.Max(40, LayoutMath.RoundAway(_monitor.WorkArea.Width * 0.04));
            int minH = Math.Max(40, LayoutMath.RoundAway(_monitor.WorkArea.Height * 0.04));
            if (_creatingRect.Width >= minW && _creatingRect.Height >= minH)
            {
                var coords = LayoutMath.PixelRectToZoneCoordinates(_creatingRect, _monitor, _defaultNewZoneUnit);
                var newZone = new CustomZone
                {
                    Id = $"zone-{Guid.NewGuid():N}"[..17],
                    Name = $"새 지정 영역 {_zones.Count + 1}",
                    Order = _zones.Count,
                    Unit = _defaultNewZoneUnit,
                    X = coords.X,
                    Y = coords.Y,
                    Width = coords.Width,
                    Height = coords.Height,
                    EnableDragSnap = true,
                    AccentColor = CustomZone.DefaultAccentColor,
                    Hotkey = null
                };
                _zones.Add(newZone);
                _selectedZoneId = newZone.Id;
            }

            Redraw();
            e.Handled = true;
            return;
        }

        if (_activeHandle != ZoneDragHandle.None)
        {
            _activeHandle = ZoneDragHandle.None;
            FloatingToolbar.Opacity = 1.0;
            FloatingToolbar.IsHitTestVisible = true;
            EditorCanvas.ReleaseMouseCapture();
            Redraw();
            e.Handled = true;
        }
    }

    private void OnCanvasLostMouseCapture(object sender, MouseEventArgs e)
    {
        _isCreatingNew = false;
        _activeHandle = ZoneDragHandle.None;
        FloatingToolbar.Opacity = 1.0;
        FloatingToolbar.IsHitTestVisible = true;
        Redraw();
    }

    private void BeginExistingZoneDrag(CustomZone zone, PixelRect initialRect, ZoneDragHandle handle, Point startDip)
    {
        _activeHandle = handle;
        _dragStartDip = startDip;
        _dragInitialRect = initialRect;
        FloatingToolbar.Opacity = 0.28;
        FloatingToolbar.IsHitTestVisible = false;
        EditorCanvas.CaptureMouse();
    }

    private void UpdateHoverCursor(Point dipPt)
    {
        var selected = GetSelectedZone();
        if (selected is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(_monitor, selected).Rect;
            var h = HitTestResizeHandle(dipPt, selRect);
            if (h != ZoneDragHandle.None)
            {
                EditorCanvas.Cursor = CursorForHandle(h);
                return;
            }
        }

        var (px, py) = DipToMonitorPixel(dipPt);
        var projected = _zones.Select(z => (Zone: z, Rect: LayoutMath.ComputeCustomZoneRect(_monitor, z).Rect)).ToList();
        if (PickZoneAtPoint(projected, px, py) is not null)
        {
            EditorCanvas.Cursor = Cursors.SizeAll;
            return;
        }

        EditorCanvas.Cursor = Cursors.Cross;
    }

    private ZoneDragHandle HitTestResizeHandle(Point dipPt, PixelRect zoneRect)
    {
        var r = PixelToCanvasDipRect(zoneRect);
        var handles = GetHandlePoints(r);
        foreach (var (handle, pt) in handles)
        {
            if (Math.Abs(dipPt.X - pt.X) <= HandleHitRadiusDip &&
                Math.Abs(dipPt.Y - pt.Y) <= HandleHitRadiusDip)
            {
                return handle;
            }
        }
        return ZoneDragHandle.None;
    }

    private static (ZoneDragHandle Handle, Point Center)[] GetHandlePoints(Rect r) =>
    [
        (ZoneDragHandle.TopLeft, new Point(r.Left, r.Top)),
        (ZoneDragHandle.Top, new Point(r.Left + r.Width / 2.0, r.Top)),
        (ZoneDragHandle.TopRight, new Point(r.Right, r.Top)),
        (ZoneDragHandle.Right, new Point(r.Right, r.Top + r.Height / 2.0)),
        (ZoneDragHandle.BottomRight, new Point(r.Right, r.Bottom)),
        (ZoneDragHandle.Bottom, new Point(r.Left + r.Width / 2.0, r.Bottom)),
        (ZoneDragHandle.BottomLeft, new Point(r.Left, r.Bottom)),
        (ZoneDragHandle.Left, new Point(r.Left, r.Top + r.Height / 2.0))
    ];

    private static Cursor CursorForHandle(ZoneDragHandle h) => h switch
    {
        ZoneDragHandle.TopLeft or ZoneDragHandle.BottomRight => Cursors.SizeNWSE,
        ZoneDragHandle.TopRight or ZoneDragHandle.BottomLeft => Cursors.SizeNESW,
        ZoneDragHandle.Top or ZoneDragHandle.Bottom => Cursors.SizeNS,
        ZoneDragHandle.Left or ZoneDragHandle.Right => Cursors.SizeWE,
        ZoneDragHandle.Move => Cursors.SizeAll,
        _ => Cursors.Cross
    };

    private static (CustomZone Zone, PixelRect Rect)? PickZoneAtPoint(
        IReadOnlyList<(CustomZone Zone, PixelRect Rect)> projected,
        int px,
        int py)
    {
        var hits = projected.Where(p => p.Rect.Contains(px, py)).ToList();
        if (hits.Count == 0) return null;

        var inner = hits
            .Where(h => !hits.Any(other => other.Zone.Id != h.Zone.Id && h.Rect.StrictlyContains(other.Rect)))
            .ToList();
        var pool = inner.Count > 0 ? inner : hits;
        return pool.OrderBy(p => p.Zone.Order).First();
    }

    private (int Px, int Py) DipToMonitorPixel(Point dipPt) =>
        (_monitor.WorkArea.Left + LayoutMath.RoundAway(dipPt.X * _monitor.ScaleX),
         _monitor.WorkArea.Top + LayoutMath.RoundAway(dipPt.Y * _monitor.ScaleY));

    private Rect PixelToCanvasDipRect(PixelRect rect) =>
        new(
            (rect.Left - _monitor.WorkArea.Left) / _monitor.ScaleX,
            (rect.Top - _monitor.WorkArea.Top) / _monitor.ScaleY,
            rect.Width / _monitor.ScaleX,
            rect.Height / _monitor.ScaleY);

    private CustomZone? GetSelectedZone() =>
        _zones.FirstOrDefault(z => string.Equals(z.Id, _selectedZoneId, StringComparison.Ordinal));

    private void OnGuidesToggleClick(object sender, RoutedEventArgs e)
    {
        _showGuides = GuidesToggle.IsChecked == true;
        Redraw();
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _zones.Count; i++)
            _zones[i].Order = i;

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_isCreatingNew || _activeHandle != ZoneDragHandle.None)
            {
                // Cancel active drag first
                _isCreatingNew = false;
                _activeHandle = ZoneDragHandle.None;
                EditorCanvas.ReleaseMouseCapture();
                Redraw();
                return;
            }
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnApplyClick(sender, e);
        }
        else if (e.Key == Key.Delete)
        {
            e.Handled = true;
            var sel = GetSelectedZone();
            if (sel is null) return;
            int idx = _zones.IndexOf(sel);
            _zones.Remove(sel);
            for (int i = 0; i < _zones.Count; i++)
                _zones[i].Order = i;
            _selectedZoneId = _zones.Count > 0 ? _zones[Math.Min(idx, _zones.Count - 1)].Id : null;
            Redraw();
        }
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private static Pen FreezePen(Color color, double thickness, bool dashed)
    {
        var p = new Pen(Freeze(new SolidColorBrush(color)), thickness);
        if (dashed) p.DashStyle = new DashStyle([6, 4], 0);
        p.Freeze();
        return p;
    }

    private sealed class EditorDrawingLayer : FrameworkElement
    {
        private MonitorSnapshot? _mon;
        private IReadOnlyList<(CustomZone Zone, PixelRect Rect)> _zones = [];
        private string? _selectedId;
        private PixelRect? _creatingRect;
        private bool _showGuides;

        public void RenderScene(
            MonitorSnapshot monitor,
            IReadOnlyList<(CustomZone Zone, PixelRect Rect)> zones,
            string? selectedId,
            PixelRect? creatingRect,
            bool showGuides)
        {
            _mon = monitor;
            _zones = zones;
            _selectedId = selectedId;
            _creatingRect = creatingRect;
            _showGuides = showGuides;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (_mon is null) return;

            double cw = ActualWidth > 0 ? ActualWidth : _mon.WorkArea.Width / _mon.ScaleX;
            double ch = ActualHeight > 0 ? ActualHeight : _mon.WorkArea.Height / _mon.ScaleY;
            var fullRect = new Rect(0, 0, cw, ch);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // Determine active spotlight cutout (creating rect or selected zone)
            Rect? cutoutDip = null;
            if (_creatingRect.HasValue && _creatingRect.Value.Width > 4 && _creatingRect.Value.Height > 4)
            {
                cutoutDip = ToDip(_creatingRect.Value);
            }
            else if (_selectedId is not null)
            {
                var sel = _zones.FirstOrDefault(z => z.Zone.Id == _selectedId);
                if (sel.Zone is not null)
                    cutoutDip = ToDip(sel.Rect);
            }

            // 1. Dimmed backdrop with bright cutout over active zone
            if (cutoutDip.HasValue)
            {
                var combined = new CombinedGeometry(
                    GeometryCombineMode.Exclude,
                    new RectangleGeometry(fullRect),
                    new RectangleGeometry(cutoutDip.Value, 10, 10));
                dc.DrawGeometry(DimBrush, null, combined);
            }
            else
            {
                dc.DrawRectangle(DimBrush, null, fullRect);
            }

            // 2. Optional 1/2 and 1/3 magnetic guide lines
            if (_showGuides)
            {
                double[] frac = [1.0 / 3.0, 0.5, 2.0 / 3.0];
                foreach (double f in frac)
                {
                    double x = cw * f;
                    double y = ch * f;
                    dc.DrawLine(GuidePen, new Point(x, 0), new Point(x, ch));
                    dc.DrawLine(GuidePen, new Point(0, y), new Point(cw, y));
                }
            }

            // 3. Draw unselected zones first
            (CustomZone Zone, PixelRect Rect)? selectedItem = null;
            foreach (var item in _zones.OrderByDescending(z => z.Zone.Order))
            {
                if (string.Equals(item.Zone.Id, _selectedId, StringComparison.Ordinal))
                {
                    selectedItem = item;
                    continue;
                }

                var r = ToDip(item.Rect);
                dc.DrawRoundedRectangle(UnselectedFill, UnselectedPen, r, 8, 8);
                DrawPill(dc, $"#{item.Zone.Order + 1} {item.Zone.Name}", r, PillBgDark, dpi, topAlign: true);
            }

            // 4. Draw selected zone + 8 resize handles
            if (selectedItem is not null && !_creatingRect.HasValue)
            {
                var (zone, pxRect) = selectedItem.Value;
                var r = ToDip(pxRect);
                if (r.Width > 6 && r.Height > 6)
                {
                    var inner = new Rect(r.X + 1.5, r.Y + 1.5, r.Width - 3, r.Height - 3);
                    dc.DrawRoundedRectangle(null, SelectedInnerPen, inner, 8.5, 8.5);
                }
                dc.DrawRoundedRectangle(null, SelectedPen, r, 10, 10);

                // 8 resize handles
                foreach (var (_, pt) in GetHandlePoints(r))
                {
                    var hr = new Rect(
                        pt.X - HandleVisualSize / 2.0,
                        pt.Y - HandleVisualSize / 2.0,
                        HandleVisualSize,
                        HandleVisualSize);
                    dc.DrawRoundedRectangle(HandleFillBrush, HandlePen, hr, 3, 3);
                }

                string label = $"#{zone.Order + 1} {zone.Name}  ·  {pxRect.Width}×{pxRect.Height} px";
                DrawPill(dc, label, r, PrimaryBrushFrozen, dpi, topAlign: false);
            }

            // 5. Draw live creating rectangle
            if (_creatingRect.HasValue && _creatingRect.Value.Width > 4 && _creatingRect.Value.Height > 4)
            {
                var r = ToDip(_creatingRect.Value);
                dc.DrawRoundedRectangle(null, SelectedPen, r, 10, 10);
                string label = $"새 지정 영역  ·  {_creatingRect.Value.Width}×{_creatingRect.Value.Height} px";
                DrawPill(dc, label, r, PrimaryBrushFrozen, dpi, topAlign: false);
            }
        }

        private Rect ToDip(PixelRect rect) =>
            new(
                (rect.Left - _mon!.WorkArea.Left) / _mon.ScaleX,
                (rect.Top - _mon.WorkArea.Top) / _mon.ScaleY,
                Math.Max(2, rect.Width / _mon.ScaleX),
                Math.Max(2, rect.Height / _mon.ScaleY));

        private static void DrawPill(DrawingContext dc, string text, Rect zoneRect, Brush bg, double dpi, bool topAlign)
        {
            var ft = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                LabelTypeface,
                12.5,
                Brushes.White,
                dpi);

            double pw = Math.Min(Math.Max(40, zoneRect.Width - 16), ft.Width + 20);
            double ph = ft.Height + 8;
            if (zoneRect.Width < 50 || zoneRect.Height < ph + 8)
                return;

            ft.MaxTextWidth = Math.Max(10, pw - 16);
            ft.Trimming = TextTrimming.CharacterEllipsis;

            double px = topAlign ? zoneRect.X + 10 : zoneRect.X + (zoneRect.Width - pw) / 2.0;
            double py = topAlign ? zoneRect.Y + 10 : zoneRect.Y + (zoneRect.Height - ph) / 2.0;

            dc.DrawRoundedRectangle(bg, null, new Rect(px, py, pw, ph), ph / 2.0, ph / 2.0);
            dc.DrawText(ft, new Point(px + (pw - ft.Width) / 2.0, py + 4));
        }
    }
}
