using System.ComponentModel;
using System.Windows;
using Keytile.App.Services;

namespace Keytile.App.Views;

public partial class UpdateAvailableDialog : Window
{
    private readonly UpdateService _updateService;
    private readonly UpdateReleaseInfo _release;
    private readonly bool _preferInstaller;
    private readonly Func<UpdateDownloadResult, UpdateApplyResult> _applyCallback;

    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public bool SkipThisVersion { get; private set; }
    public bool UpdateLaunched { get; private set; }

    public UpdateAvailableDialog(
        UpdateService updateService,
        Version currentVersion,
        UpdateReleaseInfo release,
        bool preferInstaller,
        Func<UpdateDownloadResult, UpdateApplyResult> applyCallback)
    {
        InitializeComponent();

        _updateService = updateService;
        _release = release;
        _preferInstaller = preferInstaller;
        _applyCallback = applyCallback;

        TitleText.Text = $"새 버전 Keytile v{release.VersionText} 업데이트";
        string datePart = release.PublishedAt.HasValue
            ? $" · {release.PublishedAt.Value.ToLocalTime():yyyy-MM-dd}"
            : string.Empty;
        VersionSummaryText.Text = $"현재 v{UpdateService.FormatVersion(currentVersion)} → 최신 v{release.VersionText}{datePart}";

        string modeSummary = preferInstaller
            ? "설치판(Program Files)이 감지되었습니다. 설치 파일을 내려받아 SHA-256 검증 후 자동으로 덮어쓰기 업데이트합니다."
            : "포터블 실행 환경이 감지되었습니다. 압축본을 내려받아 SHA-256 검증 후 자동 교체·재실행합니다.";
        InstallModeHintText.Text = modeSummary;

        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? "이번 릴리스의 변경 내역은 GitHub 릴리스 페이지에서 확인할 수 있습니다."
            : release.ReleaseNotes;
    }

    private async void OnUpdateNowClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
            return;

        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();

        UpdateNowButton.IsEnabled = false;
        SkipVersionButton.IsEnabled = false;
        LaterOrCancelButton.Content = "취소";
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        ProgressStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Ink80Brush");
        ProgressStatusText.Text = "다운로드 준비 중...";

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            DownloadProgressBar.IsIndeterminate = !p.TotalBytes.HasValue && p.Percentage <= 0;
            DownloadProgressBar.Value = p.Percentage;
            ProgressStatusText.Text = p.StatusMessage;
        });

        try
        {
            var downloadResult = await _updateService.DownloadAndVerifyAsync(
                _release,
                _preferInstaller,
                progress,
                _downloadCts.Token);

            if (!downloadResult.Success)
            {
                ShowFailure(downloadResult.ErrorMessage ?? "업데이트 다운로드에 실패했습니다.");
                return;
            }

            ProgressStatusText.Text = "업데이트 적용을 시작합니다...";
            var applyResult = _applyCallback(downloadResult);

            if (applyResult.Launched)
            {
                UpdateLaunched = true;
                _isDownloading = false;
                DialogResult = true;
                Close();
                return;
            }

            if (applyResult.WasUserCancelled)
            {
                ShowFailure("권한 승인이 취소되었습니다. 다시 시도하거나 나중에 업데이트할 수 있습니다.");
                return;
            }

            ShowFailure(applyResult.ErrorMessage ?? "업데이트 적용을 시작하지 못했습니다.");
        }
        catch (Exception ex)
        {
            ShowFailure($"업데이트 중 오류가 발생했습니다: {ex.Message}");
        }
    }

    private void ShowFailure(string message)
    {
        _isDownloading = false;
        _downloadCts?.Dispose();
        _downloadCts = null;

        DownloadProgressBar.IsIndeterminate = false;
        DownloadProgressBar.Value = 0;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "DangerBrush");
        ProgressStatusText.Text = message;

        UpdateNowButton.IsEnabled = true;
        SkipVersionButton.IsEnabled = true;
        LaterOrCancelButton.Content = "나중에";
    }

    private void OnSkipVersionClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
            return;

        SkipThisVersion = true;
        DialogResult = false;
        Close();
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        UpdateService.OpenReleasesPage(_release.HtmlUrl);
    }

    private void OnLaterOrCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            LaterOrCancelButton.IsEnabled = false;
            ProgressStatusText.Text = "다운로드 취소 중...";
            _downloadCts?.Cancel();
            return;
        }

        DialogResult = false;
        Close();
    }

    private void OnDialogClosing(object? sender, CancelEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
        }
        _downloadCts?.Dispose();
        _downloadCts = null;
    }
}
