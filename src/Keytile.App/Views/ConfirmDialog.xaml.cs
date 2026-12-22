using System.Windows;
using System.Windows.Input;

namespace Keytile.App.Views;

public partial class ConfirmDialog : Window
{
    public bool DontAskAgainChecked => DontAskAgainCheck.IsChecked == true;

    public ConfirmDialog(
        string title,
        string message,
        string confirmLabel = "확인",
        bool showDontAskAgain = false)
    {
        InitializeComponent();
        Title = title;
        TitleHeaderText.Text = title;
        BodyMessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
        DontAskAgainCheck.Visibility = showDontAskAgain ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
        }
    }
}
