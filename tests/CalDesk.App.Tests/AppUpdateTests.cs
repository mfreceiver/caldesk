using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class AppUpdateTests
{
    [Fact]
    public void SuccessfulStartupRemovesOnlyOlderCalDeskBackups()
    {
        var folder = Path.Combine(Environment.CurrentDirectory, ".build", "update cleanup " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "CalDesk.exe");
            var backup = path + ".previous";
            var numbered = backup + "." + Guid.NewGuid().ToString("N");
            var unrelated = backup + ".manual";
            var foreign = backup + "." + Guid.NewGuid().ToString("N");
            foreach (var file in new[] { path, backup, numbered, unrelated })
                File.Copy(typeof(AppUpdate).Assembly.Location, file);
            File.WriteAllText(foreign, "unrelated");
            AppUpdate.CleanupPrevious(path, AppUpdate.CurrentVersion);
            Assert.True(File.Exists(backup));
            Assert.True(File.Exists(numbered));

            AppUpdate.CleanupPrevious(path, new Version(AppUpdate.CurrentVersion.Major + 1, 0, 0));
            Assert.False(File.Exists(backup));
            Assert.False(File.Exists(numbered));
            Assert.True(File.Exists(path));
            Assert.True(File.Exists(unrelated));
            Assert.Equal("unrelated", File.ReadAllText(foreign));
        }
        finally { Directory.Delete(folder, true); }
    }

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
