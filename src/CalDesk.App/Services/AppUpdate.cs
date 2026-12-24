using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using CalDesk.App.Diagnostics;

namespace CalDesk.App.Services;

/// <summary>Updates the portable executable in its own directory. No elevation or shell.</summary>
internal static class AppUpdate
{
    private const string RestartSwitch = "--after-update";

    public static Version CurrentVersion
    {
        get
        {
            var value = typeof(AppUpdate).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
            var file = Version.Parse(value);
            return new Version(file.Major, file.Minor, file.Build);
        }
    }

    public static string DisplayVersion => typeof(AppUpdate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    private static string? PortableExecutable =>
        Environment.ProcessPath is { } path &&
        string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) &&
        !File.Exists(Path.Combine(AppContext.BaseDirectory, "CalDesk.dll")) ? path : null;

    public static Task CleanupAfterStartupAsync() => OperatingSystem.IsWindows() && PortableExecutable is { } path
        ? Task.Run(() => CleanupPrevious(path, CurrentVersion))
        : Task.CompletedTask;

    internal static void CleanupPrevious(string path, Version current)
    {
        var prefix = Path.GetFileName(path) + ".previous";
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, prefix + "*"))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = name[prefix.Length..];
            if (suffix.Length != 0 && (suffix.Length != 33 || suffix[0] != '.' ||
                !Guid.TryParseExact(suffix.AsSpan(1), "N", out _))) continue;
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var info = FileVersionInfo.GetVersionInfo(file);
                if (info.ProductName == "CalDesk" && new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) < current)
                    File.Delete(file);
            }
            catch (Exception ex)
            {
                StartupLog.Log(ex, "Cleaning up previous CalDesk executable");
            }
        }
    }

    public static async Task InstallAsync(ReleaseClient client, AppRelease release, Action ensureReady,
        CancellationToken ct, IProgress<DownloadProgress> progress, Action verifying, Action installing)
    {
        if (!OperatingSystem.IsWindows() || PortableExecutable is not { } path)
            throw new InvalidOperationException("仅支持 Windows 单文件版原地更新。");
        if (release.Version <= CurrentVersion) throw new InvalidOperationException("只能安装更高版本。");
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".download";
        await client.DownloadAsync(release, staged, ct, progress);
        try
        {
            verifying();
            var info = FileVersionInfo.GetVersionInfo(staged);
            if (info.ProductName != "CalDesk" || new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != release.Version)
                throw new InvalidDataException("下载文件的产品或版本与发布信息不一致。");
            ct.ThrowIfCancellationRequested();
            ensureReady();
            installing();
            await ReplaceAsync(path, staged, StartReplacementAsync);
        }
        finally { File.Delete(staged); }
    }

    internal static async Task ReplaceAsync(string path, string staged, Func<string, Task> start)
    {
        // Windows allows renaming a running image, but cannot overwrite its mapped bytes.
        var backup = path + ".previous";
        if (File.Exists(backup)) backup += "." + Guid.NewGuid().ToString("N");
        File.Move(path, backup);
        var installed = false;
        try
        {
            File.Move(staged, path);
            installed = true;
            await start(path);
        }
        catch
        {
            if (installed) File.Move(path, staged);
            File.Move(backup, path);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task StartReplacementAsync(string path)
    {
        var id = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, "CalDesk-" + id);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            ArgumentList = { RestartSwitch, Environment.ProcessId.ToString(), id }
        };
        using var next = Process.Start(start) ?? throw new IOException("无法启动新版本。");
        if (!await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(15))))
            throw new IOException("新版本启动超时，已尝试还原原版本。");
    }

    [SupportedOSPlatform("windows")]
    internal static bool WaitForPrevious(string[] args)
    {
        if (args is not [RestartSwitch, var parent, var id]) return true;
        if (!int.TryParse(parent, out var pid) || !Guid.TryParseExact(id, "N", out _)) return false;
        using var previous = Process.GetProcessById(pid);
        using var ready = EventWaitHandle.OpenExisting("CalDesk-" + id);
        ready.Set();
        return previous.WaitForExit(30000);
    }
}
