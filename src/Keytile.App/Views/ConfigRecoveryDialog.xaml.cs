using System.IO;
using System.Windows;

namespace Keytile.App.Views;

public partial class ConfigRecoveryDialog : Window
{
    public bool RestoreFromBackup { get; private set; }

    public ConfigRecoveryDialog(string? corruptedBackupPath, string? recoverableBackupPath)
    {
        InitializeComponent();

        CorruptedFileLabel.Text = corruptedBackupPath is not null
            ? $"격리된 손상 파일: {Path.GetFileName(corruptedBackupPath)}"
            : "손상된 설정 파일이 감지되었습니다.";

        if (recoverableBackupPath is not null)
        {
            BackupFileLabel.Text = $"복구 가능한 정상 백업 발견: {Path.GetFileName(recoverableBackupPath)}";
            RestoreButton.Visibility = Visibility.Visible;
        }
        else
        {
            BackupFileLabel.Text = "복구 가능한 백업 파일이 없어 초기 설정으로 시작할 수 있습니다.";
            BackupFileLabel.Foreground = (System.Windows.Media.Brush)FindResource("Ink48Brush");
            RestoreButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        RestoreFromBackup = true;
        DialogResult = true;
        Close();
    }

    private void OnResetToDefaultClick(object sender, RoutedEventArgs e)
    {
        RestoreFromBackup = false;
        DialogResult = true;
        Close();
    }
}
