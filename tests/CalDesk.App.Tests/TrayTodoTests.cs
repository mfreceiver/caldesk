using CalDesk.App.Services;

namespace CalDesk.App.Tests;

public sealed class TrayTodoTests
{
    [Fact]
    public void NewTodo_DispatchesOnUiThreadWithoutRestoringForeground()
    {
        var calls = new List<string>();
        Action other = () => calls.Add("other");
        var commands = new TrayCommands(other, other, () => calls.Add("todo"), other, other, other, other, other);
        var item = Assert.Single(TrayMenuItems.Create(commands), x => x?.Label == "新建待办")!;
        var ui = new Queue<Action>();
        var dispatch = new TrayMenuDispatch(ui.Enqueue, () => 1);

        dispatch.Show(1, () => (item.Command, item.Restore), () => calls.Add("restore"));

        Assert.Empty(calls);
        ui.Dequeue()();
        Assert.Equal(["todo"], calls);
    }
}
