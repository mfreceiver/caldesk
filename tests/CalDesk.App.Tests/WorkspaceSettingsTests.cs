using System.IO;
using CalDesk.App.Models;
using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class WorkspaceSettingsTests
{
    [Fact]
    public void WorkspaceFormsRoundTripIndependently()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "workspace-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new AppSettings
            {
                WorkspaceCompact = false,
                CompactWorkspaceGeometry = new WorkspaceGeometry { Width = 340, Height = 520, LeftPx = 10, TopPx = 20 },
                ExpandedWorkspaceGeometry = new WorkspaceGeometry { Width = 1200, Height = 800, LeftPx = -500, TopPx = 40 },
                ExpandedWorkspaceMaximized = true,
            };
            new SettingsService(directory).SaveOrThrow(settings);
            var loaded = new SettingsService(directory).Load();
            Assert.False(loaded.WorkspaceCompact);
            Assert.Equal(340, loaded.CompactWorkspaceGeometry.Width);
            Assert.Equal(20, loaded.CompactWorkspaceGeometry.TopPx);
            Assert.Equal(1200, loaded.ExpandedWorkspaceGeometry.Width);
            Assert.Equal(-500, loaded.ExpandedWorkspaceGeometry.LeftPx);
            Assert.True(loaded.ExpandedWorkspaceMaximized);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
