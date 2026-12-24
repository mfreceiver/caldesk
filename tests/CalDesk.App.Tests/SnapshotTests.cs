using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>
/// Snapshot harness for visual review of the migrated views. It does not ship and asserts nothing
/// about pixels: unless <c>CALDESK_SNAPSHOT_DIR</c> is set, every test returns at once. With the
/// variable set, each test seeds the representative week through <see cref="CalendarViewFixture"/>,
/// shows the window at the size the design gives it (week 330×600, month 380×640, month wide 520
/// wide; a month grows to the minimum height its bottom limits derive, as the real platform does),
/// lets the layout settle, captures the rendered frame with Skia and saves it as
/// <c>&lt;window&gt;-&lt;theme&gt;-&lt;fontsize&gt;[-wide].png</c> in that directory.
/// </summary>
public sealed class SnapshotTests
{
    private const string DirectoryVariable = "CALDESK_SNAPSHOT_DIR";

    private static readonly (AppThemeMode Theme, FontSizeLevel FontSize, string Name)[] Looks =
    [
        (AppThemeMode.Light, FontSizeLevel.Small, "Light-S"),
        (AppThemeMode.Light, FontSizeLevel.Medium, "Light-M"),
        (AppThemeMode.Light, FontSizeLevel.Large, "Light-L"),
        (AppThemeMode.Dark, FontSizeLevel.Small, "Dark-S"),
        (AppThemeMode.Dark, FontSizeLevel.Medium, "Dark-M"),
        (AppThemeMode.Dark, FontSizeLevel.Large, "Dark-L"),
    ];

    [AvaloniaFact]
    public Task Week() => Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } directory
        ? CaptureWeek(directory)
        : Task.CompletedTask;

    [AvaloniaFact]
    public Task Month() => Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } directory
        ? CaptureMonth(directory)
        : Task.CompletedTask;

    [AvaloniaFact]
    public Task Dialogs() => Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } directory
        ? CaptureDialogs(directory)
        : Task.CompletedTask;

    private static async Task CaptureDialogs(string directory)
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            app.ApplyFontSize(FontSizeLevel.Medium);

            var events = new EventService(store.Events, store.SyncOperations, store);
            var calendars = await store.Calendars.GetAllAsync();
            var quickAdd = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars.ToList(), _ => false);
            quickAdd.InitializeForCreate(fixture.Today, fixture.Work);
            app.ApplyTheme(AppThemeMode.Light);
            Save(new QuickAddWindow { DataContext = quickAdd }, Path.Combine(directory, "quickadd-Light-M.png"));
            var todo = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, []);
            todo.InitializeForCreate(fixture.Today, null);
            todo.IsTodo = true;
            todo.TodoLists = [fixture.Work];
            todo.TodoDue = fixture.Today.ToDateTime(TimeOnly.MinValue);
            Save(new QuickAddWindow { DataContext = todo }, Path.Combine(directory, "todo-empty.png"));
            todo.SelectedTodoList = fixture.Work;
            todo.Title = "整理本周会议记录";
            Save(new QuickAddWindow { DataContext = todo, ConfirmDiscardTodo = () => true }, Path.Combine(directory, "todo.png"));
            Save(new TodoEditorWindow(TodoEditorDraftRegressionTests.Draft("- [ ] 整理会议记录\n- [x] 收集资料")), Path.Combine(directory, "todo-editor.png"));
            quickAdd.MoreCommand.Execute(null);
            Save(new QuickAddWindow { DataContext = quickAdd }, Path.Combine(directory, "quickadd-Light-M-advanced.png"));

            // Both time boxes empty (the automatic end follows a cleared start, D4) and the empty
            // mask in the large dark look, to check `--:--` still fits the 64px column.
            quickAdd.StartTime = null;
            app.ApplyTheme(AppThemeMode.Light);
            Save(new QuickAddWindow { DataContext = quickAdd }, Path.Combine(directory, "quickadd-Light-M-time-editing.png"));
            app.ApplyTheme(AppThemeMode.Dark);
            app.ApplyFontSize(FontSizeLevel.Large);
            Save(new QuickAddWindow { DataContext = todo, ConfirmDiscardTodo = () => true }, Path.Combine(directory, "todo-dark.png"));
            Save(new QuickAddWindow { DataContext = quickAdd }, Path.Combine(directory, "quickadd-Dark-L.png"));
            app.ApplyFontSize(FontSizeLevel.Medium);

            var credentials = new TestCredentialStore();
            var settings = new SettingsViewModel(store, new SettingsService(Path.Combine(directory, "settings-" + Guid.NewGuid().ToString("N"))),
                credentials, new CalDavClientFactory(credentials), fixture.Harness.Runner, _ => { }, _ => { }, (_, _) => false);
            await settings.InitializeAsync();
            app.ApplyTheme(AppThemeMode.Light);
            Save(new SettingsWindow { DataContext = settings }, Path.Combine(directory, "settings-Light-M.png"));
            app.ApplyTheme(AppThemeMode.Dark);
            Save(new SettingsWindow { DataContext = settings }, Path.Combine(directory, "settings-Dark-M.png"));

            app.ApplyTheme(AppThemeMode.Light);
            Save(new SyncStatusWindow { DataContext = fixture.Harness.Runner }, Path.Combine(directory, "syncstatus-Light-M.png"));
            Save(new AboutWindow(), Path.Combine(directory, "about-Light-M.png"));
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    private static async Task CaptureWeek(string directory)
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            foreach (var look in Looks)
            {
                app.ApplyTheme(look.Theme);
                app.ApplyFontSize(look.FontSize);
                var window = new WeekWindow(vm);
                Save(window, Path.Combine(directory, $"week-{look.Name}.png"));
            }
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    private static async Task CaptureMonth(string directory)
    {
        using var fixture = new CalendarViewFixture();
        var (_, vm) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Today, selectAnchor: true);
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            foreach (var look in Looks)
            {
                app.ApplyTheme(look.Theme);
                app.ApplyFontSize(look.FontSize);
                Save(new MonthWindow(vm), Path.Combine(directory, $"month-{look.Name}.png"));

                // The two-column detail from 500 DIP window width.
                Save(new MonthWindow(vm) { Width = 520 }, Path.Combine(directory, $"month-{look.Name}-wide.png"));
            }
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
        }
    }

    private static void Save(Window window, string path)
    {
        window.Show();
        try
        {
            // The month window derives its minimum height when it opens (five or six week rows and
            // the font tier); the real platform grows the window to it, do the same here.
            if (window.Height < window.MinHeight)
                window.Height = window.MinHeight;

            // Let the queued layout pass run, then trigger a render tick and read the frame back.
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.Equal(window.ClientSize, frame.Size);

            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            frame.Save(path, PngBitmapEncoderOptions.Default);
            Assert.True(new FileInfo(path).Length > 0, path);
        }
        finally
        {
            window.Close();
        }
    }
}
