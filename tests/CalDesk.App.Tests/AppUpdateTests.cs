using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class AppUpdateTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplaceKeepsPreviousBuildOrRestoresItIfRelaunchFails(bool succeeds)
    {
        var folder = Path.Combine(Environment.CurrentDirectory, ".build", "update test " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "CalDesk.exe");
            var staged = path + ".download";
            File.WriteAllText(path, "old");
            File.WriteAllText(staged, "new");
            Task Start(string exe)
            {
                Assert.Equal(path, exe);
                Assert.Equal("new", File.ReadAllText(exe));
                return succeeds ? Task.CompletedTask : Task.FromException(new IOException("failed to start"));
            }
            if (succeeds)
            {
                await AppUpdate.ReplaceAsync(path, staged, Start);
                Assert.Equal("new", File.ReadAllText(path));
                Assert.Equal("old", File.ReadAllText(path + ".previous"));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => AppUpdate.ReplaceAsync(path, staged, Start));
                Assert.Equal("old", File.ReadAllText(path));
            }
        }
        finally { Directory.Delete(folder, true); }
    }
}
