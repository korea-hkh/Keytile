using System.Windows;
using System.Windows.Controls;
using Keytile.App.Services;

namespace Keytile.App.Views;

public partial class WinHotKeyWarningDialog : Window
{
    public bool GoToSettingsRequested { get; private set; }
    public bool SuppressFutureWarnings => SuppressCheckBox.IsChecked == true;
    public int SuggestedTabIndex { get; }

    public WinHotKeyWarningDialog(IReadOnlyList<WinHotKeyConflictItem> conflicts, bool initialSuppress = false)
    {
        InitializeComponent();
        SuppressCheckBox.IsChecked = initialSuppress;
        SuggestedTabIndex = conflicts.Count > 0 ? conflicts[0].SuggestedTabIndex : 0;

        for (int i = 0; i < conflicts.Count; i++)
        {
            ConflictItemsPanel.Children.Add(BuildConflictRow(conflicts[i], isLast: i == conflicts.Count - 1));
        }
    }

    private UIElement BuildConflictRow(WinHotKeyConflictItem item, bool isLast)
    {
        var container = new Border
        {
            Padding = new Thickness(2, 5, 2, isLast ? 3 : 7),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1)
        };
        if (!isLast)
            container.SetResourceReference(Border.BorderBrushProperty, "DividerSoftBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var keyBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        keyBadge.SetResourceReference(Border.BackgroundProperty, "WarnBgBrush");

        var keyText = new TextBlock
        {
            Text = item.Hotkey.ToDisplayString(),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        keyText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        keyBadge.Child = keyText;
        Grid.SetColumn(keyBadge, 0);
        grid.Children.Add(keyBadge);

        var detailStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var keytileTb = new TextBlock
        {
            Text = $"Keytile: {item.KeytileLabel}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        keytileTb.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        detailStack.Children.Add(keytileTb);

        var externalTb = new TextBlock
        {
            Text = $"↔ WinHotKey: {item.WinHotKeyDisplayName}",
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.WinHotKeyItemName,
            Margin = new Thickness(0, 1, 0, 0)
        };
        externalTb.SetResourceReference(TextBlock.ForegroundProperty, "Ink48Brush");
        detailStack.Children.Add(externalTb);

        Grid.SetColumn(detailStack, 1);
        grid.Children.Add(detailStack);

        container.Child = grid;
        return container;
    }

    private void OnContinueClick(object sender, RoutedEventArgs e)
    {
        GoToSettingsRequested = false;
        DialogResult = true;
        Close();
    }

    private void OnGoToSettingsClick(object sender, RoutedEventArgs e)
    {
        GoToSettingsRequested = true;
        DialogResult = true;
        Close();
    }
}
