using CalDesk.CalDav;

namespace CalDesk.Tests;

public class TodoChecklistTests
{
    [Fact]
    public void TogglePreservesWhitespaceAndDuplicateLines()
    {
        const string text = "  - [X] 发票\r\n\r\n- [ ] 发票\r\n";
        var items = TodoChecklist.Parse(text)!;
        Assert.Equal(2, items.Count);
        Assert.True(items[0].Completed);
        Assert.Equal("  - [X] 发票\r\n\r\n- [x] 发票\r\n", TodoChecklist.Toggle(text, 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData("- [ ] 任务\n普通备注")]
    public void NotesAreNeverImplicitlyConverted(string text)
    {
        Assert.Null(TodoChecklist.Parse(text));
        Assert.Equal(text, TodoChecklist.Toggle(text, 0));
    }
}
