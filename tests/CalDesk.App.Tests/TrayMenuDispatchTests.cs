using System.Collections.Concurrent;
using CalDesk.App.Services;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

public sealed class TrayMenuDispatchTests
{
    [Theory]
    [InlineData(true, 1, true)]
    [InlineData(true, 3, false)]
    [InlineData(false, 1, false)]
    public void Selection_FinishesCommandBeforeCheckingForeground(bool giveBack, int foregroundAfter, bool restored)
    {
        var ui = new Queue<Action>();
        nint foreground = 2;
        var dispatch = new TrayMenuDispatch(ui.Enqueue, () => foreground);
        var calls = new List<string>();
        dispatch.Show(1, () =>
        {
            foreground = 1;
            Assert.Empty(ui);
            return (() =>
            {
                calls.Add("command");
                foreground = foregroundAfter;
            }, giveBack);
        }, () => calls.Add("restore"));

        Assert.Empty(calls);
        ui.Dequeue()();
        Assert.Equal(restored ? ["command", "restore"] : new[] { "command" }, calls);
    }

    [Theory]
    [InlineData(0, false, false, 10)]
    [InlineData(1, true, false, 10)]
    [InlineData(2, true, true, 10)]
    [InlineData(3, false, false, 10)]
    [InlineData(4, true, false, 4)]
    public void ForegroundHistory_PreservesTheWorkingWindowAcrossTrayActivation(
        int current, bool visible, bool traySurface, int expected)
    {
        var last = new Win32.ForegroundTarget(10, 11, 12);
        var next = new Win32.ForegroundTarget(current, 21, 22);
        var result = Win32.RememberTrayTarget(last, next, 1, visible, traySurface);
        Assert.Equal(expected == 10 ? last : next, result);
    }

    [Fact]
    public void Cancel_OnlyLatestMenuMayRestore()
    {
        var ui = new Queue<Action>();
        var dispatch = new TrayMenuDispatch(ui.Enqueue, () => 1);
        var restored = new List<int>();
        dispatch.Show(1, () => (null, true), () => restored.Add(1));
        dispatch.Show(1, () =>
        {
            ui.Dequeue()();
            Assert.Empty(restored);
            return (null, true);
        }, () => restored.Add(2));
        ui.Dequeue()();
        Assert.Equal([2], restored);
    }

    [Fact]
    public void NewMenu_WaitsForAnInProgressHandBack()
    {
        var ui = new Queue<Action>();
        var order = new ConcurrentQueue<string>();
        var checkingForeground = new ManualResetEventSlim();
        var releaseCheck = new ManualResetEventSlim();
        var firstCheck = true;

        nint foreground()
        {
            if (!firstCheck)
                return 1;
            firstCheck = false;
            checkingForeground.Set();
            releaseCheck.Wait(TimeSpan.FromSeconds(10));
            return 1;
        }

        var dispatch = new TrayMenuDispatch(ui.Enqueue, foreground);
        dispatch.Show(1, () => (null, true), () => order.Enqueue("restore-1"));
        var uiThread = new Thread(() => ui.Dequeue()()) { IsBackground = true };
        uiThread.Start();
        Assert.True(checkingForeground.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "the hand-back never reached its foreground check");

        // The tray thread opens a second menu while the first selection is being handed back.
        var trayThread = new Thread(() => dispatch.Show(1,
            () => { order.Enqueue("menu-2"); return (null, false); }, () => order.Enqueue("never")))
        { IsBackground = true };
        trayThread.Start();
        Assert.False(trayThread.Join(TimeSpan.FromMilliseconds(300)), "the second menu started during the first hand-back");
        Assert.Empty(order);

        releaseCheck.Set();
        Assert.True(uiThread.Join(TimeSpan.FromSeconds(10)));
        Assert.True(trayThread.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(["restore-1", "menu-2"], order.ToArray());

        ui.Dequeue()();
        Assert.Equal(["restore-1", "menu-2"], order.ToArray());
    }
}
