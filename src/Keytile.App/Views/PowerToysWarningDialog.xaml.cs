using System.Windows;

namespace Keytile.App.Views;

public partial class PowerToysWarningDialog : Window
{
    public bool DisableKeytileSnap { get; private set; }
    public bool SuppressFutureWarnings => SuppressCheckBox.IsChecked == true;

    public PowerToysWarningDialog(string detailSummary)
    {
        InitializeComponent();
        DetailText.Text = detailSummary;
    }

    private void OnDisableKeytileSnapClick(object sender, RoutedEventArgs e)
    {
        DisableKeytileSnap = true;
        DialogResult = true;
        Close();
    }

    private void OnContinueClick(object sender, RoutedEventArgs e)
    {
        DisableKeytileSnap = false;
        DialogResult = true;
        Close();
    }
}
