using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

public sealed class ResizeSessionTests
{
    [AvaloniaFact]
    public void EndingAResize_CommitsOnlyTheLastUserClientSize()
    {
        var window = new Window { Width = 400, Height = 500 };
        var drag = new FakeGadgetWindow();
        var commits = new List<(Size?, ResizeSession.UserMove?)>();
        using var session = new ResizeSession(window, drag, (size, move) => commits.Add((size, move)), _ => 1,
            action => new ManualDebouncedAction(action));
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            drag.BeginDrag();
            drag.IsUserSizing = true;
            var boundsAtResize = new List<Size>();
            window.Resized += (_, args) =>
            {
                if (args.Reason == WindowResizeReason.User)
                    boundsAtResize.Add(window.Bounds.Size);
            };
            HeadlessPlatform.ReportResize(window, new Size(440, 540), WindowResizeReason.User);
            drag.IsUserSizing = true;
            HeadlessPlatform.ReportResize(window, new Size(460, 560), WindowResizeReason.User);
            // Inside Resized, Avalonia has yet to arrange the new bounds.
            Assert.Equal([new Size(400, 500), new Size(440, 540)], boundsAtResize);
            Assert.Equal(new Size(460, 560), window.ClientSize);
            HeadlessPlatform.ReportResize(window, new Size(480, 580), WindowResizeReason.Layout);
            HeadlessPlatform.ReportResize(window, new Size(420, 520), WindowResizeReason.User);
            Assert.Empty(commits);

            drag.EndDrag();
            session.CommitNow();

            Assert.Equal((new Size(460, 560), null), Assert.Single(commits));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PausingAResize_CommitsTheUserSampleOnce_EvenAfterADpiResize()
    {
        var window = new Window { Width = 400, Height = 500 };
        var drag = new FakeGadgetWindow();
        var commits = new List<Size?>();
        ManualDebouncedAction? debounce = null;
        using var session = new ResizeSession(window, drag, (size, _) => commits.Add(size), _ => 1,
            action => debounce = new ManualDebouncedAction(action));
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            drag.BeginDrag();
            drag.IsUserSizing = true;
            HeadlessPlatform.ReportResize(window, new Size(500, 600), WindowResizeReason.User);
            HeadlessPlatform.ReportResize(window, new Size(333, 400), WindowResizeReason.DpiChange);
            Assert.Equal(1, debounce!.Triggers);

            debounce.Fire();
            drag.EndDrag();
            debounce.Fire();
            session.CommitNow();

            Assert.Equal(new Size(500, 600), Assert.Single(commits));
        }
        finally
        {
            window.Close();
        }
    }
}
