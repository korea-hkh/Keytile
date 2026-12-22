using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Keytile.App.Models;
using Keytile.App.Services;

namespace Keytile.App.Controls;

/// <summary>
/// Korean-IME-safe hotkey recorder button.
/// - Disables IME when recording (InputMethod.SetIsInputMethodEnabled = false)
/// - Extracts real key from Key.ImeProcessed (ImeProcessedKey) and Key.System (SystemKey)
/// - Esc cancels recording; Backspace/Delete without modifiers clears binding
/// - Rejects Win key, 13 reserved OS combos, and <2 modifiers on general keys via HotkeyValidator
/// </summary>
public sealed class HotkeyRecorderControl : Button
{
    public static readonly DependencyProperty BindingProperty =
        DependencyProperty.Register(
            nameof(Binding),
            typeof(HotkeyBinding),
            typeof(HotkeyRecorderControl),
            new PropertyMetadata(null, OnVisualStateChanged));

    public static readonly DependencyProperty EmptyPlaceholderProperty =
        DependencyProperty.Register(
            nameof(EmptyPlaceholder),
            typeof(string),
            typeof(HotkeyRecorderControl),
            new PropertyMetadata("단축키 미지정", OnVisualStateChanged));

    public static readonly DependencyProperty IsExternalConflictProperty =
        DependencyProperty.Register(
            nameof(IsExternalConflict),
            typeof(bool),
            typeof(HotkeyRecorderControl),
            new PropertyMetadata(false, OnVisualStateChanged));

    public static readonly DependencyProperty ConflictDetailTooltipProperty =
        DependencyProperty.Register(
            nameof(ConflictDetailTooltip),
            typeof(string),
            typeof(HotkeyRecorderControl),
            new PropertyMetadata(null, OnVisualStateChanged));

    public static readonly DependencyProperty IsRecordingProperty =
        DependencyProperty.Register(
            nameof(IsRecording),
            typeof(bool),
            typeof(HotkeyRecorderControl),
            new PropertyMetadata(false, OnVisualStateChanged));

    public HotkeyBinding? Binding
    {
        get => (HotkeyBinding?)GetValue(BindingProperty);
        set => SetValue(BindingProperty, value);
    }

    public string EmptyPlaceholder
    {
        get => (string)GetValue(EmptyPlaceholderProperty);
        set => SetValue(EmptyPlaceholderProperty, value);
    }

    public bool IsExternalConflict
    {
        get => (bool)GetValue(IsExternalConflictProperty);
        set => SetValue(IsExternalConflictProperty, value);
    }

    public string? ConflictDetailTooltip
    {
        get => (string?)GetValue(ConflictDetailTooltipProperty);
        set => SetValue(ConflictDetailTooltipProperty, value);
    }

    public bool IsRecording
    {
        get => (bool)GetValue(IsRecordingProperty);
        private set => SetValue(IsRecordingProperty, value);
    }

    /// <summary>
    /// Optional external validator (e.g., duplicate check across AppConfig).
    /// </summary>
    public Func<HotkeyBinding, bool, HotkeyValidationResult>? CustomValidator { get; set; }

    public event Action<HotkeyBinding?>? HotkeyChanged;
    public event Action<string, bool>? ValidationFeedback; // (message, isError)

    private static readonly SolidColorBrush RecordingBg = Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0x00, 0x71, 0xE3)));
    private static readonly SolidColorBrush RecordingBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x71, 0xE3)));
    private static readonly SolidColorBrush RecordingFg = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x66, 0xCC)));
    private static readonly SolidColorBrush EmptyBg = Freeze(new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFC)));
    private static readonly SolidColorBrush EmptyBorder = Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)));
    private static readonly SolidColorBrush EmptyFg = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)));
    private static readonly SolidColorBrush ConflictBg = Freeze(new SolidColorBrush(Color.FromArgb(0x17, 0x9A, 0x67, 0x00)));
    private static readonly SolidColorBrush ConflictBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x67, 0x00)));
    private static readonly SolidColorBrush AssignedBg = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush AssignedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xD8, 0xDC)));
    private static readonly SolidColorBrush AssignedFg = Freeze(new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)));
    private static readonly FontFamily SharedFont = new("Segoe UI Variable Text, Segoe UI, Malgun Gothic");
    private static readonly ControlTemplate SharedTemplate = BuildControlTemplate();

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public HotkeyRecorderControl()
    {
        InputMethod.SetIsInputMethodEnabled(this, false);
        Focusable = true;
        Cursor = Cursors.Hand;
        FontFamily = SharedFont;
        FontSize = 12.5;
        MinHeight = 30;
        Padding = new Thickness(10, 4, 10, 4);
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;

        Template = SharedTemplate;
        Loaded += (_, _) => UpdateAppearance();
        ThemeManager.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
        UpdateAppearance();
    }

    private void OnThemeChanged(bool _) => UpdateAppearance();

    protected override void OnClick()
    {
        base.OnClick();
        if (IsRecording)
        {
            CancelRecording();
        }
        else
        {
            BeginRecording();
        }
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (IsRecording)
            CancelRecording();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!IsRecording)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;

        Key key = ExtractActualKey(e);
        ModifierKeys mods = Keyboard.Modifiers;
        bool winPressed =
            (mods & ModifierKeys.Windows) != 0 ||
            Keyboard.IsKeyDown(Key.LWin) ||
            Keyboard.IsKeyDown(Key.RWin) ||
            key is Key.LWin or Key.RWin;

        // Cancel on bare Escape
        if (key == Key.Escape && mods == ModifierKeys.None && !winPressed)
        {
            CancelRecording();
            return;
        }

        // Clear binding on bare Backspace or Delete
        if ((key == Key.Back || key == Key.Delete) && mods == ModifierKeys.None && !winPressed)
        {
            IsRecording = false;
            Binding = null;
            UpdateAppearance();
            HotkeyChanged?.Invoke(null);
            ValidationFeedback?.Invoke("단축키를 해제했습니다.", false);
            return;
        }

        if (winPressed)
        {
            ValidationFeedback?.Invoke("Windows 키는 시스템 단축키 충돌 방지를 위해 사용할 수 없습니다.", true);
            return;
        }

        // Ignore lone modifier press while user holds Ctrl/Alt/Shift waiting for main key
        if (IsWpfModifierKey(key))
        {
            Content = FormatPendingModifiers(mods);
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
            return;

        var modList = new List<HotkeyModifier>(3);
        if ((mods & ModifierKeys.Control) != 0) modList.Add(HotkeyModifier.Control);
        if ((mods & ModifierKeys.Alt) != 0) modList.Add(HotkeyModifier.Alt);
        if ((mods & ModifierKeys.Shift) != 0) modList.Add(HotkeyModifier.Shift);

        var candidate = new HotkeyBinding(modList, vk, HotkeyBinding.FormatVirtualKey(vk));
        var result = CustomValidator is not null
            ? CustomValidator(candidate, false)
            : HotkeyValidator.Validate(candidate, false);

        if (!result.IsValid)
        {
            ValidationFeedback?.Invoke(result.Message ?? "사용할 수 없는 단축키 조합입니다.", true);
            return;
        }

        IsRecording = false;
        Binding = candidate;
        UpdateAppearance();
        HotkeyChanged?.Invoke(candidate);

        if (!string.IsNullOrEmpty(result.AdvisoryHint))
            ValidationFeedback?.Invoke(result.AdvisoryHint, false);
        else
            ValidationFeedback?.Invoke(string.Empty, false);
    }

    public void BeginRecording()
    {
        InputMethod.SetIsInputMethodEnabled(this, false);
        IsRecording = true;
        Focus();
        Keyboard.Focus(this);
        UpdateAppearance();
    }

    public void CancelRecording()
    {
        if (!IsRecording) return;
        IsRecording = false;
        UpdateAppearance();
    }

    private static Key ExtractActualKey(KeyEventArgs e)
    {
        Key key = e.Key;
        if (key == Key.System)
            key = e.SystemKey;
        else if (key == Key.ImeProcessed)
            key = e.ImeProcessedKey;
        else if (key == Key.DeadCharProcessed)
            key = e.DeadCharProcessedKey;
        return key;
    }

    private static bool IsWpfModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift;

    private static string FormatPendingModifiers(ModifierKeys mods)
    {
        var parts = new List<string>(3);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        return parts.Count > 0 ? $"{string.Join(" + ", parts)} + ..." : "키 조합 입력 중...";
    }

    private static void OnVisualStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HotkeyRecorderControl ctrl)
            ctrl.UpdateAppearance();
    }

    private Brush ResolveBrush(string key, Brush fallback) =>
        TryFindResource(key) as Brush ?? fallback;

    private void UpdateAppearance()
    {
        if (IsRecording)
        {
            Content = "키 조합 입력 중...";
            Background = ResolveBrush("PrimaryTintBrush", RecordingBg);
            BorderBrush = ResolveBrush("PrimaryFocusBrush", RecordingBorder);
            Foreground = ResolveBrush("PrimaryBrush", RecordingFg);
            FontWeight = FontWeights.SemiBold;
            return;
        }

        if (Binding is null)
        {
            Content = EmptyPlaceholder;
            Background = ResolveBrush("PearlBrush", EmptyBg);
            BorderBrush = ResolveBrush("HairlineBrush", EmptyBorder);
            Foreground = ResolveBrush("Ink48Brush", EmptyFg);
            FontWeight = FontWeights.Normal;
            return;
        }

        if (IsExternalConflict)
        {
            Content = $"⚠ {Binding.ToDisplayString()}";
            Background = ResolveBrush("WarnBgBrush", ConflictBg);
            BorderBrush = ResolveBrush("WarnBrush", ConflictBorder);
            Foreground = ResolveBrush("WarnBrush", ConflictBorder);
            FontWeight = FontWeights.SemiBold;
            ToolTip = !string.IsNullOrWhiteSpace(ConflictDetailTooltip)
                ? ConflictDetailTooltip
                : "다른 프로그램이 이미 이 단축키를 사용 중입니다. 클릭하여 다른 조합으로 변경해 주세요.";
            return;
        }

        Content = Binding.ToDisplayString();
        Background = ResolveBrush("CanvasBrush", AssignedBg);
        BorderBrush = ResolveBrush("HairlineBrush", AssignedBorder);
        Foreground = ResolveBrush("InkBrush", AssignedFg);
        FontWeight = FontWeights.SemiBold;
        ToolTip = "클릭하여 변경 · 취소: Esc · 해제: Backspace";
    }

    private static ControlTemplate BuildControlTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Background)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(BorderBrush)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Padding)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        template.VisualTree = border;
        return template;
    }
}
