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
using Microsoft.Win32;

namespace Keytile.App.Views;

public partial class MainWindow : Window
{
    private sealed record LayoutDropdownItem(string Id, string DisplayText, bool IsAddAction = false)
    {
        public override string ToString() => DisplayText;
    }

    private sealed record TemplateDropdownItem(string Id, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private sealed record MonitorDropdownItem(string? DeviceName, int MonitorIndex, string DisplayText, bool IsAllMonitors)
    {
        public override string ToString() => DisplayText;
    }

    private static readonly IReadOnlyList<TemplateDropdownItem> TemplateDropdownItems =
    [
        new(LayoutTemplates.CustomId, "직접 설정"),
        new(LayoutTemplates.HalfSplitId, "기본 2분할"),
        new(LayoutTemplates.ThirdSplitId, "기본 3분할"),
        new(LayoutTemplates.QuarterSplitId, "기본 4분할")
    ];

    private const string ZoneDragFormat = "Keytile.CustomZoneId";

    private readonly AppController _controller;
    private readonly Dictionary<SplitPresetId, HotkeyRecorderControl> _splitRecorders = [];
    private readonly Dictionary<UtilityActionId, HotkeyRecorderControl> _utilityRecorders = [];
    private readonly Dictionary<string, (string DisplayName, ImageSource? Icon)> _excludedChipMetaCache = new(StringComparer.OrdinalIgnoreCase);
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
    private SplitPresetId? _previewDragInitialPresetHint;
    private bool _previewDragMutated;
    private const long ComboDoubleClickThresholdMs = 450;
    private bool _profileRenameCancelling;
    private bool _layoutRenameCancelling;
    private long _lastProfileComboClickTick;
    private long _lastLayoutComboClickTick;
    private long _profileRenameStartedTick;
    private long _layoutRenameStartedTick;

    public MainWindow(AppController controller)
    {
        InitializeComponent();
        _controller = controller;

        _controller.StateChanged += OnControllerStateChanged;
        _controller.ConfigSaved += OnConfigSaved;
        _controller.HotkeyService.RegistrationsUpdated += RefreshHotkeyConflictStates;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += OnWindowClosed;
        Deactivated += (_, _) => EndPreviewDrag(commit: true);
        StateChanged += OnWindowStateChanged;

        ZoneHotkeyRecorder.CustomValidator = (candidate, win) =>
            ValidateWithExternalWinHotKeyHint(candidate, () =>
                HotkeyValidator.ValidateWithDuplicates(
                    candidate,
                    _controller.ConfigService.Current,
                    excludeZoneId: _selectedZoneId,
                    winKeyPressed: win,
                    targetLayoutId: GetActiveLayout().Id));
        ZoneHotkeyRecorder.HotkeyChanged += OnZoneHotkeyChanged;
        ZoneHotkeyRecorder.ValidationFeedback += OnZoneValidationFeedback;

        LayoutSwitchHotkeyRecorder.CustomValidator = (candidate, win) =>
            ValidateWithExternalWinHotKeyHint(candidate, () =>
                HotkeyValidator.ValidateWithDuplicates(
                    candidate,
                    _controller.ConfigService.Current,
                    winKeyPressed: win,
                    excludeLayoutSwitchId: GetActiveLayout().Id));
        LayoutSwitchHotkeyRecorder.HotkeyChanged += OnLayoutSwitchHotkeyChanged;
        LayoutSwitchHotkeyRecorder.ValidationFeedback += OnZoneValidationFeedback;

        // Register with handledEventsToo: true because WPF ComboBox's class handler handles the 2nd click when closing its popup!
        ProfileCombo.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(OnProfileComboPreviewMouseDown),
            handledEventsToo: true);
        LayoutCombo.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(OnLayoutComboPreviewMouseDown),
            handledEventsToo: true);

        TemplateCombo.ItemsSource = TemplateDropdownItems;
        BuildSplitPresetGroups();
        BuildUtilityActionCards();
        RefreshMonitors();
        _controller.RefreshWinHotKeyScanSync();
        SyncAllUiFromState();
        _controller.InstalledAppSearch.WarmUpAsync();
    }

    public bool IsRecordingHotkey =>
        _splitRecorders.Values.Any(r => r.IsRecording) ||
        _utilityRecorders.Values.Any(r => r.IsRecording) ||
        ZoneHotkeyRecorder.IsRecording ||
        LayoutSwitchHotkeyRecorder.IsRecording;

    public void NotifyExternalOrExistingHotkeyDuringRecord()
    {
        Dispatcher.BeginInvoke(() =>
        {
            const string msg = "이미 Keytile에 등록된 단축키입니다. 기존 단축키를 먼저 해제하거나 다른 조합을 눌러주세요.";
            if (NavZones.IsChecked == true)
                ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, msg, isError: true);
            else
                ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, msg, isError: true);
        });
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
        string? prevDeviceName = (PreviewMonitorCombo.SelectedItem as MonitorDropdownItem)?.DeviceName;
        var monitorItems = new List<MonitorDropdownItem>(_monitors.Count + 1)
        {
            new(null, 0, "모든 모니터 (기본)", IsAllMonitors: true)
        };
        for (int i = 0; i < _monitors.Count; i++)
        {
            monitorItems.Add(new MonitorDropdownItem(
                _monitors[i].DeviceName,
                i,
                _monitors[i].DisplayLabelWithOrientation,
                IsAllMonitors: false));
        }

        PreviewMonitorCombo.ItemsSource = monitorItems;
        int restoredIdx = !string.IsNullOrEmpty(prevDeviceName)
            ? monitorItems.FindIndex(item => !item.IsAllMonitors && string.Equals(item.DeviceName, prevDeviceName, StringComparison.OrdinalIgnoreCase))
            : 0;
        PreviewMonitorCombo.SelectedIndex = restoredIdx >= 0 ? restoredIdx : 0;
        _suppressUiEvents = false;

        UpdatePreviewAspectBox();
        UpdateMonitorBindingUi();
        RenderZonePreview();
    }

    private void SyncAllUiFromState()
    {
        _suppressUiEvents = true;
        try
        {
            var cfg = _controller.ConfigService.Current;
            var activeProfile = cfg.GetActiveProfile();
            var displayedLayout = GetActiveLayout();
            var whkScan = _controller.LastWinHotKeyScan;
            bool checkWhk = cfg.General.EnableWinHotKeyConflictCheck;

            // Sidebar & General status
            SidebarModeText.Text = _controller.IsElevated ? "관리자 모드" : "일반 모드";
            if (_controller.IsElevated)
            {
                SidebarModeBadge.SetResourceReference(Border.BackgroundProperty, "PrimaryTintBrush");
                SidebarModeText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
            }
            else
            {
                SidebarModeBadge.SetResourceReference(Border.BackgroundProperty, "ParchmentBrush");
                SidebarModeText.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            }

            SidebarSnapToggle.IsChecked = cfg.General.EnableShiftDragSnapBeta;
            GeneralSnapToggle.IsChecked = cfg.General.EnableShiftDragSnapBeta;

            // Tab 1: Profiles dropdown (with '+ 새 설정 추가' at bottom), WinHotKey banner, quick-start, splits & utilities
            var profileItems = cfg.ShortcutProfiles.Select(p => p.Name).ToList();
            profileItems.Add("+ 새 설정 추가");
            ProfileCombo.ItemsSource = profileItems;
            int activeProfileIndex = cfg.ShortcutProfiles.FindIndex(p => p.Id == activeProfile.Id);
            ProfileCombo.SelectedIndex = activeProfileIndex >= 0 ? activeProfileIndex : 0;
            DeleteProfileButton.IsEnabled = cfg.ShortcutProfiles.Count > 1;

            if (checkWhk && whkScan.HasConflicts)
            {
                WinHotKeyConflictBanner.Visibility = Visibility.Visible;
                WinHotKeyConflictBannerText.Text =
                    $"⚠ WinHotKey에 등록된 단축키와 {whkScan.Conflicts.Count}건이 겹칩니다. (실행 여부와 무관하게 자동 감지됨)";
            }
            else
            {
                WinHotKeyConflictBanner.Visibility = Visibility.Collapsed;
            }

            QuickStartBanner.Visibility = cfg.General.HasDismissedQuickStart
                ? Visibility.Collapsed
                : Visibility.Visible;

            foreach (var (presetId, recorder) in _splitRecorders)
            {
                activeProfile.SplitHotkeys.TryGetValue(presetId, out var binding);
                recorder.Binding = binding;
                ApplyConflictVisual(recorder, _controller.HotkeyService.GetSplitState(presetId), binding, checkWhk, whkScan);
            }

            foreach (var (utilId, recorder) in _utilityRecorders)
            {
                activeProfile.UtilityHotkeys.TryGetValue(utilId, out var binding);
                recorder.Binding = binding;
                ApplyConflictVisual(recorder, _controller.HotkeyService.GetUtilityState(utilId), binding, checkWhk, whkScan);
            }

            SplitCycleToggle.IsChecked = cfg.General.EnableSplitCycle;

            // Tab 2: Multi-layout sets dropdown (ONLY editable layouts + '+ 새 레이아웃 추가')
            var layoutItems = new List<LayoutDropdownItem>();
            foreach (var lay in cfg.LayoutSets)
                layoutItems.Add(new LayoutDropdownItem(lay.Id, $"{lay.Name} ({lay.Zones.Count}칸)", IsAddAction: false));
            layoutItems.Add(new LayoutDropdownItem("__add__", "+ 새 레이아웃 추가", IsAddAction: true));

            LayoutCombo.ItemsSource = layoutItems;
            int displayedLayoutIndex = layoutItems.FindIndex(x => string.Equals(x.Id, displayedLayout.Id, StringComparison.Ordinal));
            LayoutCombo.SelectedIndex = displayedLayoutIndex >= 0 ? displayedLayoutIndex : 0;

            DeleteLayoutButton.IsEnabled = cfg.LayoutSets.Count > 1;
            ZonesListFooterText.Text = "드래그로 순서 변경 · Delete로 삭제";

            // Row 1 Template Combo syncs to the displayed layout's current structure
            string matchedTemplateId = LayoutTemplates.DetectMatchingTemplateId(displayedLayout.Zones);
            int templateIdx = -1;
            for (int i = 0; i < TemplateDropdownItems.Count; i++)
            {
                if (string.Equals(TemplateDropdownItems[i].Id, matchedTemplateId, StringComparison.Ordinal))
                {
                    templateIdx = i;
                    break;
                }
            }
            TemplateCombo.SelectedIndex = templateIdx >= 0 ? templateIdx : 0;

            var switchHk = cfg.GetLayoutSwitchHotkey(displayedLayout.Id);
            LayoutSwitchHotkeyRecorder.Binding = switchHk;
            ApplyConflictVisual(
                LayoutSwitchHotkeyRecorder,
                _controller.HotkeyService.GetLayoutSwitchState(displayedLayout.Id),
                switchHk,
                checkWhk,
                whkScan);
            ClearLayoutSwitchHotkeyButton.IsEnabled = switchHk is not null;

            if (_selectedZoneId is null || !displayedLayout.Zones.Any(z => z.Id == _selectedZoneId))
            {
                _selectedZoneId = displayedLayout.Zones.OrderBy(z => z.Order).FirstOrDefault()?.Id;
            }

            UpdateMonitorBindingUi();
            RebuildSavedZonesList();
            LoadSelectedZoneIntoEditor();
            RenderZonePreview();

            // Tab 3: Snap UX options (auto-collapse when Snap toggle is OFF!)
            SnapUxOptionsPanel.Visibility = cfg.General.EnableShiftDragSnapBeta
                ? Visibility.Visible
                : Visibility.Collapsed;
            SnapTargetPerMonitorRadio.IsChecked = cfg.General.SnapTarget == SnapTargetMode.PerMonitorLayout;
            SnapTargetFixedRadio.IsChecked = cfg.General.SnapTarget == SnapTargetMode.ActiveLayoutFixed;
            SnapModeHoldRadio.IsChecked = cfg.General.SnapMode == SnapActivationMode.HoldShift;
            SnapModeToggleRadio.IsChecked = cfg.General.SnapMode == SnapActivationMode.ToggleShiftTap;
            SnapNearestCheck.IsChecked = cfg.General.SnapToNearestZone;
            SnapMergeCheck.IsChecked = cfg.General.EnableAdjacentZoneMerge;

            // Tab 3: WinHotKey conflict detection card
            WinHotKeyCheckToggle.IsChecked = checkWhk;
            if (whkScan.IsConfigFound)
            {
                WinHotKeyStatusText.Text = $"연동됨 ({whkScan.ActiveExternalItemCount}개 단축키)";
                WinHotKeyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
                WinHotKeyStatusBadge.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
            }
            else
            {
                WinHotKeyStatusText.Text = "미설치";
                WinHotKeyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
                WinHotKeyStatusBadge.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
            }

            if (checkWhk && whkScan.HasConflicts)
            {
                WinHotKeyViewConflictsButton.Visibility = Visibility.Visible;
                WinHotKeyViewConflictsButton.Content = $"충돌 확인 ({whkScan.Conflicts.Count}건)";
            }
            else
            {
                WinHotKeyViewConflictsButton.Visibility = Visibility.Collapsed;
            }

            // Tab 3: Theme, Gap/Margin Sliders, OSD, Excluded Apps
            ThemeSystemRadio.IsChecked = cfg.General.Theme == ThemePreference.System;
            ThemeLightRadio.IsChecked = cfg.General.Theme == ThemePreference.Light;
            ThemeDarkRadio.IsChecked = cfg.General.Theme == ThemePreference.Dark;

            WindowGapSlider.Value = cfg.General.WindowGapPx;
            WindowGapValueText.Text = $"{cfg.General.WindowGapPx} px";
            ScreenMarginSlider.Value = cfg.General.ScreenMarginPx;
            ScreenMarginValueText.Text = $"{cfg.General.ScreenMarginPx} px";
            OsdToastToggle.IsChecked = cfg.General.EnableOsdToast;
            RebuildExcludedAppChips();

            // Tab 3: Privilege & Startup
            GeneralModeStatusText.Text = _controller.IsElevated ? "관리자 모드로 실행 중" : "일반 모드";
            RestartAsAdminButton.IsEnabled = !_controller.IsElevated;
            RestartAsAdminButton.Content = _controller.IsElevated ? "관리자 모드 활성" : "관리자 모드로 재시작";
            InstallPathStatusText.Text = _controller.ProtectedPath.Reason;

            StartupNoneRadio.IsChecked = cfg.General.StartupMode == StartupMode.None;
            StartupUserRadio.IsChecked = cfg.General.StartupMode == StartupMode.CurrentUserRegistry;
            StartupAdminRadio.IsChecked = cfg.General.StartupMode == StartupMode.AdminTaskScheduler;

            StartupAdminRadio.IsEnabled = _controller.ProtectedPath.IsProtected;
            StartupAdminSubtitle.Text = _controller.ProtectedPath.IsProtected
                ? "작업 스케줄러 실행"
                : "보호 경로 설치 시";
            StartupAdminRadio.ToolTip = _controller.ProtectedPath.IsProtected
                ? "작업 스케줄러를 통해 로그인 시 관리자 권한 창까지 바로 제어합니다."
                : _controller.ProtectedPath.Reason;

            // Tab 3: Auto-Update (GitHub Releases)
            string currentVerLabel = $"v{UpdateService.FormatVersion(_controller.UpdateService.CurrentVersion)}";
            TitleVersionText.Text = currentVerLabel;
            UpdateCurrentVersionText.Text = currentVerLabel;
            AutoUpdateCheckToggle.IsChecked = cfg.General.EnableAutoUpdateCheck;
            SyncUpdateCardUi();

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
    // TAB 1: Profiles, 13 Split Presets & 5 Utility Actions
    // =========================================================================

    private void BuildSplitPresetGroups()
    {
        SplitGroupsContainer.Children.Clear();
        _splitRecorders.Clear();

        foreach (var group in SplitPresets.All.GroupBy(p => p.Group))
        {
            var groupCard = new Border
            {
                Style = (Style)FindResource("GroupCardStyle"),
                Margin = new Thickness(0, 0, 0, 12)
            };

            var stack = new StackPanel();
            var title = new TextBlock
            {
                Text = group.First().GroupTitle,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(2, 0, 0, 10)
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            stack.Children.Add(title);

            var grid = new UniformGrid { Columns = 2 };
            foreach (var preset in group)
                grid.Children.Add(BuildSplitPresetCard(preset));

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

        var schematic = CreateMiniSplitSchematic(preset);
        schematic.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(schematic, 0);
        row.Children.Add(schematic);

        var label = new TextBlock
        {
            Text = preset.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        var recorder = new HotkeyRecorderControl
        {
            MinWidth = 138,
            EmptyPlaceholder = "단축키 미지정",
            Margin = new Thickness(6, 0, 4, 0),
            CustomValidator = (candidate, win) => ValidateWithExternalWinHotKeyHint(candidate, () =>
                HotkeyValidator.ValidateWithDuplicates(
                    candidate,
                    _controller.ConfigService.Current,
                    excludeSplit: preset.Id,
                    winKeyPressed: win))
        };
        recorder.HotkeyChanged += binding => OnSplitHotkeyChanged(preset.Id, binding);
        recorder.ValidationFeedback += OnSplitValidationFeedback;
        _splitRecorders[preset.Id] = recorder;
        Grid.SetColumn(recorder, 2);
        row.Children.Add(recorder);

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

    private void BuildUtilityActionCards()
    {
        UtilityActionsGrid.Children.Clear();
        _utilityRecorders.Clear();

        foreach (var util in UtilityActions.All)
        {
            var card = new Border
            {
                Style = (Style)FindResource("WhiteCardStyle"),
                Margin = new Thickness(4),
                Padding = new Thickness(10, 8, 8, 8),
                ToolTip = util.Description
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // v1.2.1: Matching 30x20 mini schematic icon for visual harmony with the 13 split cards
            var icon = CreateMiniUtilitySchematic(util.Id);
            icon.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var label = new TextBlock
            {
                Text = util.DisplayName,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var recorder = new HotkeyRecorderControl
            {
                MinWidth = 132,
                EmptyPlaceholder = "단축키 미지정",
                Margin = new Thickness(6, 0, 4, 0),
                CustomValidator = (candidate, win) => ValidateWithExternalWinHotKeyHint(candidate, () =>
                    HotkeyValidator.ValidateWithDuplicates(
                        candidate,
                        _controller.ConfigService.Current,
                        excludeUtility: util.Id,
                        winKeyPressed: win))
            };
            var actionId = util.Id;
            recorder.HotkeyChanged += binding => OnUtilityHotkeyChanged(actionId, binding);
            recorder.ValidationFeedback += OnSplitValidationFeedback;
            _utilityRecorders[util.Id] = recorder;
            Grid.SetColumn(recorder, 2);
            row.Children.Add(recorder);

            var clearBtn = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("ClearIconButtonStyle"),
                ToolTip = "단축키 해제"
            };
            clearBtn.Click += (_, _) => OnUtilityHotkeyChanged(actionId, null);
            Grid.SetColumn(clearBtn, 3);
            row.Children.Add(clearBtn);

            card.Child = row;
            UtilityActionsGrid.Children.Add(card);
        }
    }

    private FrameworkElement CreateMiniUtilitySchematic(UtilityActionId actionId)
    {
        const double w = 30;
        const double h = 20;

        var outer = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(3.5),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        outer.SetResourceReference(Border.BackgroundProperty, "ParchmentBrush");
        outer.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");

        var canvas = new Canvas { Width = w - 2, Height = h - 2 };
        double cw = w - 2;
        double ch = h - 2;

        switch (actionId)
        {
            case UtilityActionId.MaximizeToggle:
            {
                var box = new Rectangle { Width = cw - 4, Height = ch - 4, RadiusX = 1.5, RadiusY = 1.5 };
                box.SetResourceReference(Shape.FillProperty, "PrimaryBrush");
                Canvas.SetLeft(box, 2);
                Canvas.SetTop(box, 2);
                canvas.Children.Add(box);
                break;
            }
            case UtilityActionId.CenterWindow:
            {
                var box = new Rectangle { Width = cw * 0.52, Height = ch * 0.56, RadiusX = 1.5, RadiusY = 1.5 };
                box.SetResourceReference(Shape.FillProperty, "PrimaryBrush");
                Canvas.SetLeft(box, (cw - box.Width) / 2.0);
                Canvas.SetTop(box, (ch - box.Height) / 2.0);
                canvas.Children.Add(box);
                break;
            }
            case UtilityActionId.UndoPlacement:
            {
                var path = new Path
                {
                    Data = Geometry.Parse("M 10 6 L 6 9.5 L 10 13 M 7 9.5 H 16 C 19.5 9.5 21 11.2 21 13.5 C 21 15 19.8 15.8 18 15.8"),
                    StrokeThickness = 1.7,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                path.SetResourceReference(Shape.StrokeProperty, "PrimaryBrush");
                canvas.Children.Add(path);
                break;
            }
            case UtilityActionId.MoveToPreviousMonitor:
            case UtilityActionId.MoveToNextMonitor:
            {
                bool toRight = actionId == UtilityActionId.MoveToNextMonitor;
                var leftMon = new Rectangle { Width = 10, Height = 12, RadiusX = 1.2, RadiusY = 1.2 };
                var rightMon = new Rectangle { Width = 10, Height = 12, RadiusX = 1.2, RadiusY = 1.2 };
                leftMon.SetResourceReference(Shape.FillProperty, toRight ? "HairlineBrush" : "PrimaryBrush");
                rightMon.SetResourceReference(Shape.FillProperty, toRight ? "PrimaryBrush" : "HairlineBrush");
                Canvas.SetLeft(leftMon, 2.5);
                Canvas.SetTop(leftMon, 3);
                Canvas.SetLeft(rightMon, 15.5);
                Canvas.SetTop(rightMon, 3);
                canvas.Children.Add(leftMon);
                canvas.Children.Add(rightMon);

                var arrow = new Path
                {
                    Data = Geometry.Parse(toRight ? "M 11 9 H 17 M 15 7 L 17 9 L 15 11" : "M 17 9 H 11 M 13 7 L 11 9 L 13 11"),
                    StrokeThickness = 1.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                arrow.SetResourceReference(Shape.StrokeProperty, "InkBrush");
                canvas.Children.Add(arrow);
                break;
            }
        }

        outer.Child = canvas;
        return outer;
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
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        outer.SetResourceReference(Border.BackgroundProperty, "ParchmentBrush");
        outer.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");

        var canvas = new Canvas { Width = w - 2, Height = h - 2 };
        double cw = w - 2;
        double ch = h - 2;

        for (int c = 1; c < preset.ColCount; c++)
        {
            double x = cw * c / preset.ColCount;
            var line = new Line { X1 = x, Y1 = 0, X2 = x, Y2 = ch, StrokeThickness = 0.8 };
            line.SetResourceReference(Shape.StrokeProperty, "HairlineBrush");
            canvas.Children.Add(line);
        }
        for (int r = 1; r < preset.RowCount; r++)
        {
            double y = ch * r / preset.RowCount;
            var line = new Line { X1 = 0, Y1 = y, X2 = cw, Y2 = y, StrokeThickness = 0.8 };
            line.SetResourceReference(Shape.StrokeProperty, "HairlineBrush");
            canvas.Children.Add(line);
        }

        double rx = cw * preset.ColStart / preset.ColCount;
        double ry = ch * preset.RowStart / preset.RowCount;
        double rw = cw * (preset.ColEnd - preset.ColStart) / preset.ColCount;
        double rh = ch * (preset.RowEnd - preset.RowStart) / preset.RowCount;

        var activeRect = new Rectangle
        {
            Width = Math.Max(2, rw - 2),
            Height = Math.Max(2, rh - 2),
            RadiusX = 1.5,
            RadiusY = 1.5
        };
        activeRect.SetResourceReference(Shape.FillProperty, "PrimaryBrush");
        Canvas.SetLeft(activeRect, rx + 1);
        Canvas.SetTop(activeRect, ry + 1);
        canvas.Children.Add(activeRect);

        outer.Child = canvas;
        return outer;
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        int idx = ProfileCombo.SelectedIndex;
        var profiles = _controller.ConfigService.Current.ShortcutProfiles;

        // Bottom dropdown item: "+ 새 설정 추가"
        if (idx == profiles.Count)
        {
            ExitProfileRenameMode();
            int nextNum = profiles.Count + 1;
            SaveStatusText.Text = "저장 중...";
            var created = _controller.AddProfile($"설정 {nextNum}", empty: false);
            ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, $"'{created.Name}' 프로필을 추가했습니다. 드롭다운을 더블클릭해 이름을 바꿀 수 있어요.", isError: false);
            return;
        }

        if (idx >= 0 && idx < profiles.Count)
        {
            SaveStatusText.Text = "저장 중...";
            _controller.SwitchProfile(profiles[idx].Id, showToast: false);
        }
    }

    private static bool IsClickOnComboBoxHeader(ComboBox combo, MouseButtonEventArgs e)
    {
        var cur = e.OriginalSource as DependencyObject;
        while (cur is not null)
        {
            if (cur is ComboBoxItem)
                return false;
            if (ReferenceEquals(cur, combo))
                break;

            cur = cur is Visual
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }

        var pos = e.GetPosition(combo);
        return pos.X >= 0 && pos.X <= combo.ActualWidth &&
               pos.Y >= 0 && pos.Y <= combo.ActualHeight;
    }

    private static bool TryDetectComboHeaderDoubleClick(ComboBox combo, MouseButtonEventArgs e, ref long lastClickTick)
    {
        if (!IsClickOnComboBoxHeader(combo, e))
        {
            lastClickTick = 0;
            return false;
        }

        long now = Environment.TickCount64;
        if (e.ClickCount >= 2 || (lastClickTick > 0 && now - lastClickTick <= ComboDoubleClickThresholdMs))
        {
            lastClickTick = 0;
            e.Handled = true;
            combo.IsDropDownOpen = false;
            Mouse.Capture(null);
            return true;
        }

        // Only arm double-click timer on the initial open click, not on a slow closing click
        lastClickTick = (!e.Handled && !combo.IsDropDownOpen) ? now : 0;
        return false;
    }

    private void OnProfileComboPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (TryDetectComboHeaderDoubleClick(ProfileCombo, e, ref _lastProfileComboClickTick))
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, BeginProfileRename);
        }
    }

    private void BeginProfileRename()
    {
        _profileRenameCancelling = false;
        _profileRenameStartedTick = Environment.TickCount64;
        var active = _controller.ConfigService.Current.GetActiveProfile();
        ProfileRenameBox.Text = active.Name;
        ProfileCombo.Visibility = Visibility.Collapsed;
        ProfileRenameBox.Visibility = Visibility.Visible;
        ProfileRenameBox.Focus();
        Keyboard.Focus(ProfileRenameBox);
        ProfileRenameBox.SelectAll();
    }

    private void CommitProfileRename()
    {
        if (ProfileRenameBox.Visibility != Visibility.Visible)
            return;

        var active = _controller.ConfigService.Current.GetActiveProfile();
        string nextName = ProfileRenameBox.Text.Trim();
        ExitProfileRenameMode();

        if (string.IsNullOrWhiteSpace(nextName) || string.Equals(nextName, active.Name, StringComparison.Ordinal))
            return;

        SaveStatusText.Text = "저장 중...";
        if (_controller.RenameProfile(active.Id, nextName))
            ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, $"프로필 이름을 '{nextName}'(으)로 변경했습니다.", isError: false);
    }

    private void OnProfileRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitProfileRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _profileRenameCancelling = true;
            ExitProfileRenameMode();
        }
    }

    private void OnProfileRenameBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ProfileRenameBox.Visibility != Visibility.Visible)
            return;
        if (Environment.TickCount64 - _profileRenameStartedTick < 120)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (ProfileRenameBox.Visibility == Visibility.Visible)
                {
                    ProfileRenameBox.Focus();
                    Keyboard.Focus(ProfileRenameBox);
                    ProfileRenameBox.SelectAll();
                }
            });
            return;
        }
        if (_profileRenameCancelling)
        {
            _profileRenameCancelling = false;
            return;
        }
        CommitProfileRename();
    }

    private void ExitProfileRenameMode()
    {
        ProfileRenameBox.Visibility = Visibility.Collapsed;
        ProfileCombo.Visibility = Visibility.Visible;
    }

    private void OnDeleteProfileClick(object sender, RoutedEventArgs e)
    {
        ExitProfileRenameMode();
        var cfg = _controller.ConfigService.Current;
        var active = cfg.GetActiveProfile();

        if (!cfg.General.SuppressProfileDeleteWarning)
        {
            var confirm = new ConfirmDialog(
                title: "설정 프로필 삭제",
                message: $"현재 단축키 프로필('{active.Name}')을(를) 삭제합니다.\n삭제된 프로필은 되돌릴 수 없습니다. 계속하시겠습니까?",
                confirmLabel: "설정 삭제",
                showDontAskAgain: true)
            {
                Owner = this
            };

            if (confirm.ShowDialog() != true)
                return;

            if (confirm.DontAskAgainChecked)
                cfg.General.SuppressProfileDeleteWarning = true;
        }

        SaveStatusText.Text = "저장 중...";
        if (_controller.DeleteProfile(active.Id))
            ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, $"'{active.Name}' 프로필을 삭제했습니다.", isError: false);
    }

    private void OnDismissSplitsFeedbackClick(object sender, RoutedEventArgs e) =>
        SplitsFeedbackBanner.Visibility = Visibility.Collapsed;

    private void OnSplitHotkeyChanged(SplitPresetId presetId, HotkeyBinding? binding)
    {
        SaveStatusText.Text = "저장 중...";
        var profile = _controller.ConfigService.Current.GetActiveProfile();
        profile.SplitHotkeys[presetId] = binding;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnUtilityHotkeyChanged(UtilityActionId actionId, HotkeyBinding? binding)
    {
        SaveStatusText.Text = "저장 중...";
        var profile = _controller.ConfigService.Current.GetActiveProfile();
        profile.UtilityHotkeys[actionId] = binding;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnSplitCycleToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.Current.General.EnableSplitCycle = SplitCycleToggle.IsChecked == true;
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnSplitValidationFeedback(string message, bool isError) =>
        ShowBanner(SplitsFeedbackBanner, SplitsFeedbackText, message, isError);

    private void OnRestoreDefaultSplitsClick(object sender, RoutedEventArgs e)
    {
        SaveStatusText.Text = "저장 중...";
        var profile = _controller.ConfigService.Current.GetActiveProfile();
        var defaults = SplitPresets.CreateDefaultHotkeys();
        var defaultSigs = defaults.Values
            .Where(b => b is not null)
            .Select(b => b!.GetCanonicalSignature())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (id, defBinding) in defaults)
            profile.SplitHotkeys[id] = defBinding;

        // Clear any colliding utility, layout switch, or zone bindings so defaults register cleanly
        foreach (var utilKey in profile.UtilityHotkeys.Keys.ToList())
        {
            var b = profile.UtilityHotkeys[utilKey];
            if (b is not null && defaultSigs.Contains(b.GetCanonicalSignature()))
                profile.UtilityHotkeys[utilKey] = null;
        }
        var cfg = _controller.ConfigService.Current;
        foreach (var lay in cfg.LayoutSets)
        {
            if (lay.SwitchHotkey is not null && defaultSigs.Contains(lay.SwitchHotkey.GetCanonicalSignature()))
                lay.SwitchHotkey = null;
            foreach (var z in lay.Zones)
            {
                if (z.Hotkey is not null && defaultSigs.Contains(z.Hotkey.GetCanonicalSignature()))
                    z.Hotkey = null;
            }
        }
        foreach (var tplId in cfg.BuiltInTemplateHotkeys.Keys.ToList())
        {
            var hk = cfg.BuiltInTemplateHotkeys[tplId];
            if (hk is not null && defaultSigs.Contains(hk.GetCanonicalSignature()))
                cfg.BuiltInTemplateHotkeys.Remove(tplId);
        }

        _controller.NotifyConfigMutated(reconcileHotkeys: true);
        ShowBackupFeedback($"'{profile.Name}'의 13종 기본 분할 단축키를 기본값으로 복원했습니다.", isError: false);
    }

    private void OnResetAllSplitsClick(object sender, RoutedEventArgs e)
    {
        var profile = _controller.ConfigService.Current.GetActiveProfile();
        var confirm = new ConfirmDialog(
            title: "단축키 초기화",
            message: $"현재 프로필('{profile.Name}')에 설정된 모든 기본 분할 및 유틸리티 단축키가 지워집니다.\n정말 초기화하시겠습니까?",
            confirmLabel: "초기화")
        {
            Owner = this
        };

        if (confirm.ShowDialog() != true)
            return;

        SaveStatusText.Text = "저장 중...";
        profile.SplitHotkeys = SplitPresets.CreateEmptyHotkeys();
        profile.UtilityHotkeys = UtilityActions.CreateEmptyHotkeys();
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
        ShowBackupFeedback($"'{profile.Name}'의 모든 분할·유틸 단축키를 초기화했습니다.", isError: false);
    }

    private void ShowBackupFeedback(string message, bool isError)
    {
        BackupFeedbackText.Text = message;
        BackupFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "OkBrush");
        BackupFeedbackText.Visibility = Visibility.Visible;
    }

    private void OnDismissQuickStartClick(object sender, RoutedEventArgs e)
    {
        _controller.ConfigService.Current.General.HasDismissedQuickStart = true;
        QuickStartBanner.Visibility = Visibility.Collapsed;
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    // =========================================================================
    // TAB 2: 레이아웃 · 지정 영역 (v1.3 Multi-Layout Sets + Templates + Monitor Binding)
    // =========================================================================

    private bool IsViewingSpecificMonitor() =>
        PreviewMonitorCombo?.SelectedItem is MonitorDropdownItem item && !item.IsAllMonitors;

    private LayoutSet GetActiveLayout()
    {
        var cfg = _controller.ConfigService.Current;
        if (IsViewingSpecificMonitor())
        {
            var mon = GetSelectedPreviewMonitor();
            return cfg.ResolveLayoutForMonitor(mon);
        }
        return cfg.GetActiveLayout();
    }

    private CustomZone? GetSelectedZone() =>
        GetActiveLayout().Zones
            .FirstOrDefault(z => string.Equals(z.Id, _selectedZoneId, StringComparison.Ordinal));

    private MonitorSnapshot GetSelectedPreviewMonitor()
    {
        if (PreviewMonitorCombo?.SelectedItem is MonitorDropdownItem item &&
            !item.IsAllMonitors &&
            item.MonitorIndex >= 0 &&
            item.MonitorIndex < _monitors.Count)
        {
            return _monitors[item.MonitorIndex];
        }

        return _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors[0];
    }

    private HotkeyValidationResult ValidateWithExternalWinHotKeyHint(
        HotkeyBinding candidate,
        Func<HotkeyValidationResult> baseValidate)
    {
        var result = baseValidate();
        if (!result.IsValid)
            return result;

        if (_controller.ConfigService.Current.General.EnableWinHotKeyConflictCheck)
        {
            var ext = _controller.LastWinHotKeyScan.FindExternalMatch(candidate);
            if (ext is not null)
            {
                return HotkeyValidationResult.Valid(
                    $"⚠ WinHotKey의 '{ext.DisplayName}' 항목과 겹치는 단축키입니다.");
            }
        }

        return result;
    }

    private static void ApplyConflictVisual(
        HotkeyRecorderControl recorder,
        HotkeyRegistrationState osState,
        HotkeyBinding? binding,
        bool checkWinHotKey,
        WinHotKeyScanResult whkScan)
    {
        var whkMatch = checkWinHotKey ? whkScan.FindExternalMatch(binding) : null;
        bool osConflict = osState == HotkeyRegistrationState.ConflictExternal;
        recorder.IsExternalConflict = osConflict || whkMatch is not null;
        recorder.ConflictDetailTooltip = whkMatch is not null
            ? $"WinHotKey의 '{whkMatch.DisplayName}' 항목과 단축키가 겹칩니다. 클릭하여 다른 조합으로 변경해 주세요."
            : null;
    }

    private void UpdateMonitorBindingUi()
    {
        if (_monitors.Count == 0 || MonitorMappingSummaryText is null || ResetMonitorBindingButton is null)
            return;

        var cfg = _controller.ConfigService.Current;
        var displayedLayout = GetActiveLayout();

        if (!IsViewingSpecificMonitor())
        {
            ResetMonitorBindingButton.Visibility = Visibility.Collapsed;
            int customMonitorCount = cfg.MonitorLayoutBindings.Count;
            MonitorMappingSummaryText.Text = customMonitorCount > 0
                ? $"모든 모니터 공통 (개별 설정 {customMonitorCount}대)"
                : "모든 모니터 공통 적용";
            return;
        }

        var monitor = GetSelectedPreviewMonitor();
        bool hasExplicitBinding =
            cfg.MonitorLayoutBindings.TryGetValue(monitor.DeviceName, out string? boundId) &&
            !string.IsNullOrEmpty(boundId);

        ResetMonitorBindingButton.Visibility = hasExplicitBinding ? Visibility.Visible : Visibility.Collapsed;
        MonitorMappingSummaryText.Text = hasExplicitBinding
            ? $"모니터 {monitor.Index + 1} ({monitor.OrientationLabel}) 전용 → {displayedLayout.Name}"
            : $"모니터 {monitor.Index + 1} ({monitor.OrientationLabel}) → 공통 레이아웃 따름";
    }

    private void OnLayoutSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (LayoutCombo.SelectedItem is not LayoutDropdownItem item)
            return;

        bool specificMonitor = IsViewingSpecificMonitor();
        var selectedMonitor = GetSelectedPreviewMonitor();

        if (item.IsAddAction)
        {
            ExitLayoutRenameMode();
            int nextNum = _controller.ConfigService.Current.LayoutSets.Count + 1;
            SaveStatusText.Text = "저장 중...";
            var created = _controller.AddLayoutSet($"레이아웃 {nextNum}", activateGlobally: !specificMonitor);
            if (specificMonitor)
                _controller.SetMonitorLayoutBinding(selectedMonitor.DeviceName, created.Id);

            _selectedZoneId = created.Zones.FirstOrDefault()?.Id;
            string scopeHint = specificMonitor
                ? $"모니터 {selectedMonitor.Index + 1}에 '{created.Name}' 레이아웃을 새로 추가하고 지정했습니다."
                : $"'{created.Name}' 레이아웃을 추가했습니다. 드롭다운을 더블클릭해 이름을 바꿀 수 있어요.";
            ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, scopeHint, isError: false);
            return;
        }

        EndPreviewDrag(commit: true);
        ExitLayoutRenameMode();
        SaveStatusText.Text = "저장 중...";
        _selectedZoneId = null;

        if (specificMonitor)
        {
            _controller.SetMonitorLayoutBinding(selectedMonitor.DeviceName, item.Id);
            var targetLay = _controller.ConfigService.Current.FindLayoutById(item.Id);
            if (targetLay is not null)
            {
                ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText,
                    $"모니터 {selectedMonitor.Index + 1} ({selectedMonitor.OrientationLabel}) 스냅 레이아웃을 '{targetLay.Name}'(으)로 지정했습니다.",
                    isError: false);
            }
        }
        else
        {
            _controller.SwitchLayout(item.Id, showToast: false);
        }
    }

    private void OnTemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (TemplateCombo.SelectedItem is not TemplateDropdownItem item)
            return;

        if (string.Equals(item.Id, LayoutTemplates.CustomId, StringComparison.Ordinal))
            return;

        var layout = GetActiveLayout();
        var generated = LayoutTemplates.CreateZones(item.Id);
        if (generated.Count == 0)
            return;

        EndPreviewDrag(commit: false);
        layout.Zones = generated;
        _selectedZoneId = layout.Zones.FirstOrDefault()?.Id;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText,
            $"'{layout.Name}'에 '{item.DisplayText}' 템플릿을 적용했습니다. 모든 영역을 자유롭게 수정할 수 있어요.",
            isError: false);
    }

    private void OnLayoutComboPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (TryDetectComboHeaderDoubleClick(LayoutCombo, e, ref _lastLayoutComboClickTick))
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, BeginLayoutRename);
        }
    }

    private void BeginLayoutRename()
    {
        _layoutRenameCancelling = false;
        _layoutRenameStartedTick = Environment.TickCount64;
        var active = GetActiveLayout();

        LayoutRenameBox.Text = active.Name;
        LayoutCombo.Visibility = Visibility.Collapsed;
        LayoutRenameBox.Visibility = Visibility.Visible;
        LayoutRenameBox.Focus();
        Keyboard.Focus(LayoutRenameBox);
        LayoutRenameBox.SelectAll();
    }

    private void CommitLayoutRename()
    {
        if (LayoutRenameBox.Visibility != Visibility.Visible)
            return;

        var active = GetActiveLayout();
        string nextName = LayoutRenameBox.Text.Trim();
        ExitLayoutRenameMode();

        if (string.IsNullOrWhiteSpace(nextName) || string.Equals(nextName, active.Name, StringComparison.Ordinal))
            return;

        SaveStatusText.Text = "저장 중...";
        if (_controller.RenameLayoutSet(active.Id, nextName))
            ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, $"레이아웃 이름을 '{nextName}'(으)로 변경했습니다.", isError: false);
    }

    private void OnLayoutRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitLayoutRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _layoutRenameCancelling = true;
            ExitLayoutRenameMode();
        }
    }

    private void OnLayoutRenameBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (LayoutRenameBox.Visibility != Visibility.Visible)
            return;
        if (Environment.TickCount64 - _layoutRenameStartedTick < 120)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (LayoutRenameBox.Visibility == Visibility.Visible)
                {
                    LayoutRenameBox.Focus();
                    Keyboard.Focus(LayoutRenameBox);
                    LayoutRenameBox.SelectAll();
                }
            });
            return;
        }
        if (_layoutRenameCancelling)
        {
            _layoutRenameCancelling = false;
            return;
        }
        CommitLayoutRename();
    }

    private void ExitLayoutRenameMode()
    {
        LayoutRenameBox.Visibility = Visibility.Collapsed;
        LayoutCombo.Visibility = Visibility.Visible;
    }

    private void OnDeleteLayoutClick(object sender, RoutedEventArgs e)
    {
        ExitLayoutRenameMode();
        var cfg = _controller.ConfigService.Current;
        var active = GetActiveLayout();
        if (cfg.LayoutSets.Count <= 1)
            return;

        if (!cfg.General.SuppressLayoutDeleteWarning)
        {
            var confirm = new ConfirmDialog(
                title: "레이아웃 세트 삭제",
                message: $"현재 레이아웃('{active.Name}')과 포함된 {active.Zones.Count}개의 지정 영역을 삭제합니다.\n삭제된 레이아웃은 되돌릴 수 없습니다. 계속하시겠습니까?",
                confirmLabel: "삭제",
                showDontAskAgain: true)
            {
                Owner = this
            };

            if (confirm.ShowDialog() != true)
                return;

            if (confirm.DontAskAgainChecked)
                cfg.General.SuppressLayoutDeleteWarning = true;
        }

        EndPreviewDrag(commit: false);
        SaveStatusText.Text = "저장 중...";
        _selectedZoneId = null;
        if (_controller.DeleteLayoutSet(active.Id))
            ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, $"'{active.Name}' 레이아웃을 삭제했습니다.", isError: false);
    }

    private void OnResetMonitorBindingClick(object sender, RoutedEventArgs e)
    {
        if (!IsViewingSpecificMonitor()) return;
        var monitor = GetSelectedPreviewMonitor();
        SaveStatusText.Text = "저장 중...";
        _selectedZoneId = null;
        _controller.SetMonitorLayoutBinding(monitor.DeviceName, null);
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText,
            $"모니터 {monitor.Index + 1}이(가) 모든 모니터 공통 레이아웃을 따르도록 초기화했습니다.",
            isError: false);
    }

    private void OnLayoutSwitchHotkeyChanged(HotkeyBinding? binding)
    {
        var active = GetActiveLayout();
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.Current.SetLayoutSwitchHotkey(active.Id, binding);
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void OnClearLayoutSwitchHotkeyClick(object sender, RoutedEventArgs e)
    {
        var active = GetActiveLayout();
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.Current.SetLayoutSwitchHotkey(active.Id, null);
        LayoutSwitchHotkeyRecorder.Binding = null;
        _controller.NotifyConfigMutated(reconcileHotkeys: true);
    }

    private void RebuildSavedZonesList()
    {
        SavedZonesListPanel.Children.Clear();
        var activeLayout = GetActiveLayout();
        var zones = activeLayout.Zones
            .OrderBy(z => z.Order)
            .ToList();

        if (zones.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "저장된 지정 영역이 없습니다.\n상단의 '+ 영역 추가'를 눌러 추가해 보세요.",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(8, 28, 8, 8)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
            SavedZonesListPanel.Children.Add(empty);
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
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            AllowDrop = true
        };
        card.SetResourceReference(Border.BackgroundProperty, isSelected ? "PrimaryTintBrush" : "CanvasBrush");
        card.SetResourceReference(Border.BorderBrushProperty, isSelected ? "PrimaryBrush" : "HairlineBrush");

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var grip = new TextBlock
        {
            Text = "⋮⋮",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.SizeAll
        };
        grip.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
        Grid.SetColumn(grip, 0);
        outerGrid.Children.Add(grip);

        var body = new StackPanel();
        Grid.SetColumn(body, 1);

        var line1 = new StackPanel { Orientation = Orientation.Horizontal };
        var numBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        numBadge.SetResourceReference(Border.BackgroundProperty, isSelected ? "PrimaryBrush" : "ParchmentBrush");
        var numTb = new TextBlock
        {
            Text = $"#{displayIndex + 1}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        if (isSelected) numTb.Foreground = Brushes.White;
        else numTb.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
        numBadge.Child = numTb;
        line1.Children.Add(numBadge);

        var nameTb = new TextBlock
        {
            Text = zone.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 140,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameTb.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        line1.Children.Add(nameTb);
        body.Children.Add(line1);

        var line2 = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var cfg = _controller.ConfigService.Current;
        bool whkConflict = cfg.General.EnableWinHotKeyConflictCheck &&
                           _controller.LastWinHotKeyScan.FindExternalMatch(zone.Hotkey) is not null;
        bool hasConflict = _controller.HotkeyService.GetZoneState(zone.Id) == HotkeyRegistrationState.ConflictExternal || whkConflict;
        var hotkeyPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        hotkeyPill.SetResourceReference(Border.BackgroundProperty, hasConflict ? "WarnBgBrush" : "ParchmentBrush");
        var hkTb = new TextBlock
        {
            Text = zone.Hotkey is null
                ? "단축키 미지정"
                : (hasConflict ? $"⚠ {zone.Hotkey.ToDisplayString()}" : zone.Hotkey.ToDisplayString()),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        hkTb.SetResourceReference(TextBlock.ForegroundProperty, hasConflict ? "WarnBrush" : (zone.Hotkey is null ? "Ink48Brush" : "Ink80Brush"));
        hotkeyPill.Child = hkTb;
        Grid.SetColumn(hotkeyPill, 0);
        line2.Children.Add(hotkeyPill);

        var snapText = new TextBlock
        {
            Text = zone.EnableDragSnap ? "스냅" : "스냅 꺼짐",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        snapText.SetResourceReference(TextBlock.ForegroundProperty, zone.EnableDragSnap ? "PrimaryBrush" : "Ink48Brush");
        Grid.SetColumn(snapText, 1);
        line2.Children.Add(snapText);

        body.Children.Add(line2);
        outerGrid.Children.Add(body);
        card.Child = outerGrid;

        card.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                _dragCandidateZoneId = null;
                if (!string.Equals(_selectedZoneId, zone.Id, StringComparison.Ordinal))
                {
                    _selectedZoneId = zone.Id;
                    SyncAllUiFromState();
                }
                ZoneNameBox.Focus();
                Keyboard.Focus(ZoneNameBox);
                ZoneNameBox.SelectAll();
                return;
            }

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
        targetCard.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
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
                b.SetResourceReference(Border.BorderBrushProperty, isSel ? "PrimaryBrush" : "HairlineBrush");
                b.BorderThickness = new Thickness(isSel ? 1.5 : 1);
            }
        }
    }

    private void ReorderZone(string sourceId, string targetId, bool insertBefore)
    {
        var activeLayout = GetActiveLayout();

        var list = activeLayout.Zones.OrderBy(z => z.Order).ToList();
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

        activeLayout.Zones = list;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void LoadSelectedZoneIntoEditor()
    {
        var zone = GetSelectedZone();
        bool hasZone = zone is not null;

        ZoneEditorCard.IsEnabled = hasZone;
        ZoneEditorCard.Opacity = 1.0;
        DuplicateZoneButton.Content = "복제";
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
            ZoneHotkeyRecorder.ConflictDetailTooltip = null;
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
        var cfg = _controller.ConfigService.Current;
        ApplyConflictVisual(
            ZoneHotkeyRecorder,
            _controller.HotkeyService.GetZoneState(zone.Id),
            zone.Hotkey,
            cfg.General.EnableWinHotKeyConflictCheck,
            _controller.LastWinHotKeyScan);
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

        var cfg = _controller.ConfigService.Current;
        int marginDip = cfg.General.ScreenMarginPx;
        int gapDip = cfg.General.WindowGapPx;
        var activeLayout = GetActiveLayout();
        var zones = activeLayout.Zones
            .OrderByDescending(z => z.Order)
            .ToList();

        CustomZone? selectedZone = null;
        ComputedZoneRect? selectedComputed = null;

        foreach (var zone in zones)
        {
            var computed = LayoutMath.ComputeCustomZoneRect(monitor, zone, marginDip, gapDip);
            bool isSel = string.Equals(zone.Id, _selectedZoneId, StringComparison.Ordinal);
            if (isSel)
            {
                selectedZone = zone;
                selectedComputed = computed;
                continue;
            }
            DrawPreviewZoneElement(zone, computed.Rect, work, cw, ch, isSelected: false, showHandles: false);
        }

        if (selectedZone is not null && selectedComputed is not null)
        {
            DrawPreviewZoneElement(selectedZone, selectedComputed.Value.Rect, work, cw, ch, isSelected: true, showHandles: true);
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
        bool isSelected,
        bool showHandles)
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
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            Cursor = Cursors.Hand,
            Padding = new Thickness(6, 4, 6, 4)
        };
        if (isSelected)
        {
            border.SetResourceReference(Border.BackgroundProperty, "PrimaryTintStrongBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
        }
        else
        {
            border.SetResourceReference(Border.BackgroundProperty, "ParchmentBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");
            border.Opacity = 0.78;
        }

        var grid = new Grid();
        var title = new TextBlock
        {
            Text = $"#{zone.Order + 1} {zone.Name}",
            FontSize = 11.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, isSelected ? "PrimaryBrush" : "Ink48Brush");
        grid.Children.Add(title);

        if (isSelected && rw >= 85 && rh >= 42)
        {
            var sizeBadge = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            sizeBadge.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
            sizeBadge.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");
            var sizeTb = new TextBlock
            {
                Text = $"{rect.Width}×{rect.Height} px",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            sizeTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
            sizeBadge.Child = sizeTb;
            grid.Children.Add(sizeBadge);
        }

        border.Child = grid;
        Canvas.SetLeft(border, rx);
        Canvas.SetTop(border, ry);
        ZonePreviewCanvas.Children.Add(border);

        if (showHandles)
        {
            var zoneDipRect = new Rect(rx, ry, rw, rh);
            foreach (var (_, pt) in GetPreviewHandlePoints(zoneDipRect))
            {
                var dot = new Border
                {
                    Width = PreviewHandleSize,
                    Height = PreviewHandleSize,
                    CornerRadius = new CornerRadius(2.5),
                    Background = Brushes.White,
                    BorderThickness = new Thickness(1.5),
                    IsHitTestVisible = false
                };
                dot.SetResourceReference(Border.BorderBrushProperty, "PrimaryBrush");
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
        var cfg = _controller.ConfigService.Current;
        int marginDip = cfg.General.ScreenMarginPx;
        int gapDip = cfg.General.WindowGapPx;
        var activeLayout = GetActiveLayout();

        var currentSel = GetSelectedZone();
        if (currentSel is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(monitor, currentSel, marginDip, gapDip).Rect;
            var selDip = PixelToPreviewCanvasRect(selRect, work, cw, ch);
            var handle = HitTestPreviewHandle(pos, selDip);
            if (handle != ZoneDragHandle.None)
            {
                StartPreviewDrag(currentSel, selRect, handle, pos, monitor);
                e.Handled = true;
                return;
            }
        }

        int px = work.Left + LayoutMath.RoundAway(pos.X * work.Width / cw);
        int py = work.Top + LayoutMath.RoundAway(pos.Y * work.Height / ch);

        var allZones = activeLayout.Zones;
        var candidates = allZones
            .Select(z => (Zone: z, Rect: LayoutMath.ComputeCustomZoneRect(monitor, z, marginDip, gapDip).Rect))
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

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var siblings = GetActiveLayout().Zones
                .Where(z => z.Id != zone.Id)
                .Select(z => LayoutMath.ComputeCustomZoneRect(monitor, z).Rect)
                .ToList();
            updatedPx = LayoutMath.SnapToMagneticGuides(updatedPx, _previewDragHandle, work, siblings, thresholdPx: 20);
        }

        var coords = LayoutMath.PixelRectToZoneCoordinates(updatedPx, monitor, zone.Unit);
        zone.TemplateSplitPresetId = null;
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

        int marginDip = _controller.ConfigService.Current.General.ScreenMarginPx;
        var liveRect = LayoutMath.ComputeCustomZoneRect(monitor, zone, marginDip).Rect;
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
        _previewDragInitialPresetHint = zone.TemplateSplitPresetId;
        _previewDragMutated = false;

        ZonePreviewCanvas.CaptureMouse();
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

        _controller.OverlayManager.HideAll();

        var zone = GetSelectedZone();
        if (zone is not null && _previewDragMutated)
        {
            if (!commit)
            {
                zone.TemplateSplitPresetId = _previewDragInitialPresetHint;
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
                SyncTemplateComboSelection();
                RebuildSavedZonesList();
                RenderZonePreview();
            }
        }

        _previewDragMutated = false;
    }

    private void UpdatePreviewHoverCursor(Point pos, MonitorSnapshot monitor, double cw, double ch)
    {
        var cfg = _controller.ConfigService.Current;
        int marginDip = cfg.General.ScreenMarginPx;
        int gapDip = cfg.General.WindowGapPx;
        var currentSel = GetSelectedZone();
        if (currentSel is not null)
        {
            var selRect = LayoutMath.ComputeCustomZoneRect(monitor, currentSel, marginDip, gapDip).Rect;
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
        var activeLayout = GetActiveLayout();
        var preferredUnit = GetSelectedZone()?.Unit ?? ZoneUnit.Percentage;
        var zones = activeLayout.Zones;
        var newZone = WindowCaptureService.CreateZoneFromWindow(info, preferredUnit, zones.Count);
        zones.Add(newZone);
        _selectedZoneId = newZone.Id;

        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText,
            $"'{newZone.Name}'을(를) 현재 창 크기({info.VisibleBounds.Width}×{info.VisibleBounds.Height} px)로 캡처했습니다.",
            isError: false);
    }

    private void OnOpenVisualEditorClick(object sender, RoutedEventArgs e)
    {
        EndPreviewDrag(commit: true);
        var activeLayout = GetActiveLayout();

        var targetMonitor = GetSelectedPreviewMonitor();
        var preferredUnit = GetSelectedZone()?.Unit ?? ZoneUnit.Percentage;
        var editor = new VisualZoneEditorWindow(
            targetMonitor,
            activeLayout.Zones,
            _selectedZoneId,
            preferredUnit);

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
            activeLayout.Zones = editor.EditedZones.ToList();
            _selectedZoneId = editor.SelectedZoneId;
            SaveStatusText.Text = "저장 중...";
            _controller.NotifyConfigMutated(reconcileHotkeys: true);
            ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, "화면 비주얼 편집 결과를 적용했습니다.", isError: false);
        }
    }

    private void OnAddZoneClick(object sender, RoutedEventArgs e)
    {
        var activeLayout = GetActiveLayout();
        var zones = activeLayout.Zones;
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
        var activeLayout = GetActiveLayout();
        var selected = GetSelectedZone();
        if (selected is null) return;

        var zones = activeLayout.Zones;
        var clone = selected.Clone(
            newId: $"zone-{Guid.NewGuid():N}"[..17],
            newName: $"{selected.Name} 복사본",
            clearHotkey: true,
            clearTemplateSplitBinding: true);
        clone.Order = zones.Count;
        zones.Add(clone);

        _selectedZoneId = clone.Id;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnDeleteZoneClick(object sender, RoutedEventArgs e) => DeleteSelectedZone();

    private void DeleteSelectedZone()
    {
        var activeLayout = GetActiveLayout();
        var selected = GetSelectedZone();
        if (selected is null) return;

        var zones = activeLayout.Zones.OrderBy(z => z.Order).ToList();
        int idx = zones.FindIndex(z => z.Id == selected.Id);
        if (idx < 0) return;

        zones.RemoveAt(idx);
        for (int i = 0; i < zones.Count; i++)
            zones[i].Order = i;

        activeLayout.Zones = zones;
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

        bool geomChanged = false;
        if (TryParseDouble(ZoneXBox.Text, out double x) && Math.Abs(zone.X - x) > 0.0001) { zone.X = x; geomChanged = true; }
        if (TryParseDouble(ZoneYBox.Text, out double y) && Math.Abs(zone.Y - y) > 0.0001) { zone.Y = y; geomChanged = true; }
        if (TryParseDouble(ZoneWBox.Text, out double w) && Math.Abs(zone.Width - w) > 0.0001) { zone.Width = w; geomChanged = true; }
        if (TryParseDouble(ZoneHBox.Text, out double h) && Math.Abs(zone.Height - h) > 0.0001) { zone.Height = h; geomChanged = true; }

        if (geomChanged)
        {
            zone.TemplateSplitPresetId = null;
            SyncTemplateComboSelection();
        }

        SaveStatusText.Text = "저장 중...";
        RebuildSavedZonesList();
        RenderZonePreview();
        _controller.ConfigService.RequestSave();
    }

    private void SyncTemplateComboSelection()
    {
        if (TemplateCombo is null) return;
        string matchedId = LayoutTemplates.DetectMatchingTemplateId(GetActiveLayout().Zones);
        int idx = -1;
        for (int i = 0; i < TemplateDropdownItems.Count; i++)
        {
            if (string.Equals(TemplateDropdownItems[i].Id, matchedId, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        TemplateCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _suppressUiEvents = prev;
    }

    private void OnZoneNumericLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var zone = GetSelectedZone();
        if (zone is null) return;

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

        var monitor = GetSelectedPreviewMonitor();
        var currentPx = LayoutMath.ComputeCustomZoneRect(monitor, zone).Rect;
        var coords = LayoutMath.PixelRectToZoneCoordinates(currentPx, monitor, newUnit);

        zone.TemplateSplitPresetId = null;
        zone.Unit = newUnit;
        zone.X = coords.X;
        zone.Y = coords.Y;
        zone.Width = coords.Width;
        zone.Height = coords.Height;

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

    private void OnZoneValidationFeedback(string message, bool isError) =>
        ShowBanner(ZonesFeedbackBanner, ZonesFeedbackText, message, isError);

    private void OnPreviewMonitorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            EndPreviewDrag(commit: true);
            ExitLayoutRenameMode();
            _selectedZoneId = null;
            UpdatePreviewAspectBox();
            SyncAllUiFromState();
        }
    }

    private void OnPreviewViewportSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePreviewAspectBox();

    private void UpdatePreviewAspectBox()
    {
        if (PreviewViewportContainer is null || PreviewMonitorFrame is null || _monitors.Count == 0)
            return;

        double availW = PreviewViewportContainer.ActualWidth;
        double availH = PreviewViewportContainer.ActualHeight;
        if (availW < 40 || availH < 40)
            return;

        var monitor = GetSelectedPreviewMonitor();
        double monW = Math.Max(1, monitor.MonitorBounds.Width);
        double monH = Math.Max(1, monitor.MonitorBounds.Height);
        double aspect = monW / monH; // e.g., 16:9 (1.778), 21:9 (2.389), or 9:16 portrait (0.5625)

        double boxW = availW;
        double boxH = boxW / aspect;
        if (boxH > availH)
        {
            boxH = availH;
            boxW = boxH * aspect;
        }

        PreviewMonitorFrame.Width = Math.Max(60, Math.Floor(boxW));
        PreviewMonitorFrame.Height = Math.Max(40, Math.Floor(boxH));
    }

    private void OnPreviewCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RenderZonePreview();

    // =========================================================================
    // TAB 3: 일반 설정 (Snap UX, Theme, Gap/Margin, OSD, Blacklist, Startup, Backup)
    // =========================================================================

    private void OnSnapToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool isChecked = sender is CheckBox cb && cb.IsChecked == true;
        SaveStatusText.Text = "저장 중...";
        _controller.SetShiftDragSnapEnabled(isChecked, fromUserToggle: true);
    }

    private void OnSnapUxOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var gen = _controller.ConfigService.Current.General;
        gen.SnapTarget = SnapTargetFixedRadio.IsChecked == true
            ? SnapTargetMode.ActiveLayoutFixed
            : SnapTargetMode.PerMonitorLayout;
        gen.SnapMode = SnapModeToggleRadio.IsChecked == true
            ? SnapActivationMode.ToggleShiftTap
            : SnapActivationMode.HoldShift;
        gen.SnapToNearestZone = SnapNearestCheck.IsChecked == true;
        gen.EnableAdjacentZoneMerge = SnapMergeCheck.IsChecked == true;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnWinHotKeyCheckToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SaveStatusText.Text = "저장 중...";
        _controller.SetWinHotKeyConflictCheckEnabled(WinHotKeyCheckToggle.IsChecked == true);
    }

    private void OnShowWinHotKeyConflictsClick(object sender, RoutedEventArgs e)
    {
        _controller.ShowWinHotKeyWarningModal(this);
    }

    private void SyncUpdateCardUi()
    {
        if (_controller.IsCheckingForUpdates)
        {
            UpdateStatusText.Text = "GitHub에서 최신 버전을 확인 중...";
            UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
            CheckUpdatesButton.IsEnabled = false;
            CheckUpdatesButton.Content = "확인 중...";
            CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
            return;
        }

        CheckUpdatesButton.IsEnabled = true;
        var last = _controller.LastUpdateCheck;
        if (last is null)
        {
            UpdateStatusText.Text = string.Empty;
            CheckUpdatesButton.Content = "지금 업데이트 확인";
            CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
            return;
        }

        switch (last.Status)
        {
            case UpdateCheckStatus.UpdateAvailable when last.LatestRelease is not null:
                UpdateStatusText.Text = $"새 버전 v{last.LatestRelease.VersionText} 사용 가능";
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryBrush");
                CheckUpdatesButton.Content = $"v{last.LatestRelease.VersionText} 업데이트";
                CheckUpdatesButton.Style = (Style)FindResource("PrimaryButtonStyle");
                break;

            case UpdateCheckStatus.UpToDate:
                UpdateStatusText.Text = "최신 버전입니다";
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
                CheckUpdatesButton.Content = "지금 업데이트 확인";
                CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
                break;

            case UpdateCheckStatus.NoReleasePublished:
                UpdateStatusText.Text = "게시된 릴리스 없음";
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
                CheckUpdatesButton.Content = "지금 업데이트 확인";
                CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
                break;

            default:
                UpdateStatusText.Text = last.Message;
                UpdateStatusText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
                CheckUpdatesButton.Content = "다시 확인";
                CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
                break;
        }
    }

    private const string SupportDeveloperUrl = "https://ko-fi.com/hankh855";

    private void OnSupportDeveloperClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = SupportDeveloperUrl,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore browser launch errors.
        }
    }

    private void OnAutoUpdateCheckToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SaveStatusText.Text = "저장 중...";
        _controller.SetAutoUpdateCheckEnabled(AutoUpdateCheckToggle.IsChecked == true);
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        // If we already know an update is available, open the dialog immediately!
        if (_controller.LastUpdateCheck is { Status: UpdateCheckStatus.UpdateAvailable, LatestRelease: not null } cached)
        {
            _controller.ShowUpdateDialog(cached.LatestRelease, this);
            return;
        }

        await _controller.CheckForUpdatesAsync(showDialogIfAvailable: true, owner: this);
    }

    private void OnThemeOptionClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var pref =
            ThemeDarkRadio.IsChecked == true ? ThemePreference.Dark :
            ThemeLightRadio.IsChecked == true ? ThemePreference.Light :
            ThemePreference.System;
        SaveStatusText.Text = "저장 중...";
        _controller.SetTheme(pref);
    }

    private void OnGapMarginSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || WindowGapValueText is null || ScreenMarginValueText is null)
            return;

        int gap = Math.Clamp((int)Math.Round(WindowGapSlider.Value), 0, 32);
        int margin = Math.Clamp((int)Math.Round(ScreenMarginSlider.Value), 0, 32);

        WindowGapValueText.Text = $"{gap} px";
        ScreenMarginValueText.Text = $"{margin} px";

        var gen = _controller.ConfigService.Current.General;
        if (gen.WindowGapPx == gap && gen.ScreenMarginPx == margin)
            return;

        gen.WindowGapPx = gap;
        gen.ScreenMarginPx = margin;
        SaveStatusText.Text = "저장 중...";
        _controller.ConfigService.RequestSave();
        RenderZonePreview();
    }

    private void OnOsdToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _controller.ConfigService.Current.General.EnableOsdToast = OsdToastToggle.IsChecked == true;
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void RebuildExcludedAppChips()
    {
        ExcludedAppsChipsPanel.Children.Clear();
        var list = _controller.ConfigService.Current.General.ExcludedProcessNames;

        if (list.Count == 0)
        {
            var empty = new TextBlock { Text = "등록된 제외 앱이 없습니다.", FontSize = 12 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
            ExcludedAppsChipsPanel.Children.Add(empty);
            return;
        }

        foreach (string proc in list)
        {
            var (displayName, appIcon) = GetExcludedChipMetadata(proc);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 3.5, 5, 3.5),
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = $"{proc}.exe"
            };
            chip.SetResourceReference(Border.BackgroundProperty, "ParchmentBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (appIcon is not null)
            {
                var img = new Image
                {
                    Source = appIcon,
                    Width = 15,
                    Height = 15,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                row.Children.Add(img);
            }

            var tb = new TextBlock
            {
                Text = displayName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 160,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            row.Children.Add(tb);

            string targetProc = proc;
            var removeBtn = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("ClearIconButtonStyle"),
                Width = 18,
                Height = 18,
                FontSize = 10,
                Margin = new Thickness(4, 0, 0, 0)
            };
            removeBtn.Click += (_, _) => RemoveExcludedApp(targetProc);
            row.Children.Add(removeBtn);

            chip.Child = row;
            ExcludedAppsChipsPanel.Children.Add(chip);
        }
    }

    private (string DisplayName, ImageSource? Icon) GetExcludedChipMetadata(string proc)
    {
        if (_excludedChipMetaCache.TryGetValue(proc, out var cached))
            return cached;

        var entry = _controller.InstalledAppSearch.FindByProcessName(proc);
        string displayName = entry is not null && !string.IsNullOrWhiteSpace(entry.DisplayName)
            ? entry.DisplayName
            : proc;
        ImageSource? icon = InstalledAppSearchService.TryExtractAppIcon(entry?.ExecutablePath);
        var meta = (displayName, icon);
        _excludedChipMetaCache[proc] = meta;
        return meta;
    }

    private void OnOpenAppPickerClick(object sender, RoutedEventArgs e)
    {
        var picker = new AppPickerDialog(
            _controller.InstalledAppSearch,
            _controller.ConfigService.Current.General.ExcludedProcessNames)
        {
            Owner = this
        };

        if (picker.ShowDialog() != true || picker.SelectedProcessNames.Count == 0)
            return;

        var list = _controller.ConfigService.Current.General.ExcludedProcessNames;
        bool addedAny = false;
        foreach (string raw in picker.SelectedProcessNames)
        {
            string normalized = ConfigValidator.NormalizeProcessName(raw);
            if (!string.IsNullOrEmpty(normalized) &&
                !list.Any(s => string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(normalized);
                addedAny = true;
            }
        }

        if (addedAny)
        {
            list.Sort(StringComparer.OrdinalIgnoreCase);
            SaveStatusText.Text = "저장 중...";
            _controller.NotifyConfigMutated(reconcileHotkeys: false);
        }
    }

    private void RemoveExcludedApp(string procName)
    {
        var list = _controller.ConfigService.Current.General.ExcludedProcessNames;
        list.RemoveAll(s => string.Equals(s, procName, StringComparison.OrdinalIgnoreCase));
        SaveStatusText.Text = "저장 중...";
        _controller.NotifyConfigMutated(reconcileHotkeys: false);
    }

    private void OnExportConfigClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Keytile 설정 내보내기",
            Filter = "JSON 설정 파일 (*.json)|*.json",
            FileName = $"keytile-backup-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            _controller.ConfigService.ExportToFile(dlg.FileName);
            BackupFeedbackText.Text = $"설정을 내보냈습니다: {System.IO.Path.GetFileName(dlg.FileName)}";
            BackupFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
            BackupFeedbackText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            BackupFeedbackText.Text = $"내보내기 실패: {ex.Message}";
            BackupFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            BackupFeedbackText.Visibility = Visibility.Visible;
        }
    }

    private void OnImportConfigClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Keytile 설정 가져오기",
            Filter = "JSON 설정 파일 (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        var (ok, msg) = _controller.ImportConfigFromFile(dlg.FileName);
        BackupFeedbackText.Text = msg;
        BackupFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OkBrush" : "DangerBrush");
        BackupFeedbackText.Visibility = Visibility.Visible;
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
            Dispatcher.BeginInvoke(() =>
            {
                UpdatePreviewAspectBox();
                RenderZonePreview();
            });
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

        if (Keyboard.FocusedElement is TextBox or HotkeyRecorderControl)
            return;

        if (ZoneHotkeyRecorder.IsRecording || LayoutSwitchHotkeyRecorder.IsRecording)
            return;

        e.Handled = true;
        DeleteSelectedZone();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseToTrayClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        MaxRestoreButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        OuterFrame.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
    }

    private void OnThemeChanged(bool _) => Dispatcher.BeginInvoke(SyncAllUiFromState);
    private void OnControllerStateChanged() => Dispatcher.BeginInvoke(SyncAllUiFromState);
    private void OnConfigSaved() => Dispatcher.BeginInvoke(() => SaveStatusText.Text = "자동 저장됨");
    private void RefreshHotkeyConflictStates() => Dispatcher.BeginInvoke(SyncAllUiFromState);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        EndPreviewDrag(commit: true);
        _controller.OverlayManager.HideAll();
        ThemeManager.ThemeChanged -= OnThemeChanged;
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
        banner.SetResourceReference(Border.BackgroundProperty, isError ? "DangerBgBrush" : "WarnBgBrush");
        banner.SetResourceReference(Border.BorderBrushProperty, isError ? "DangerBrush" : "WarnBrush");
        text.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "WarnBrush");
    }

    private static string FormatNumeric(double val) =>
        Math.Abs(val - Math.Round(val)) < 0.001
            ? Math.Round(val).ToString("0", CultureInfo.InvariantCulture)
            : val.ToString("0.#", CultureInfo.InvariantCulture);

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
