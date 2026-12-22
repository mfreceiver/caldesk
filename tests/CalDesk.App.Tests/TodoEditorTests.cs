using CalDesk.App.Services;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public class TodoEditorTests
{
    private static TodoEditor Draft(string description)
    {
        const string raw = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:a\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var draft = new TodoEditor(new CalendarInfo(), (TodoItem)typeof(TodoItem).GetMethod("Parse", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [new RemoteEventEntry("/a", "\"v1\"", raw)])!);
        draft.Description = description;
        return draft;
    }

    [Fact]
    public void EditingAndMovingPreserveMarkersAndWhitespace()
    {
        var draft = Draft("  - [X] first\r\n\r\n- [ ] second\r\n");
        draft.SetStep(1, "changed", false);
        Assert.Equal("  - [X] first\r\n\r\n- [ ] changed\r\n", draft.Description);
        draft.MoveStep(0, 1);
        Assert.Equal("- [ ] changed\r\n\r\n  - [X] first\r\n", draft.Description);
    }

    [Fact]
    public void ConversionPreservesExistingMarkers()
    {
        var draft = Draft("  - [X] done\nplain");
        draft.ConvertToSteps();
        Assert.Equal("  - [X] done\n- [ ] plain", draft.Description);
    }
    [Fact]
    public void UndoKeepsLaterEditsAndOriginalMarker()
    {
        var draft = Draft("  - [X] first\n- [ ] second");
        draft.DeleteStep(0);
        draft.SetStep(0, "edited", false);
        draft.UndoDelete();
        Assert.Equal("  - [X] first\n- [ ] edited", draft.Description);
    }

    [Fact]
    public void MultilinePastePreservesPastedMarkers()
    {
        var draft = Draft("- [ ] ");
        draft.SetStep(0, "- [X] done\nnext", false);
        Assert.Equal("- [X] done\n- [ ] next", draft.Description);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ConversionButtonCannotOverwriteExistingSteps()
    {
        var draft = Draft("- [ ] original");
        var window = new CalDesk.App.Views.TodoEditorWindow(draft);
        window.Show();
        try
        {
            var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Button>().Single(x => Equals(x.Content, "逐行转为步骤（预览）"));
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Assert.Equal("- [ ] original", draft.Description);
        }
        finally { window.Close(); }
    }
}
