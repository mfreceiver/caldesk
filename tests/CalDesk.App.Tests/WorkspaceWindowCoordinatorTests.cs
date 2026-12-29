using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.App.Windowing;
using CalDesk.CalDav.Recurrence;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

public sealed class WorkspaceWindowCoordinatorTests
{
    [AvaloniaFact]
    public void FormsShareOneWindowAndOnlyExpandedCanMinimize()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "workspace-shell-test-" + Guid.NewGuid().ToString("N")));
        var session = new TodoSession(fixture.Harness.Store.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(null), () => { });
        var reader = new WorkspaceReader(fixture.Harness.Store, new CalendarViewService(new IcalRecurrenceExpander()), session, settings.Current);
        var actions = new WorkspaceActions(session, _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var view = new WorkspaceView(reader, actions);
        var platform = new FakeGadgetWindowPlatform();
        var newEvents = 0;
        var newTasks = 0;
        var manualSyncs = 0;
        using var coordinator = new WorkspaceWindowCoordinator(settings, view, () => { }, () => { },
            () => newEvents++, () => newTasks++, () => manualSyncs++, platform);
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        Dispatcher.UIThread.RunJobs();
        var window = coordinator.Window;
        void MinimizeAndRestore(WindowState expected)
        {
            var minimize = window.GetVisualDescendants().OfType<Button>().Single(x => AutomationProperties.GetAutomationId(x) == "WorkspaceMinimize");
            Assert.True(minimize.IsEffectivelyVisible);
            minimize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.True(window.ShowInTaskbar);
            Assert.Null(coordinator.VisibleWindow);
            coordinator.ToggleVisibility();
            Assert.Equal(expected, window.WindowState);
            Assert.False(window.ShowInTaskbar);
        }
        Assert.False(window.CanMinimize);
        Assert.Single(platform.Attached);
        Assert.Same(window, coordinator.VisibleWindow);
        Assert.Equal(320, window.MinWidth);
        Assert.Equal(320, window.Width);
        Assert.Equal(320, window.MaxWidth);
        Assert.Equal(520, window.Height);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.N, KeyModifiers = KeyModifiers.Control });
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.T, KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift });
        Assert.Equal(1, newEvents);
        Assert.Equal(1, newTasks);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F5 });
        Assert.Equal(1, manualSyncs);
        var syncNow = window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "WorkspaceSyncNow");
        Assert.True(syncNow.IsEffectivelyVisible);
        syncNow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        coordinator.SetSyncStatus("同步中…", syncing: true);
        Assert.False(syncNow.IsEnabled);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F5 });
        Assert.Equal(2, manualSyncs);
        coordinator.SetSyncStatus("同步于·12:34");
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "同步于·12:34"));
        var handle = window.GetVisualDescendants().OfType<Control>().Single(b => AutomationProperties.GetAutomationId(b) == "WorkspaceDragArea");
        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(handle);
        Assert.Equal(Avalonia.Automation.Peers.AutomationControlType.Text, peer!.GetAutomationControlType());
        Assert.True(handle.Bounds.Width >= 80 && handle.Bounds.Height >= 30);
        var status = window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "WorkspaceSyncStatus");
        Assert.Equal("同步状态：同步于·12:34", AutomationProperties.GetName(status));
        var gadget = platform.Attached[0];
        gadget.BeginDrag();
        gadget.MoveByDrag(window, new PixelPoint(100, 320));
        gadget.EndDrag();
        Toggle(view);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(window, coordinator.VisibleWindow);
        Assert.True(syncNow.IsEffectivelyVisible);
        Assert.True(syncNow.IsEnabled);
        Assert.True(window.CanMinimize);
        Assert.False(window.CanMaximize);
        MinimizeAndRestore(WindowState.Normal);
        Assert.Equal(760, window.MinWidth);
        Assert.Equal(1200, window.Width);
        Assert.Equal(800, window.Height);
        var initialOrigin = window.Position;
        Assert.True(initialOrigin.Y + window.Height <= platform.ScreenList[0].WorkingArea.Bottom);
        Assert.Equal(initialOrigin.X, settings.Current.ExpandedWorkspaceGeometry.LeftPx);
        Assert.Equal(initialOrigin.Y, settings.Current.ExpandedWorkspaceGeometry.TopPx);
        var primary = platform.ScreenList[0];
        window.WindowState = WindowState.Maximized;
        platform.ScreenList[0] = primary with { WorkingArea = new PixelRect(0, 0, 1280, 720) };
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.Position.X + window.Width <= 1280);
        Assert.True(window.Position.Y + window.Height <= 720);
        platform.ScreenList[0] = primary;
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(initialOrigin, window.Position);
        Assert.Equal(800, window.Height);
        gadget.BeginDrag();
        gadget.IsUserSizing = true;
        HeadlessPlatform.ReportResize(window, new Size(1100, 700), WindowResizeReason.User);
        gadget.EndDrag();
        Assert.Equal(initialOrigin.X, settings.Current.ExpandedWorkspaceGeometry.LeftPx);
        Assert.Equal(initialOrigin.Y, settings.Current.ExpandedWorkspaceGeometry.TopPx);
        gadget.BeginDrag();
        gadget.MoveByDrag(window, new PixelPoint(-1600, 200));
        gadget.EndDrag();
        var secondScreen = platform.ScreenList[1];
        platform.ScreenList.RemoveAt(1);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.NotEqual(new PixelPoint(-1600, 200), window.Position);
        platform.ScreenList.Add(secondScreen);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new PixelPoint(-1600, 200), window.Position);
        window.WindowState = WindowState.Maximized;
        Assert.False(settings.Current.ExpandedWorkspaceMaximized);
        Toggle(view);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.Equal(new PixelPoint(100, 320), window.Position);
        Toggle(view);
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.Equal(-1600, settings.Current.ExpandedWorkspaceGeometry.LeftPx);
        Assert.Equal(100, settings.Current.CompactWorkspaceGeometry.LeftPx);
        var exits = 0;
        coordinator.ExitRequested += (_, _) => exits++;
        window.Close();
        Assert.Same(window, coordinator.VisibleWindow);
        Assert.Equal(0, exits);
        coordinator.HideOnClose = true;
        window.Close();
        Assert.Equal(0, exits);
        Assert.Null(coordinator.VisibleWindow);
        coordinator.RestoreIfHidden();
        Assert.Same(window, coordinator.VisibleWindow);
        coordinator.RestoreIfHidden();
        Assert.Same(window, coordinator.VisibleWindow);
        coordinator.AllowExit = true;
        window.Close();
        Assert.Equal(1, exits);
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    [AvaloniaFact]
    public void LegacyMaximizedStateRestoresNormalOnSecondaryScreenAfterRestart()
    {
        using var fixture = new CalendarViewFixture();
        var directory = Path.Combine(Environment.CurrentDirectory, ".build", "workspace-restart-" + Guid.NewGuid().ToString("N"));
        var session = new TodoSession(fixture.Harness.Store.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(null), () => { });
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<CalDesk.Core.Models.OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(session, _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var platform = new FakeGadgetWindowPlatform();
        platform.ScreenList[1] = platform.ScreenList[1] with { Scaling = 1 };
        PixelPoint? origin = null;
        foreach (var restart in new[] { false, true })
        {
            var settings = new SettingsService(directory);
            settings.Load();
            var view = new WorkspaceView((_, _, _) => Task.FromResult(data), actions);
            using var coordinator = new WorkspaceWindowCoordinator(settings, view, () => { }, () => { }, () => { }, () => { }, () => { }, platform);
            coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
            Dispatcher.UIThread.RunJobs();
            var window = coordinator.Window;
            if (!restart)
            {
                window.Position = new PixelPoint(-480, 440);
                Toggle(view);
                Dispatcher.UIThread.RunJobs();
                origin = window.Position;
                Assert.True(origin.Value.X < 0);
                settings.Current.ExpandedWorkspaceMaximized = true;
                settings.Save(settings.Current);
            }
            else
            {
                Assert.Equal(WindowState.Normal, window.WindowState);
                window.WindowState = WindowState.Normal;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(origin, window.Position);
            }
            coordinator.AllowExit = true;
            window.Close();
        }
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [AvaloniaFact]
    public void SyncFailureIsShownAndClearedOnTheWorkspace()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "workspace-partial-" + Guid.NewGuid().ToString("N")));
        var session = new TodoSession(fixture.Harness.Store.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(null), () => { });
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<CalDesk.Core.Models.OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());
        var actions = new WorkspaceActions(session, _ => { }, _ => { }, _ => { }, _ => { }, () => { });
        var view = new WorkspaceView((_, _, _) => Task.FromResult(data), actions);
        using var coordinator = new WorkspaceWindowCoordinator(settings, view, () => { }, () => { }, () => { }, () => { }, () => { }, new FakeGadgetWindowPlatform());
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        Dispatcher.UIThread.RunJobs();
        var warning = view.FindControl<TextBlock>("Warning")!;
        coordinator.SetSyncPartial(true);
        Assert.True(warning.IsVisible);
        coordinator.SetSyncPartial(false);
        Assert.False(warning.IsVisible);
        coordinator.AllowExit = true;
        coordinator.Window.Close();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [AvaloniaFact]
    public void LegacyLockedGeometryMigratesAndBothFormsUseNormalMode()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(Path.Combine(Environment.CurrentDirectory, ".build", "workspace-migrate-" + Guid.NewGuid().ToString("N")));
        settings.Current.WindowMode = WindowMode.Desktop;
        settings.Current.LockedPosition = true;
        settings.Current.WindowWidth = 370;
        settings.Current.WindowHeight = 610;
        settings.Current.WindowLeftPx = 80;
        settings.Current.WindowTopPx = 90;
        settings.Current.MonthWindowWidth = 1000;
        settings.Current.MonthWindowHeight = 700;
        settings.Current.MonthWindowLeftPx = 200;
        settings.Current.MonthWindowTopPx = 100;
        var session = new TodoSession(fixture.Harness.Store.Todos, _ => Task.FromResult<CalDesk.Core.Models.Account?>(null), () => { });
        var data = new WorkspaceData(new Dictionary<DateOnly, IReadOnlyList<CalDesk.Core.Models.OccurrenceItem>>(), [], [], [], new Dictionary<Guid, string>());
        var view = new WorkspaceView((_, _, _) => Task.FromResult(data), new WorkspaceActions(session, _ => { }, _ => { }, _ => { }, _ => { }, () => { }));
        var platform = new FakeGadgetWindowPlatform();
        using var coordinator = new WorkspaceWindowCoordinator(settings, view, () => { }, () => { }, () => { }, () => { }, () => { }, platform);
        coordinator.ShowInitialView(new ClassicDesktopStyleApplicationLifetime());
        Dispatcher.UIThread.RunJobs();
        var window = coordinator.Window;
        Assert.Equal(320, window.Width);
        Assert.Equal(610, window.Height);
        Assert.Equal(new PixelPoint(80, 90), window.Position);
        Assert.False(window.IsPositionLocked);
        Assert.Equal(WindowMode.Normal, platform.Attached[0].Modes[^1]);
        Assert.Equal(1, platform.Attached[0].Activations);
        Toggle(view);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1000, window.Width);
        Assert.Equal(double.PositiveInfinity, window.MaxWidth);
        Assert.Equal(new PixelPoint(200, 100), window.Position);
        Assert.Equal(WindowMode.Normal, platform.Attached[0].Modes[^1]);
        Assert.Equal(2, platform.Attached[0].Activations);
        settings.Current.CompactWorkspaceGeometry.Width = 900;
        Toggle(view);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(320, window.Width);
        Assert.Equal(320, window.MaxWidth);
        Assert.Equal(610, window.Height);
        platform.RaiseScreensChanged();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(320, window.Width);
        Assert.Equal(WindowMode.Normal, platform.Attached[0].Modes[^1]);
        Assert.Equal(new PixelPoint(80, 90), window.Position);
        coordinator.AllowExit = true;
        window.Close();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void Toggle(WorkspaceView view)
    {
        var button = TopLevel.GetTopLevel(view)!.GetVisualDescendants().OfType<Button>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "WorkspaceToggle");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

}
