namespace CalDesk.App.Tests;

public sealed class SingleInstanceTests
{
    [Fact]
    public void DuplicateLaunchSkipsDesktopUntilFirstInstanceExits()
    {
        var name = $"CalDesk.Tests.{Guid.NewGuid():N}";
        using var restore = new AutoResetEvent(false);
        int starts = 0;
        int StartDesktop() => ++starts;

        int result = Program.RunSingleInstance(name, restore, () =>
        {
            int first = StartDesktop();
            Assert.Equal(0, Program.RunSingleInstance(name, restore, StartDesktop));
            Assert.Equal(1, starts);
            Assert.True(restore.WaitOne(0));
            return first;
        });

        Assert.Equal(1, result);
        Assert.Equal(2, Program.RunSingleInstance(name, restore, StartDesktop));
        Assert.False(restore.WaitOne(0));
    }
}
