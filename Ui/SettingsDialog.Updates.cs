using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class SettingsDialog
{
    private CancellationTokenSource? _updateRequest;
    private UpdateRelease? _release;
    private VerifiedInstaller? _download;
    internal VerifiedInstaller? InstallOnClose { get; private set; }

    internal void ShowUpdatePage()
    {
        Pages.SelectedItem = UpdatePage;
        if (_release == null) Loaded += async (_, _) => await RequestUpdateAsync();
    }

    private void DisplayRelease(UpdateRelease? release)
    {
        _release = release;
        UpdateStatus.Text = release == null
            ? "从 GitHub Releases 获取最新的正式版。"
            : $"发现新版本 {release.Version}，离线安装包约 {release.Bytes / 1048576.0:F1} MB。";
        UpdateButton.Content = release == null ? "检查更新" : $"下载 {release.Version}";
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (_updateRequest != null)
        {
            _updateRequest.Cancel();
            return;
        }
        if (_download == null)
        {
            await RequestUpdateAsync();
            return;
        }
        if (_controller.Archiving)
        {
            UpdateStatus.Text = "正在处理文件，请稍后再安装。";
            return;
        }
        if (!SaveSettings()) return;
        InstallOnClose = _download;
        DialogResult = true;
    }

    private async Task RequestUpdateAsync()
    {
        if (!_ready || _updateRequest != null) return;
        using var request = _updateRequest = new CancellationTokenSource();
        SaveButton.IsEnabled = false;
        UpdateButton.Content = "取消";
        var release = _release;
        try
        {
            if (release == null)
            {
                UpdateStatus.Text = "正在检查 GitHub 上的最新版本…";
                var latest = await _controller.Updates.CheckAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                DisplayRelease(latest);
                if (latest == null) UpdateStatus.Text = "已是最新正式版。";
                return;
            }

            UpdateProgress.Value = 0;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateStatus.Text = "正在获取校验文件…";
            var progress = new Progress<int>(percent =>
            {
                if (_updateRequest != request || !_ready) return;
                UpdateProgress.Value = percent;
                UpdateStatus.Text = $"正在下载 {release.Version}  ·  {percent}%";
            });
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopOrganizer", "updates");
            var file = await _controller.Updates.DownloadAsync(release, directory, progress, request.Token);
            request.Token.ThrowIfCancellationRequested();
            _download = file;
            UpdateStatus.Text = $"{release.Version} 校验通过。继续将保存设置，退出桌面收纳并打开安装向导。";
            UpdateButton.Content = "退出并安装";
        }
        catch (Exception ex) when (GitHubUpdates.IsExpectedError(ex))
        {
            var cancelled = request.IsCancellationRequested;
            DisplayRelease(cancelled ? release : null);
            UpdateStatus.Text = cancelled ? "已取消。" : ex switch
            {
                OperationCanceledException => "请求超时，请检查网络后重试。",
                HttpRequestException => "无法连接 GitHub，请检查网络后重试。",
                System.Text.Json.JsonException => "GitHub 返回的版本信息无效。",
                _ => ex.Message
            };
        }
        finally
        {
            _updateRequest = null;
            SaveButton.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenReleasePage(object sender, RoutedEventArgs e)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(_release?.Page ?? GitHubUpdates.Releases)
                { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            UpdateStatus.Text = $"请在浏览器中打开 {GitHubUpdates.Releases}";
        }
    }
}
