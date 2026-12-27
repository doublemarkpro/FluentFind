using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Net.Http;

namespace FluentFind;

public sealed partial class SettingsPanel
{
    UpdateOffer? _offer;
    UpdateStage? _stage;
    CancellationTokenSource? _operation;
    bool _dismissed;

    void ConfigureUpdates(bool temporary)
    {
        UpdateVersion.Text = $"v{UpdateService.Current}   ·   Windows x64";
        UpdateBar.Foreground = _palette.Accent;
        ReleaseLink.Foreground = _palette.Accent;
        if (!temporary) return;
        UpdateAction.IsEnabled = false;
        UpdateDetail.Text = "请在主窗口中检查更新，临时窗口不支持安装。";
    }

    internal bool ReadyToInstall => _stage != null && UpdateOptions.Visibility == Visibility.Visible;

    void RefreshInstallButton()
    {
        _dialog.PrimaryButtonText = ReadyToInstall ? "保存并重启更新" : "保存";
        _dialog.DefaultButton = UpdateOptions.Visibility == Visibility.Visible ?
            ContentDialogButton.None : ContentDialogButton.Primary;
    }

    internal void StopUpdates()
    {
        _dismissed = true;
        _operation?.Cancel();
        _stage?.Dispose();
    }

    internal void InstallUpdate() => _stage!.Launch();

    static string Bytes(long size) => size >= 1048576 ? $"{size / 1048576d:0.##} MB" : $"{size / 1024d:0.#} KB";

    void ReportProgress(UpdateProgress value)
    {
        UpdateBar.IsIndeterminate = false;
        UpdateBar.Value = 100d * value.Received / Math.Max(1, value.Total);
        UpdateStatus.Text = value.Full ? "正在下载完整安装包" : "正在增量下载";
        UpdateDetail.Text = $"{Bytes(value.Received)} / {Bytes(value.Total)}";
    }

    void SetOffer(UpdateOffer offer)
    {
        _offer = offer;
        UpdateStatus.Text = $"发现新版本 v{offer.Release.Version}";
        UpdateDetail.Text = $"需更新 {offer.Changed.Length} 个文件，预计下载 {Bytes(offer.DownloadSize)}，完整包 {Bytes(offer.Manifest.Size)}。";
        var notes = offer.Release.Notes.Split('\n').Select(s => s.Trim())
            .Where(s => s.Length > 0 && !s.StartsWith('#') && !s.Contains("]("))
            .Select(s => s.TrimStart('-', '*', ' ').Replace("**", "").Replace("`", ""));
        NotesText.Text = string.Join("\n", notes.Take(4));
        if (NotesText.Text.Length > 350) NotesText.Text = NotesText.Text[..350] + "…";
        ReleaseNotes.Visibility = NotesText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void CheckUpdate(object sender, RoutedEventArgs e)
    {
        if (_operation != null) { _operation.Cancel(); return; }
        using var operation = _operation = new CancellationTokenSource();
        var token = operation.Token;
        UpdateAction.Content = "取消";
        UpdateBar.Visibility = Visibility.Visible;
        UpdateBar.IsIndeterminate = true;
        UpdateStatus.Text = _offer == null ? "正在检查更新…" : "正在准备下载…";
        UpdateDetail.Text = "关闭设置将取消本次操作。";
        try
        {
            using var github = new GitHubReleases();
            var service = new UpdateService(github, AppContext.BaseDirectory);
            if (_offer == null)
            {
                var release = await github.LatestAsync(token);
                token.ThrowIfCancellationRequested();
                if (release == null || !UpdateService.IsNewer(release.Version, UpdateService.Current))
                {
                    UpdateStatus.Text = release == null ? "暂无正式版" : "已是最新版本";
                    UpdateDetail.Text = $"上次检查   {DateTime.Now:yyyy/MM/dd  HH:mm}   ·   GitHub 正式版";
                    return;
                }
                UpdateStatus.Text = "正在比对本地文件…";
                var offer = await Task.Run(() => service.PlanAsync(release, UpdateService.Current, token), token);
                token.ThrowIfCancellationRequested();
                SetOffer(offer);
                return;
            }
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (!_dismissed && _operation == operation && !token.IsCancellationRequested) ReportProgress(p);
            });
            var download = _offer;
            var stage = await Task.Run(() => service.StageAsync(download, progress, token), token);
            if (token.IsCancellationRequested) { stage.Dispose(); return; }
            _stage = stage;
            UpdateAction.Visibility = Visibility.Collapsed;
            UpdateStatus.Text = $"v{download.Release.Version} 已通过校验";
            UpdateDetail.Text = "点击下方“保存并重启更新”开始安装。关闭设置将丢弃本次下载。";
            RefreshInstallButton();
        }
        catch (Exception ex)
        {
            if (_dismissed) return;
            _offer = null;
            ReleaseNotes.Visibility = Visibility.Collapsed;
            UpdateStatus.Text = token.IsCancellationRequested ? "已取消更新" : "更新未完成";
            UpdateDetail.Text = token.IsCancellationRequested ? "本地程序文件未更改。" : ex switch
            {
                InvalidDataException or HttpRequestException => ex.Message,
                UnauthorizedAccessException => "无法写入程序目录，请将完整安装包解压到有写入权限的文件夹。",
                IOException => "无法读写更新文件，请检查网络、剩余空间和文件占用情况。",
                OperationCanceledException => "下载超时，请检查网络后重试。",
                _ => "请重试，或在 GitHub 下载完整安装包。"
            };
        }
        finally
        {
            _operation = null;
            if (!_dismissed)
            {
                UpdateBar.IsIndeterminate = false;
                UpdateBar.Visibility = Visibility.Collapsed;
                UpdateAction.Content = _offer == null ? "检查更新" : "下载增量更新";
            }
        }
    }
}
