using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Keytile.App.Controls;
using Keytile.App.Models;
using Keytile.App.Services;

namespace Keytile.App.Views;

public partial class MainWindow : Window
{
    private const string ZoneDragFormat = "Keytile.CustomZoneId";

    private readonly AppController _controller;
    private readonly Dictionary<SplitPresetId, HotkeyRecorderControl> _splitRecorders = [];
    private IReadOnlyList<MonitorSnapshot> _monitors = [];
    private string? _selectedZoneId;
    private bool _suppressUiEvents;

    // Drag-reorder state for right-side SavedZonesListPanel
    private Point _dragStartPoint;
    private string? _dragCandidateZoneId;

    // Interactive preview drag & 8-handle resize + live spotlight state (v1.1)
    private const double PreviewHandleSize = 8.0;
    private const double PreviewHandleHitRadius = 7.0;
    private ZoneDragHandle _previewDragHandle = ZoneDragHandle.None;
    private Point _previewDragStartCanvasPt;
    private PixelRect _previewDragInitialPxRect;
    private ZoneCoordinates _previewDragInitialCoords;
    private bool _previewDragMutated;

    public MainWindow(AppController controller)
    {
        InitializeComponent();
        _controller = controller;

        _controller.StateChanged += OnControllerStateChanged;
        _controller.ConfigSaved += OnConfigSaved;
        _controller.HotkeyService.RegistrationsUpdated += RefreshHotkeyConflictStates;
        Closed += OnWindowClosed;
        Deactivated += (_, _) => EndPreviewDrag(commit: true);
        StateChanged += OnWindowStateChanged;

        ZoneHotkeyRecorder.CustomValidator = (candidate, win) =>
            HotkeyValidator.ValidateWithDuplicates(
                candidate,
                _controller.ConfigService.Current,
                excludeZoneId: _selectedZoneId,
                winKeyPressed: win);
        ZoneHotkeyRecorder.HotkeyChanged += OnZoneHotkeyChanged;
        ZoneHotkeyRecorder.ValidationFeedback += OnZoneValidationFeedback;

        BuildSplitPresetGroups();
        RefreshMonitors();
        SyncAllUiFromState();
    }

    public void SelectTab(int index)
    {
        switch (index)
        {
            case 0: NavSplits.IsChecked = true; break;
            case 1: NavZones.IsChecked = true; break;
            case 2: NavGeneral.IsChecked = true; break;
        }
    }

    public void RefreshMonitors()
    {
        _monitors = _controller.MonitorService.GetAllMonitors();
        if (_monitors.Count == 0)
        {
            _monitors =
            [
                new MonitorSnapshot(0, "DISPLAY1", 0,
                    PixelRect.FromXYWH(0, 0, 1920, 1080),
                    PixelRect.FromXYWH(0, 0, 1920, 1040),
                    96, 96, true)
            ];
        }

        _suppressUiEvents = true;
        int prevIndex = PreviewMonitorCombo.SelectedIndex;
        PreviewMonitorCombo.ItemsSource = _monitors.Select(m => m.DisplayLabel).ToList();
        PreviewMonitorCombo.SelectedIndex = prevIndex >= 0 && prevIndex < _monitors.Count ? prevIndex : 0;
        _suppressUiEvents = false;

        RenderZonePreview();
    }

    private void SyncAllUiFromState()
    {
        _suppressUiEvents = true;
        try
        {
            var cfg = _controller.ConfigService.Current;

            // Sidebar & General status
            SidebarModeText.Text = _controller.IsElevated ? "관리자 모드" : "일반 모드";
            if (_controller.IsElevated)
            {
                SidebarModeBadge.Background = (Brush)FindResource("PrimaryTintBrush");
                SidebarModeText.Foreground = (Brush)FindResource("PrimaryBrush");
            }
            else
            {
                SidebarModeBadge.Background = (Brush)FindResource("ParchmentBrush");
                SidebarModeText.Foreground = (Brush)FindResource("InkBrush");
            }

            SidebarSnapToggle.IsChecked = cfg.General.EnableShiftDragSnapBeta;
            GeneralSnapToggle.IsChecked = cfg.General.EnableShiftDragSnapBeta;

            // Tab 1: Quick-start banner & split hotkeys
            QuickStartBanner.Visibility = cfg.General.HasDismissedQuickStart
                ? Visibility.Collapsed
                : Visibility.Visible;

            foreach (var (presetId, recorder) in _splitRecorders)
            {
                cfg.SplitHotkeys.TryGetValue(presetId, out var binding);
                recorder.Binding = binding;
                recorder.IsExternalConflict = _controller.HotkeyService.GetSplitState(presetId) == HotkeyRegistrationState.ConflictExternal;
            }

            // Tab 2: Ensure selected zone
            if (_selectedZoneId is null || !cfg.CustomZones.Any(z => z.Id == _selectedZoneId))
            {
                _selectedZoneId = cfg.CustomZones.OrderBy(z => z.Order).FirstOrDefault()?.Id;
            }

            RebuildSavedZonesList();
            LoadSelectedZoneIntoEditor();
            RenderZonePreview();

            // Tab 3: General privilege & startup
            GeneralModeStatusText.Text = _controller.IsElevated ? "관리자 모드로 실행 중" : "일반 모드";
            RestartAsAdminButton.IsEnabled = !_controller.IsElevated;
            RestartAsAdminButton.Content = _controller.IsElevated ? "관리자 모드 활성" : "관리자 모드로 재시작";
            InstallPathStatusText.Text = _controller.ProtectedPath.Reason;

            StartupNoneRadio.IsChecked = cfg.General.StartupMode == StartupMode.None;
            StartupUserRadio.IsChecked = cfg.General.StartupMode == StartupMode.CurrentUserRegistry;
            StartupAdminRadio.IsChecked = cfg.General.StartupMode == StartupMode.AdminTaskScheduler;

            StartupAdminRadio.IsEnabled = _controller.ProtectedPath.IsProtected;
            StartupAdminSubtitle.Text = _controller.ProtectedPath.IsProtected
                ? "작업 스케줄러를 통해 로그인 시 관리자 권한 창까지 바로 제어합니다."
                : "포터블 경로에서는 보안상 비활성화됩니다. Program Files 보호 경로에 배치하면 사용할 수 있습니다.";

            // PowerToys info banner
            var pt = _controller.LastPowerToysResult;
            if (cfg.General.EnableShiftDragSnapBeta && pt.Status != PowerToysConflictStatus.NoConflict)
            {
                PowerToysInfoBanner.Visibility = Visibility.Visible;
                PowerToysInfoText.Text = pt.Summary;
            }
            else
            {
                PowerToysInfoBanner.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    // =========================================================================
    // TAB 1: Basic Split Presets (13 presets in 4 groups with 30x20 schematics)
    // =========================================================================

    private void BuildSplitPresetGroups()
    {
        SplitGroupsContainer.Children.Clear();
        _splitRecorders.Clear();

        var groups = SplitPresets.All.GroupBy(p => p.Group);
        foreach (var group in groups)
        {
            var groupCard = new Border
            {
                Style = (Style)FindResource("GroupCardStyle"),
                Margin = new Thickness(0, 0, 0, 12)
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = group.First().GroupTitle,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("InkBrush"),
                Margin = new Thickness(2, 0, 0, 10)
            });

            var grid = new UniformGrid
            {
                Columns = 2
            };

            foreach (var preset in group)
            {
                grid.Children.Add(BuildSplitPresetCard(preset));
            }

            stack.Children.Add(grid);
            groupCard.Child = stack;
            SplitGroupsContainer.Children.Add(groupCard);
        }
    }

    private UIElement BuildSplitPresetCard(SplitPresetDefinition preset)
    {
        var card = new Border
        {
            Style = (Style)FindResource("WhiteCardStyle"),
            Margin = new Thickness(4),
            Padding = new Thickness(10, 8, 8, 8)
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 30x20 Mini Schematic Diagram
        var schematic = CreateMiniSplitSchematic(preset);
        schematic.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(schematic, 0);
        row.Children.Add(schematic);

        // Preset Name
        var label = new TextBlock
        {
            Text = preset.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)FindResource("InkBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        // Hotkey Recorder
        var recorder = new HotkeyRecorderControl
        {
            MinWidth = 138,
            EmptyPlaceholder = "단축키 미지정",
            Margin = new Thickness(6, 0, 4, 0),
            CustomValidator = (candidate, win) => HotkeyValidator.ValidateWithDuplicates(
                candidate,
                _controller.ConfigService.Current,
                excludeSplit: preset.Id,
                winKeyPressed: win)
        };
        recorder.HotkeyChanged += binding => OnSplitHotkeyChanged(preset.Id, binding);
        recorder.ValidationFeedback += OnSplitValidationFeedback;
        _splitRecorders[preset.Id] = recorder;
        Grid.SetColumn(recorder, 2);
        row.Children.Add(recorder);

        // ✕ Clear button
        var clearBtn = new Button
        {
            Content = "✕",
            Style = (Style)FindResource("ClearIconButtonStyle"),
            ToolTip = "단축키 해제"
        };
        clearBtn.Click += (_, _) => OnSplitHotkeyChanged(preset.Id, null);
        Grid.SetColumn(clearBtn, 3);
        row.Children.Add(clearBtn);

        card.Child = row;
        return card;
    }

    private FrameworkElement CreateMiniSplitSchematic(SplitPresetDefinition preset)
    {
        const double w = 30;
        const double h = 20;

        var outer = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(3.5),
            Background = (Brush)FindResource("ParchmentBrush"),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xCE)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        var canvas = new Canvas { Width = w - 2, Height = h - 2 };
        double cw = w - 2;
        double ch = h - 2;

        // Subtle grid dividers
        for (int c = 1; c < preset.ColCount; c++)
        {
            double x = cw * c / preset.ColCount;
            canvas.Children.Add(new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = ch,
                Stroke = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xE0)),
                StrokeThickness = 0.8
            });
        }
        for (int r = 1; r < preset.RowCount; r++)
        {
            double y = ch * r / preset.RowCount;
            canvas.Children.Add(new Line
            {
                X1 = 0, Y1 = y, X2 = cw, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xE0)),
                StrokeThickness = 0.8
            });
        }

        // Highlighted active region
        double rx = cw * preset.ColStart / preset.ColCount;
        double ry = ch * preset.RowStart / preset.RowCount;
        double rw = cw * (preset.ColEnd - preset.ColStart) / preset.ColCount;
        double rh = ch * (preset.RowEnd - preset.RowStart) / preset.RowCount;

        var activeRect = new Rectangle
        {
            Width = Math.Max(2, rw - 2),
            Height = Math.Max(2, rh - 2),
            RadiusX = 1.5,
            RadiusY = 1.5,
            Fill = (Brush)FindResource("PrimaryBrush")
        };
        Canvas.SetLeft(activeRect, rx + 1);
        Canvas.SetTop(activeRect, ry + 1);
        canvas.Children.Add(activeRect);

        outer.Child = canvas;
        return outer;
    }

    private void OnSplitHotkeyChanged(SplitPresetId presetId, HotkeyBinding? binding)
    {
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.Current.SplitHotkeys[presetId] = binding;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnSplitValidationFeedback(string message, bool isError)
    {
        ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, message, isError);
    }

    private void OnRestoreDefaultSplitsClick(object sender, RoutedEventArgs e)
    {
        SaveStatusText.Text = "저장 중...";
        var defaults = SplitPresets.CreateDefaultHotkeys();
        var usedByZones = _controller.ConfigService.Current.CustomZones
            .Where(z => z.Hotkey is not null)
            .Select(z => z.Hotkey!.GetCanonicalSignature())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (id, defBinding) in defaults)
        {
            if (defBinding is not null && usedByZones.Contains(defBinding.GetCanonicalSignature()))
            {
                // Keep split default clean by clearing conflicting zone hotkey or skipping
                _controller.ConfigService.Current.SplitHotkeys[id] = defBinding;
                foreach (var z in _controller.ConfigService.Current.CustomZones)
                {
                    if (z.Hotkey is not null && z.Hotkey.GetCanonicalSignature() == defBinding.GetCanonicalSignature())
                        z.Hotkey = null;
                }
            }
            else
            {
                _controller.ConfigService.Current.SplitHotkeys[id] = defBinding;
            }
        }

        _controller.NotifyConfigMutated(reconcileHotkeys: true);
        ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, "13종 기본 분할 단축키를 기본값으로 복원했습니다.", isError: false);
    }

    private void OnClearAllSplitsClick(object sender, RoutedEventArgs e)
    {
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.Current.SplitHotkeys = SplitPresets.CreateEmptyHotkeys();
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
        ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, "기본 분할 단축키를 모두 비웠습니다.", isError: false);
    }

    private void OnDismissQuickStartClick(object sender, RoutedEventArgs e)
    {
        _controller.ConfigService.Current.General.HasDismissedQuickStart = true;
        QuickStartBanner.Visibility = Visibility.Collapsed;
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    // =========================================================================
    // TAB 2: 지정 영역 설정 (Preview + Compact Form + Drag-Reorder List)
    // =========================================================================

    private CustomZone? GetSelectedZone() =>
        _controller.ConfigService.Current.CustomZones
            .FirstOrDefault(z => string.Equals(z.Id, _selectedZoneId, StringComparison.Ordinal));

    private MonitorSnapshot GetSelectedPreviewMonitor()
    {
        int idx = PreviewMonitorCombo.SelectedIndex;
        if (idx >= 0 && idx < _monitors.Count)
            return _monitors[idx];
        return _monitors[0];
    }

    private void RebuildSavedZonesList()
    {
        SavedZonesListPanel.Children.Clear();
        var zones = _controller.ConfigService.Current.CustomZones
            .OrderBy(z => z.Order)
            .ToList();

        if (zones.Count == 0)
        {
            SavedZonesListPanel.Children.Add(new TextBlock
            {
                Text = "저장된 지정 영역이 없습니다.\n상단의 '+ 영역 추가'를 눌러 추가해 보세요.",
                FontSize = 12,
                Foreground = (Brush)FindResource("Ink48Brush"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(8, 28, 8, 8)
            });
            return;
        }

        for (int i = 0; i < zones.Count; i++)
        {
            zones[i].Order = i;
            SavedZonesListPanel.Children.Add(BuildSavedZoneItemCard(zones[i], i));
        }
    }

    private Border BuildSavedZoneItemCard(CustomZone zone, int displayIndex)
    {
        bool isSelected = string.Equals(zone.Id, _selectedZoneId, StringComparison.Ordinal);

        var card = new Border
        {
            Tag = zone.Id,
            Background = isSelected ? (Brush)FindResource("PrimaryTintBrush") : (Brush)FindResource("CanvasBrush"),
            BorderBrush = isSelected ? (Brush)FindResource("PrimaryBrush") : (Brush)FindResource("HairlineBrush"),
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            AllowDrop = true
        };

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Drag grip (⋮⋮)
        var grip = new TextBlock
        {
            Text = "⋮⋮",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA8)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.SizeAll
        };
        Grid.SetColumn(grip, 0);
        outerGrid.Children.Add(grip);

        var body = new StackPanel();
        Grid.SetColumn(body, 1);

        // Line 1: #Order badge + Zone Name (NO coordinates, NO arrows)
        var line1 = new StackPanel { Orientation = Orientation.Horizontal };
        var numBadge = new Border
        {
            Background = isSelected ? (Brush)FindResource("PrimaryBrush") : (Brush)FindResource("ParchmentBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        numBadge.Child = new TextBlock
        {
            Text = $"#{displayIndex + 1}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = isSelected ? Brushes.White : (Brush)FindResource("Ink48Brush")
        };
        line1.Children.Add(numBadge);
        line1.Children.Add(new TextBlock
        {
            Text = zone.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("InkBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 140,
            VerticalAlignment = VerticalAlignment.Center
        });
        body.Children.Add(line1);

        // Line 2: Hotkey badge ('단축키 미지정' when null) + 스냅 / 스냅 꺼짐
        var line2 = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bool hasConflict = _controller.HotkeyService.GetZoneState(zone.Id) == HotkeyRegistrationState.ConflictExternal;
        var hotkeyPill = new Border
        {
            Background = hasConflict ? (Brush)FindResource("WarnBgBrush") : (Brush)FindResource("ParchmentBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        hotkeyPill.Child = new TextBlock
        {
            Text = zone.Hotkey is null
                ? "단축키 미지정"
                : (hasConflict ? $"⚠ {zone.Hotkey.ToDisplayString()}" : zone.Hotkey.ToDisplayString()),
            FontSize = 11.5,
            Foreground = hasConflict
                ? (Brush)FindResource("WarnBrush")
                : (zone.Hotkey is null ? (Brush)FindResource("Ink48Brush") : (Brush)FindResource("Ink80Brush")),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(hotkeyPill, 0);
        line2.Children.Add(hotkeyPill);

        var snapText = new TextBlock
        {
            Text = zone.EnableDragSnap ? "스냅" : "스냅 꺼짐",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = zone.EnableDragSnap ? (Brush)FindResource("PrimaryBrush") : (Brush)FindResource("Ink48Brush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        Grid.SetColumn(snapText, 1);
        line2.Children.Add(snapText);

        body.Children.Add(line2);
        outerGrid.Children.Add(body);
        card.Child = outerGrid;

        // Selection + Drag-and-drop reordering handlers
        card.PreviewMouseLeftButtonDown += (s, e) =>
        {
            _dragStartPoint = e.GetPosition(null);
            _dragCandidateZoneId = zone.Id;
            if (!string.Equals(_selectedZoneId, zone.Id, StringComparison.Ordinal))
            {
                _selectedZoneId = zone.Id;
                SyncAllUiFromState();
            }
        };

        card.PreviewMouseMove += (s, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidateZoneId != zone.Id)
                return;

            Vector diff = _dragStartPoint - e.GetPosition(null);
            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                var data = new DataObject(ZoneDragFormat, zone.Id);
                DragDrop.DoDragDrop(card, data, DragDropEffects.Move);
                _dragCandidateZoneId = null;
                ClearDragDropVisualHighlights();
            }
        };

        card.DragOver += (s, e) =>
        {
            if (!e.Data.GetDataPresent(ZoneDragFormat))
            {
                e.Effects = DragDropEffects.None;
                return;
            }
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            HighlightDropTarget(card, e.GetPosition(card).Y < card.ActualHeight / 2.0);
        };

        card.DragLeave += (_, _) => ClearDragDropVisualHighlights();

        card.Drop += (s, e) =>
        {
            ClearDragDropVisualHighlights();
            if (!e.Data.GetDataPresent(ZoneDragFormat)) return;

            string? sourceId = e.Data.GetData(ZoneDragFormat) as string;
            if (string.IsNullOrEmpty(sourceId) || sourceId == zone.Id)
                return;

            bool insertBefore = e.GetPosition(card).Y < card.ActualHeight / 2.0;
            ReorderZone(sourceId, zone.Id, insertBefore);
            e.Handled = true;
        };

        return card;
    }

    private void HighlightDropTarget(Border targetCard, bool topHalf)
    {
        ClearDragDropVisualHighlights();
        var primary = (Brush)FindResource("PrimaryBrush");
        targetCard.BorderBrush = primary;
        targetCard.BorderThickness = topHalf
            ? new Thickness(1, 3, 1, 1)
            : new Thickness(1, 1, 1, 3);
    }

    private void ClearDragDropVisualHighlights()
    {
        foreach (UIElement child in SavedZonesListPanel.Children)
        {
            if (child is Border b && b.Tag is string id)
            {
                bool isSel = string.Equals(id, _selectedZoneId, StringComparison.Ordinal);
                b.BorderBrush = isSel ? (Brush)FindResource("PrimaryBrush") : (Brush)FindResource("HairlineBrush");
                b.BorderThickness = new Thickness(isSel ? 1.5 : 1);
            }
        }
    }

    private void ReorderZone(string sourceId, string targetId, bool insertBefore)
    {
        var list = _controller.ConfigService.Current.CustomZones.OrderBy(z => z.Order).ToList();
        var src = list.FirstOrDefault(z => z.Id == sourceId);
        if (src is null) return;

        list.Remove(src);
        int targetIdx = list.FindIndex(z => z.Id == targetId);
        if (targetIdx < 0)
            list.Add(src);
        else
            list.Insert(insertBefore ? targetIdx : Math.Min(list.Count, targetIdx + 1), src);

        for (int i = 0; i < list.Count; i++)
            list[i].Order = i;

        _controller.ConfigService.Current.CustomZones = list;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void LoadSelectedZoneIntoEditor()
    {
        var zone = GetSelectedZone();
        bool hasZone = zone is not null;

        ZoneEditorCard.IsEnabled = hasZone;
        DuplicateZoneButton.IsEnabled = hasZone;
        DeleteZoneButton.IsEnabled = hasZone;

        if (zone is null)
        {
            ZoneNameBox.Text = string.Empty;
            ZoneXBox.Text = string.Empty;
            ZoneYBox.Text = string.Empty;
            ZoneWBox.Text = string.Empty;
            ZoneHBox.Text = string.Empty;
            ZoneHotkeyRecorder.Binding = null;
            ZoneHotkeyRecorder.IsExternalConflict = false;
            ZoneSnapToggle.IsChecked = false;
            return;
        }

        ZoneNameBox.Text = zone.Name;
        UnitPercentRadio.IsChecked = zone.Unit == ZoneUnit.Percentage;
        UnitDipRadio.IsChecked = zone.Unit == ZoneUnit.Dip;
        ZoneXBox.Text = FormatNumeric(zone.X);
        ZoneYBox.Text = FormatNumeric(zone.Y);
        ZoneWBox.Text = FormatNumeric(zone.Width);
        ZoneHBox.Text = FormatNumeric(zone.Height);
        ZoneHotkeyRecorder.Binding = zone.Hotkey;
        ZoneHotkeyRecorder.IsExternalConflict = _controller.HotkeyService.GetZoneState(zone.Id) == HotkeyRegistrationState.ConflictExternal;
        ZoneSnapToggle.IsChecked = zone.EnableDragSnap;
    }

    private void RenderZonePreview()
    {
        ZonePreviewCanvas.Children.Clear();
        double cw = ZonePreviewCanvas.ActualWidth;
        double ch = ZonePreviewCanvas.ActualHeight;
        if (cw < 20 || ch < 20 || _monitors.Count == 0)
            return;

        var monitor = GetSelectedPreviewMonitor();
        var work = monitor.WorkArea;
        if (work.IsEmpty)
            return;

        var zones = _controller.ConfigService.Current.CustomZones
            .OrderByDescending(z => z.Order) // Draw lower-priority first so higher-priority stays visible
            .ToList();

        CustomZone? selectedZone = null;
        ComputedZoneRect? selectedComputed = null;

        foreach (var zone in zones)
        {
            var computed = LayoutMath.ComputeCustomZoneRect(monitor, zone);
            bool isSel = string.Equals(zone.Id, _selectedZoneId, StringComparison.Ordinal);
            if (isSel)
            {
                selectedZone = zone;
                selectedComputed = computed;
                continue; // Draw selected zone on top
            }
            DrawPreviewZoneElement(zone, computed.Rect, work, cw, ch, isSelected: false);
        }

        if (selectedZone is not null && selectedComputed is not null)
        {
            DrawPreviewZoneElement(selectedZone, selectedComputed.Value.Rect, work, cw, ch, isSelected: true);
            var r = selectedComputed.Value.Rect;
            PreviewPixelSummaryText.Text =
                $"적용 크기 ({monitor.ShortResolutionLabel}): 위치 {r.Left}, {r.Top} · 크기 {r.Width} × {r.Height} px";
            PreviewClampedBadge.Visibility = selectedComputed.Value.WasClampedToMonitor
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            PreviewPixelSummaryText.Text = $"기준 모니터 ({monitor.ShortResolutionLabel}): 지정 영역을 추가해 주세요.";
            PreviewClampedBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void DrawPreviewZoneElement(
        CustomZone zone,
        PixelRect rect,
        PixelRect work,
        double canvasW,
        double canvasH,
        bool isSelected)
    {
        double rx = (rect.Left - work.Left) * canvasW / work.Width;
        double ry = (rect.Top - work.Top) * canvasH / work.Height;
        double rw = Math.Max(14, rect.Width * canvasW / work.Width);
        double rh = Math.Max(14, rect.Height * canvasH / work.Height);

        var border = new Border
        {
            Tag = zone.Id,
            Width = rw,
            Height = rh,
            CornerRadius = new CornerRadius(6),
            Background = isSelected
                ? (Brush)FindResource("PrimaryTintStrongBrush")
                : new SolidColorBrush(Color.FromArgb(0x0D, 0x1D, 0x1D, 0x1F)),
            BorderBrush = isSelected
                ? (Brush)FindResource("PrimaryBrush")
                : new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC2)),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Cursor = Cursors.Hand,
            Padding = new Thickness(6, 4, 6, 4)
        };

        var grid = new Grid();
        var title = new TextBlock
        {
            Text = $"#{zone.Order + 1} {zone.Name}",
            FontSize = 11.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = isSelected ? (Brush)FindResource("PrimaryBrush") : (Brush)FindResource("Ink48Brush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        grid.Children.Add(title);

        if (isSelected && rw >= 85 && rh >= 42)
        {
            var sizeBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                BorderBrush = (Brush)FindResource("HairlineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            sizeBadge.Child = new TextBlock
            {
                Text = $"{rect.Width}×{rect.Height} px",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("PrimaryBrush")
            };
            grid.Children.Add(sizeBadge);
        }

        border.Child = grid;
        Canvas.SetLeft(border, rx);
        Canvas.SetTop(border, ry);
        ZonePreviewCanvas.Children.Add(border);

        // v1.1: Render 8 crisp resize handles on the selected zone inside preview
        if (isSelected)
        {
            var zoneDipRect = new Rect(rx, ry, rw, rh);
            var primaryBrush = (Brush)FindResource("PrimaryBrush");
            foreach (var (handle, pt) in GetPreviewHandlePoints(zoneDipRect))
            {
                var dot = new Border
                {
                    Width = PreviewHandleSize,
                    Height = PreviewHandleSize,
                    CornerRadius = new CornerRadius(2.5),
                    Background = Brushes.White,
                    BorderBrush = primaryBrush,
                    BorderThickness = new Thickness(1.5),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(dot, pt.X - PreviewHandleSize / 2.0);
                Canvas.SetTop(dot, pt.Y - PreviewHandleSize / 2.0);
                ZonePreviewCanvas.Children.Add(dot);
            }
        }
    }

    private void OnPreviewCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(ZonePreviewCanvas);
        double cw = ZonePreviewCanvas.ActualWidth;
        double ch = ZonePreviewCanvas.ActualHeight;
        if (cw <= 0 || ch <= 0 || _monitors.Count == 0) return;

        var monitor = GetSelectedPreviewMonitor();
        var work = monitor.WorkArea;
        if (work.IsEmpty) return;

        // 1. Check 8 resize handles on the currently selected zone first
        var currentSel = GetSelectedZone();
        if (currentSel is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(monitor, currentSel).Rect;
            var selDip = PixelToPreviewCanvasRect(selRect, work, cw, ch);
            var handle = HitTestPreviewHandle(pos, selDip);
            if (handle != ZoneDragHandle.None)
            {
                StartPreviewDrag(currentSel, selRect, handle, pos, monitor);
                e.Handled = true;
                return;
            }
        }

        // 2. Hit-test zones at cursor (inner-protection + Order priority)
        int px = work.Left + LayoutMath.RoundAway(pos.X * work.Width / cw);
        int py = work.Top + LayoutMath.RoundAway(pos.Y * work.Height / ch);

        var allZones = _controller.ConfigService.Current.CustomZones;
        var candidates = allZones
            .Select(z => (Zone: z, Rect: LayoutMath.ComputeCustomZoneRect(monitor, z).Rect))
            .Where(item => item.Rect.Contains(px, py))
            .ToList();

        if (candidates.Count == 0) return;

        var inner = candidates
            .Where(c => !candidates.Any(other => other.Zone.Id != c.Zone.Id && c.Rect.StrictlyContains(other.Rect)))
            .ToList();
        var pool = inner.Count > 0 ? inner : candidates;
        var picked = pool.OrderBy(p => p.Zone.Order).First();

        if (!string.Equals(_selectedZoneId, picked.Zone.Id, StringComparison.Ordinal))
        {
            _selectedZoneId = picked.Zone.Id;
            SyncAllUiFromState();
        }

        // Immediately start move drag + live spotlight on the selected zone
        StartPreviewDrag(picked.Zone, picked.Rect, ZoneDragHandle.Move, pos, monitor);
        e.Handled = true;
    }

    private void OnPreviewCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(ZonePreviewCanvas);
        double cw = ZonePreviewCanvas.ActualWidth;
        double ch = ZonePreviewCanvas.ActualHeight;
        if (cw <= 0 || ch <= 0 || _monitors.Count == 0) return;

        var monitor = GetSelectedPreviewMonitor();
        var work = monitor.WorkArea;
        if (work.IsEmpty) return;

        if (_previewDragHandle == ZoneDragHandle.None)
        {
            UpdatePreviewHoverCursor(pos, monitor, cw, ch);
            return;
        }

        var zone = GetSelectedZone();
        if (zone is null)
        {
            EndPreviewDrag(commit: false);
            return;
        }

        int dxPx = LayoutMath.RoundAway((pos.X - _previewDragStartCanvasPt.X) * work.Width / cw);
        int dyPx = LayoutMath.RoundAway((pos.Y - _previewDragStartCanvasPt.Y) * work.Height / ch);

        if (!_previewDragMutated && Math.Abs(dxPx) < 2 && Math.Abs(dyPx) < 2)
            return;

        _previewDragMutated = true;

        var updatedPx = LayoutMath.ApplyInteractiveDrag(
            _previewDragInitialPxRect,
            _previewDragHandle,
            dxPx,
            dyPx,
            work,
            monitor.ScaleX,
            monitor.ScaleY,
            zone.Unit);

        // Hold Shift inside miniature preview for magnetic snapping to 1/4, 1/3, 1/2 & sibling edges
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var siblings = _controller.ConfigService.Current.CustomZones
                .Where(z => z.Id != zone.Id)
                .Select(z => LayoutMath.ComputeCustomZoneRect(monitor, z).Rect)
                .ToList();
            updatedPx = LayoutMath.SnapToMagneticGuides(updatedPx, _previewDragHandle, work, siblings, thresholdPx: 20);
        }

        var coords = LayoutMath.PixelRectToZoneCoordinates(updatedPx, monitor, zone.Unit);
        zone.X = coords.X;
        zone.Y = coords.Y;
        zone.Width = coords.Width;
        zone.Height = coords.Height;

        _suppressUiEvents = true;
        ZoneXBox.Text = FormatNumeric(zone.X);
        ZoneYBox.Text = FormatNumeric(zone.Y);
        ZoneWBox.Text = FormatNumeric(zone.Width);
        ZoneHBox.Text = FormatNumeric(zone.Height);
        _suppressUiEvents = false;

        RenderZonePreview();

        // Real-screen spotlight cutout right behind MainWindow!
        var liveRect = LayoutMath.ComputeCustomZoneRect(monitor, zone).Rect;
        nint mainHwnd = new WindowInteropHelper(this).Handle;
        _controller.OverlayManager.ShowSpotlight(monitor, zone, liveRect, mainHwnd);
    }

    private void OnPreviewCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_previewDragHandle != ZoneDragHandle.None)
        {
            EndPreviewDrag(commit: true);
            e.Handled = true;
        }
    }

    private void OnPreviewCanvasLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_previewDragHandle != ZoneDragHandle.None)
            EndPreviewDrag(commit: true);
    }

    private void StartPreviewDrag(
        CustomZone zone,
        PixelRect initialRect,
        ZoneDragHandle handle,
        Point startCanvasPt,
        MonitorSnapshot monitor)
    {
        _previewDragHandle = handle;
        _previewDragStartCanvasPt = startCanvasPt;
        _previewDragInitialPxRect = initialRect;
        _previewDragInitialCoords = new ZoneCoordinates(zone.X, zone.Y, zone.Width, zone.Height);
        _previewDragMutated = false;

        ZonePreviewCanvas.CaptureMouse();

        // Show live spotlight immediately on press so user sees exact screen coverage right away
        nint mainHwnd = new WindowInteropHelper(this).Handle;
        _controller.OverlayManager.ShowSpotlight(monitor, zone, initialRect, mainHwnd);
    }

    private void EndPreviewDrag(bool commit)
    {
        if (_previewDragHandle == ZoneDragHandle.None)
            return;

        _previewDragHandle = ZoneDragHandle.None;
        if (ZonePreviewCanvas.IsMouseCaptured)
            ZonePreviewCanvas.ReleaseMouseCapture();

        // Immediately hide & shrink spotlight overlay back to 1x1
        _controller.OverlayManager.HideAll();

        var zone = GetSelectedZone();
        if (zone is not null && _previewDragMutated)
        {
            if (!commit)
            {
                zone.X = _previewDragInitialCoords.X;
                zone.Y = _previewDragInitialCoords.Y;
                zone.Width = _previewDragInitialCoords.Width;
                zone.Height = _previewDragInitialCoords.Height;
                SyncAllUiFromState();
            }
            else
            {
                SaveStatusText.Text = "저장 중...";
                _controller.ConfigService.RequestSave();
                RebuildSavedZonesList();
                RenderZonePreview();
            }
        }

        _previewDragMutated = false;
    }

    private void UpdatePreviewHoverCursor(Point pos, MonitorSnapshot monitor, double cw, double ch)
    {
        var currentSel = GetSelectedZone();
        if (currentSel is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(monitor, currentSel).Rect;
            var selDip = PixelToPreviewCanvasRect(selRect, monitor.WorkArea, cw, ch);
            var h = HitTestPreviewHandle(pos, selDip);
            if (h != ZoneDragHandle.None)
            {
                ZonePreviewCanvas.Cursor = h switch
                {
                    ZoneDragHandle.TopLeft or ZoneDragHandle.BottomRight => Cursors.SizeNWSE,
                    ZoneDragHandle.TopRight or ZoneDragHandle.BottomLeft => Cursors.SizeNESW,
                    ZoneDragHandle.Top or ZoneDragHandle.Bottom => Cursors.SizeNS,
                    ZoneDragHandle.Left or ZoneDragHandle.Right => Cursors.SizeWE,
                    _ => Cursors.SizeAll
                };
                return;
            }
            if (selDip.Contains(pos))
            {
                ZonePreviewCanvas.Cursor = Cursors.SizeAll;
                return;
            }
        }

        ZonePreviewCanvas.Cursor = Cursors.Arrow;
    }

    private static Rect PixelToPreviewCanvasRect(PixelRect rect, PixelRect work, double cw, double ch) =>
        new(
            (rect.Left - work.Left) * cw / work.Width,
            (rect.Top - work.Top) * ch / work.Height,
            Math.Max(14, rect.Width * cw / work.Width),
            Math.Max(14, rect.Height * ch / work.Height));

    private static (ZoneDragHandle Handle, Point Center)[] GetPreviewHandlePoints(Rect r) =>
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

    private static ZoneDragHandle HitTestPreviewHandle(Point pos, Rect zoneDipRect)
    {
        foreach (var (handle, pt) in GetPreviewHandlePoints(zoneDipRect))
        {
            if (Math.Abs(pos.X - pt.X) <= PreviewHandleHitRadius &&
                Math.Abs(pos.Y - pt.Y) <= PreviewHandleHitRadius)
            {
                return handle;
            }
        }
        return ZoneDragHandle.None;
    }

    private void OnCaptureWindowClick(object sender, RoutedEventArgs e)
    {
        var openWindows = _controller.WindowCapture.GetCapturableWindows();
        var menu = new ContextMenu
        {
            PlacementTarget = CaptureWindowButton,
            Placement = PlacementMode.Bottom
        };

        if (openWindows.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "캡처할 수 있는 열린 외부 창이 없습니다", IsEnabled = false });
        }
        else
        {
            foreach (var winInfo in openWindows)
            {
                var item = new MenuItem { Header = winInfo.MenuLabel };
                var captured = winInfo;
                item.Click += (_, _) => ApplyCapturedWindow(captured);
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }

    private void ApplyCapturedWindow(CapturedWindowInfo info)
    {
        var preferredUnit = GetSelectedZone()?.Unit ?? ZoneUnit.Percentage;
        var zones = _controller.ConfigService.Current.CustomZones;
        var newZone = WindowCaptureService.CreateZoneFromWindow(info, preferredUnit, zones.Count);
        zones.Add(newZone);
        _selectedZoneId = newZone.Id;

        // Switch preview monitor dropdown to the captured window's monitor if found
        int monIdx = -1;
        for (int i = 0; i < _monitors.Count; i++)
        {
            if (_monitors[i].Handle == info.Monitor.Handle)
            {
                monIdx = i;
                break;
            }
        }
        if (monIdx >= 0)
        {
            _suppressUiEvents = true;
            PreviewMonitorCombo.SelectedIndex = monIdx;
            _suppressUiEvents = false;
        }

        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText,
            $"'{newZone.Name}'을(를) 현재 창 크기({info.VisibleBounds.Width}×{info.VisibleBounds.Height} px)로 캡처했습니다.",
            isError: false);
    }

    private void OnOpenVisualEditorClick(object sender, RoutedEventArgs e)
    {
        EndPreviewDrag(commit: true);

        var targetMonitor = GetSelectedPreviewMonitor();
        var preferredUnit = GetSelectedZone()?.Unit ?? ZoneUnit.Percentage;
        var editor = new VisualZoneEditorWindow(
            targetMonitor,
            _controller.ConfigService.Current.CustomZones,
            _selectedZoneId,
            preferredUnit);

        // Temporarily hide MainWindow so user has a completely unobstructed view of the real desktop
        Hide();
        bool? applied;
        try
        {
            applied = editor.ShowDialog();
        }
        finally
        {
            Show();
            Activate();
        }

        if (applied == true)
        {
            _controller.ConfigService.Current.CustomZones = editor.EditedZones.ToList();
            _selectedZoneId = editor.SelectedZoneId;
            SaveStatusText.Text = "저장 중...";
            _controller.NotifyConfigMutated(reconcileHotkeys: true);
            ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, "화면 비주얼 편집 결과를 적용했습니다.", isError: false);
        }
    }

    private void OnAddZoneClick(object sender, RoutedEventArgs e)
    {
        var zones = _controller.ConfigService.Current.CustomZones;
        int nextOrder = zones.Count;
        var newZone = new CustomZone
        {
            Id = $"zone-{Guid.NewGuid():N}"[..17],
            Name = $"새 지정 영역 {nextOrder + 1}",
            Order = nextOrder,
            Unit = ZoneUnit.Percentage,
            X = Math.Min(30, 10 + (nextOrder % 4) * 5),
            Y = Math.Min(25, 8 + (nextOrder % 4) * 4),
            Width = 60,
            Height = 75,
            EnableDragSnap = true,
            AccentColor = CustomZone.DefaultAccentColor,
            Hotkey = null
        };

        zones.Add(newZone);
        _selectedZoneId = newZone.Id;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
        ZoneNameBox.Focus();
        ZoneNameBox.SelectAll();
    }

    private void OnDuplicateZoneClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedZone();
        if (selected is null) return;

        var zones = _controller.ConfigService.Current.CustomZones;
        var clone = selected.Clone(
            newId: $"zone-{Guid.NewGuid():N}"[..17],
            newName: $"{selected.Name} 복사본",
            clearHotkey: true);
        clone.Order = zones.Count;
        zones.Add(clone);

        _selectedZoneId = clone.Id;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnDeleteZoneClick(object sender, RoutedEventArgs e) => DeleteSelectedZone();

    private void DeleteSelectedZone()
    {
        var selected = GetSelectedZone();
        if (selected is null) return;

        var zones = _controller.ConfigService.Current.CustomZones.OrderBy(z => z.Order).ToList();
        int idx = zones.FindIndex(z => z.Id == selected.Id);
        if (idx < 0) return;

        zones.RemoveAt(idx);
        for (int i = 0; i < zones.Count; i++)
            zones[i].Order = i;

        _controller.ConfigService.Current.CustomZones = zones;
        _selectedZoneId = zones.Count > 0 ? zones[Math.Min(idx, zones.Count - 1)].Id : null;

        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnZoneFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var zone = GetSelectedZone();
        if (zone is null) return;

        zone.Name = string.IsNullOrWhiteSpace(ZoneNameBox.Text) ? "이름 없는 영역" : ZoneNameBox.Text.Trim();

        if (TryParseDouble(ZoneXBox.Text, out double x)) zone.X = x;
        if (TryParseDouble(ZoneYBox.Text, out double y)) zone.Y = y;
        if (TryParseDouble(ZoneWBox.Text, out double w)) zone.Width = w;
        if (TryParseDouble(ZoneHBox.Text, out double h)) zone.Height = h;

        SaveStatusText.Text = "저장 중...";
        RebuildSavedZonesList();
        RenderZonePreview();
        _controller.ConfigService.RequestSave();
    }

    private void OnZoneNumericLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var zone = GetSelectedZone();
        if (zone is null) return;

        // Normalize bounds gently on blur
        if (zone.Unit == ZoneUnit.Percentage)
        {
            zone.Width = Math.Clamp(zone.Width, 5, 100);
            zone.Height = Math.Clamp(zone.Height, 5, 100);
            zone.X = Math.Clamp(zone.X, 0, 100 - zone.Width);
            zone.Y = Math.Clamp(zone.Y, 0, 100 - zone.Height);
        }
        else
        {
            zone.Width = Math.Clamp(zone.Width, LayoutMath.MinDipDimension, 16000);
            zone.Height = Math.Clamp(zone.Height, LayoutMath.MinDipDimension, 16000);
            zone.X = Math.Clamp(zone.X, 0, 16000);
            zone.Y = Math.Clamp(zone.Y, 0, 16000);
        }

        _suppressUiEvents = true;
        ZoneXBox.Text = FormatNumeric(zone.X);
        ZoneYBox.Text = FormatNumeric(zone.Y);
        ZoneWBox.Text = FormatNumeric(zone.Width);
        ZoneHBox.Text = FormatNumeric(zone.Height);
        _suppressUiEvents = false;

        RenderZonePreview();
        _controller.ConfigService.RequestSave();
    }

    private void OnZoneUnitChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var zone = GetSelectedZone();
        if (zone is null) return;

        var newUnit = UnitDipRadio.IsChecked == true ? ZoneUnit.Dip : ZoneUnit.Percentage;
        if (zone.Unit == newUnit) return;

        // Convert coordinates cleanly using selected reference monitor
        var monitor = GetSelectedPreviewMonitor();
        var currentPx = LayoutMath.ComputeCustomZoneRect(monitor, zone).Rect;
        var work = monitor.WorkArea;

        zone.Unit = newUnit;
        if (newUnit == ZoneUnit.Dip)
        {
            zone.X = Math.Round((currentPx.Left - work.Left) / monitor.ScaleX, 0);
            zone.Y = Math.Round((currentPx.Top - work.Top) / monitor.ScaleY, 0);
            zone.Width = Math.Max(LayoutMath.MinDipDimension, Math.Round(currentPx.Width / monitor.ScaleX, 0));
            zone.Height = Math.Max(LayoutMath.MinDipDimension, Math.Round(currentPx.Height / monitor.ScaleY, 0));
        }
        else
        {
            zone.X = Math.Round((currentPx.Left - work.Left) * 100.0 / work.Width, 1);
            zone.Y = Math.Round((currentPx.Top - work.Top) * 100.0 / work.Height, 1);
            zone.Width = Math.Clamp(Math.Round(currentPx.Width * 100.0 / work.Width, 1), 5, 100);
            zone.Height = Math.Clamp(Math.Round(currentPx.Height * 100.0 / work.Height, 1), 5, 100);
        }

        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnZoneHotkeyChanged(HotkeyBinding? binding)
    {
        var zone = GetSelectedZone();
        if (zone is null) return;
        SaveStatusText.Text = "저장 중...";
        zone.Hotkey = binding;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnClearZoneHotkeyClick(object sender, RoutedEventArgs e)
    {
        var zone = GetSelectedZone();
        if (zone is null) return;
        SaveStatusText.Text = "저장 중...";
        zone.Hotkey = null;
        ZoneHotkeyRecorder.Binding = null;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnZoneSnapToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var zone = GetSelectedZone();
        if (zone is null) return;
        SaveStatusText.Text = "저장 중...";
        zone.EnableDragSnap = ZoneSnapToggle.IsChecked == true;
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnZoneValidationFeedback(string message, bool isError)
    {
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, message, isError);
    }

    private void OnPreviewMonitorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents)
            RenderZonePreview();
    }

    private void OnPreviewCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RenderZonePreview();

    // =========================================================================
    // TAB 3: 일반 설정 & Shared Controls
    // =========================================================================

    private void OnSnapToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool isChecked = sender is CheckBox cb && cb.IsChecked == true;
        SaveStatusText.Text = "저장 중...";
        _controller.SetShiftDragSnapEnabled(isChecked, fromUserToggle: true);
    }

    private void OnSidebarPrivilegeClick(object sender, RoutedEventArgs e) => SelectTab(2);

    private void OnRestartAsAdminClick(object sender, RoutedEventArgs e)
    {
        var res = _controller.RestartAsAdministrator();
        if (!res.Launched && !res.WasUserCancelled && !string.IsNullOrEmpty(res.ErrorMessage))
        {
            StartupFeedbackText.Text = res.ErrorMessage;
            StartupFeedbackText.Visibility = Visibility.Visible;
        }
    }

    private void OnStartupModeClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;

        StartupMode desired =
            StartupAdminRadio.IsChecked == true ? StartupMode.AdminTaskScheduler :
            StartupUserRadio.IsChecked == true ? StartupMode.CurrentUserRegistry :
            StartupMode.None;

        var res = _controller.ChangeStartupMode(desired);
        if (!res.Success)
        {
            StartupFeedbackText.Text = res.WasUserCancelled
                ? "관리자 권한 승인이 취소되어 기존 설정을 유지했습니다."
                : (res.ErrorMessage ?? "자동 시작 설정 변경에 실패했습니다.");
            StartupFeedbackText.Visibility = Visibility.Visible;
        }
        else
        {
            StartupFeedbackText.Visibility = Visibility.Collapsed;
        }
    }

    // =========================================================================
    // Navigation, Keyboard Shortcuts & Window Chrome
    // =========================================================================

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (SplitsTabView is null || ZonesTabView is null || GeneralTabView is null)
            return;

        SplitsTabView.Visibility = NavSplits.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ZonesTabView.Visibility = NavZones.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        GeneralTabView.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavZones.IsChecked == true)
        {
            Dispatcher.BeginInvoke(RenderZonePreview);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _previewDragHandle != ZoneDragHandle.None)
        {
            e.Handled = true;
            EndPreviewDrag(commit: false);
            return;
        }

        if (e.Key != Key.Delete || NavZones.IsChecked != true)
            return;

        // Guard: NEVER delete a zone while editing a TextBox or recording a Hotkey!
        if (Keyboard.FocusedElement is TextBox or HotkeyRecorderControl)
            return;

        if (ZoneHotkeyRecorder.IsRecording)
            return;

        e.Handled = true;
        DeleteSelectedZone();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseToTrayClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        MaxRestoreButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        OuterFrame.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
    }

    private void OnControllerStateChanged() => Dispatcher.BeginInvoke(SyncAllUiFromState);

    private void OnConfigSaved() => Dispatcher.BeginInvoke(() => SaveStatusText.Text = "자동 저장됨");

    private void RefreshHotkeyConflictStates() => Dispatcher.BeginInvoke(SyncAllUiFromState);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        EndPreviewDrag(commit: true);
        _controller.OverlayManager.HideAll();
        _controller.StateChanged -= OnControllerStateChanged;
        _controller.ConfigSaved -= OnConfigSaved;
        _controller.HotkeyService.RegistrationsUpdated -= RefreshHotkeyConflictStates;
    }

    private void ShowBanner(Border banner, TextBlock text, string message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            banner.Visibility = Visibility.Collapsed;
            return;
        }

        banner.Visibility = Visibility.Visible;
        text.Text = message;
        if (isError)
        {
            banner.Background = (Brush)FindResource("DangerBgBrush");
            banner.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xC9, 0x34, 0x2B));
            text.Foreground = (Brush)FindResource("DangerBrush");
        }
        else
        {
            banner.Background = (Brush)FindResource("WarnBgBrush");
            banner.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x9A, 0x67, 0x00));
            text.Foreground = (Brush)FindResource("WarnBrush");
        }
    }

    private static string FormatNumeric(double val) =>
        Math.Abs(val - Math.Round(val)) < 0.001
            ? Math.Round(val).ToString("0", CultureInfo.InvariantCulture)
            : val.ToString("0.#", CultureInfo.InvariantCulture);

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
