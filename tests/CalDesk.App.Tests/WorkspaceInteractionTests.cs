using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public sealed class WorkspaceInteractionTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void MonthGridSelectsDayAndContiguousRangeWithRealMouse(bool doubleClick)
    {
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(new TodoSession(_ => Task.FromResult<CalDesk.CalDav.CalDavClient?>(null)),
            _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var view = new WorkspaceView((_, _, _) => Task.FromResult(data), actions);
        view.SetCompact(false);
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Point Day(DateOnly date)
            {
                var cell = view.GetVisualDescendants().OfType<TextBlock>().Single(x =>
                    AutomationProperties.GetAutomationId(x) == $"WorkspaceDay-{date:yyyy-MM-dd}");
                return cell.TranslatePoint(new Point(3, 6), window)!.Value;
            }
            void Drag(DateOnly a, DateOnly b)
            {
                var start = Day(a);
                var end = Day(b);
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end);
                window.MouseUp(end, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            var target = new DateOnly(view.State.Selected.Year, view.State.Selected.Month, 10);
            Drag(target, target);
            Assert.Equal(target, view.State.Selected);
            if (doubleClick)
            {
                Drag(target, target);
                Assert.Equal(WorkspaceMode.Day, view.State.Mode);
                Assert.Equal(target, view.State.Selected);
                return;
            }
            Drag(target.AddDays(4), target.AddDays(1));
            Assert.Equal(WorkspaceMode.List, view.State.Mode);
            Assert.Equal(target.AddDays(1), view.State.Start);
            Assert.Equal(target.AddDays(4), view.State.End);
        }
        finally { window.Close(); }
    }
}
