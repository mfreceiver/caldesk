using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CalDesk.App.ViewModels;

public sealed partial class SettingsViewModel
{
    public string VersionLabel => $"CalDesk {AppUpdate.DisplayVersion}";
    public string ShortVersionLabel => $"CalDesk {AppUpdate.DisplayVersion.Split('+')[0]}";
    internal Func<HttpClient> CreateUpdateClient { get; init; } = () => new HttpClient();
    internal Action EnsureUpdateReady { get; set; } = () => throw new InvalidOperationException("当前环境无法安装更新。");
    internal Action? RestartAfterUpdate { get; set; }

    [ObservableProperty] private double _updatePercent;
    [ObservableProperty] private bool _updateIndeterminate = true;
    [ObservableProperty] private bool _installingUpdate;

    internal void ShowDownloadProgress(DownloadProgress progress)
    {
        const double mib = 1024 * 1024;
        UpdateIndeterminate = progress.Length is null;
        var received = progress.Received / mib;
        if (progress.Length is > 0 and long length)
        {
            UpdatePercent = Math.Min(100, 100d * progress.Received / length);
            SetStatus($"正在下载更新　{Math.Floor(UpdatePercent)}%　{received:F1} / {length / mib:F1} MiB", SettingsStatusKind.Progress);
        }
        else
        {
            SetStatus($"正在下载更新　已下载 {received:F1} MiB", SettingsStatusKind.Progress);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit), IncludeCancelCommand = true)]
    private async Task CheckUpdateAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        var restart = false;
        var downloading = false;
        UpdateIndeterminate = true;
        UpdatePercent = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var http = CreateUpdateClient();
            SetStatus("正在检查 GitHub 正式版…", SettingsStatusKind.Progress);
            var client = new ReleaseClient(http);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var release = await client.CheckAsync(AppUpdate.CurrentVersion, timeout.Token);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (release == null)
            {
                SetStatus("没有更新的正式版。", SettingsStatusKind.Success);
                return;
            }
            ct.ThrowIfCancellationRequested();
            var notes = release.Notes.Length > 500 ? release.Notes[..500] + "…" : release.Notes;
            SetStatus($"发现新版本 {release.Version}。", SettingsStatusKind.Info);
            if (!_confirm($"{VersionLabel} → {release.Version}\n\n{notes}\n\n下载并重启？未保存的设置将丢失。", "更新 CalDesk")) return;
            EnsureUpdateReady();
            SetStatus($"正在连接下载服务器，准备下载 {release.Version}…", SettingsStatusKind.Progress);
            downloading = true;
            // Posted byte counts must never overwrite a later phase or a terminal message.
            var progress = new Progress<DownloadProgress>(value =>
            {
                if (downloading) ShowDownloadProgress(value);
            });
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await AppUpdate.InstallAsync(client, release, EnsureUpdateReady, timeout.Token, progress,
                verifying: () =>
                {
                    downloading = false;
                    UpdateIndeterminate = true;
                    SetStatus("下载完成，正在核对产品和版本…", SettingsStatusKind.Progress);
                },
                installing: () =>
                {
                    InstallingUpdate = true;
                    SetStatus($"正在替换程序并启动 {release.Version}…", SettingsStatusKind.Progress);
                });
            restart = true;
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
                SetStatus("已取消更新。", SettingsStatusKind.Warning);
            else
                SetStatus("检查或下载更新超时，请稍后重试。", SettingsStatusKind.Error);
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Updating CalDesk");
            var message = ex switch
            {
                UnauthorizedAccessException => "程序目录没有写入权限。请将 CalDesk 放入可写目录后重试。",
                HttpRequestException => "无法获取 GitHub 更新，请检查网络后重试。",
                InvalidDataException => "版本信息或下载校验失败，未安装更新。",
                InvalidOperationException => ex.Message,
                _ => "更新失败，请检查程序目录权限和磁盘空间，或手动安装正式版。"
            };
            SetStatus(message, SettingsStatusKind.Error);
        }
        finally
        {
            downloading = false;
            InstallingUpdate = false;
            IsBusy = false;
        }
        if (restart) RestartAfterUpdate?.Invoke();
    }
}
