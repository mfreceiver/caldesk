using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CommunityToolkit.Mvvm.Input;

namespace CalDesk.App.ViewModels;

public sealed partial class SettingsViewModel
{
    public string VersionLabel => $"CalDesk {AppUpdate.DisplayVersion}";
    public string ShortVersionLabel => $"CalDesk {AppUpdate.DisplayVersion.Split('+')[0]}";
    internal Func<HttpClient> CreateUpdateClient { get; init; } = () => new HttpClient();
    internal Action EnsureUpdateReady { get; set; } = () => throw new InvalidOperationException("当前环境无法安装更新。");
    internal Action? RestartAfterUpdate { get; set; }

    [RelayCommand(CanExecute = nameof(CanEdit), IncludeCancelCommand = true)]
    private async Task CheckUpdateAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true;
        var restart = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var http = CreateUpdateClient();
            StatusText = "正在检查 GitHub 正式版…";
            var client = new ReleaseClient(http);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var release = await client.CheckAsync(AppUpdate.CurrentVersion, timeout.Token);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (release == null)
            {
                StatusText = "没有更新的正式版。";
                return;
            }
            ct.ThrowIfCancellationRequested();
            var notes = release.Notes.Length > 500 ? release.Notes[..500] + "…" : release.Notes;
            StatusText = $"发现新版本 {release.Version}。";
            if (!_confirm($"{VersionLabel} → {release.Version}\n\n{notes}\n\n下载并重启？未保存的设置将丢失。", "更新 CalDesk")) return;
            EnsureUpdateReady();
            StatusText = $"正在下载并校验 {release.Version}…";
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            await AppUpdate.InstallAsync(client, release, EnsureUpdateReady, timeout.Token);
            restart = true;
        }
        catch (OperationCanceledException)
        {
            StatusText = ct.IsCancellationRequested ? "已取消更新。" : "检查或下载更新超时，请稍后重试。";
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Updating CalDesk");
            StatusText = ex switch
            {
                UnauthorizedAccessException => "程序目录没有写入权限。请将 CalDesk 放入可写目录后重试。",
                HttpRequestException => "无法获取 GitHub 更新，请检查网络后重试。",
                InvalidDataException => "版本信息或下载校验失败，未安装更新。",
                InvalidOperationException => ex.Message,
                _ => "更新失败，请检查程序目录权限和磁盘空间，或手动安装正式版。"
            };
        }
        finally { IsBusy = false; }
        if (restart) RestartAfterUpdate?.Invoke();
    }
}
