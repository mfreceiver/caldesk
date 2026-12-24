using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>The dialogs on the headless platform with their real view models (design §8): the
/// quick-add window's bindings and their toggles, the settings window's groups, swatches and radio
/// groups, the sync status window with the runner, and the about box's build version.</summary>
public sealed class DialogTests
{
    [AvaloniaFact]
    public void TodoWindowWithoutAccountExplainsSetup()
    {
        var window = new TodoWindow();
        window.Show();
        try
        {
            Assert.Contains("配置 CalDAV", Named<TextBlock>(window, "Status").Text);
            Assert.False(Named<Grid>(window, "Composer").IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    private static string NewSettingsDirectory() =>
        Path.Combine(Path.GetTempPath(), "caldesk-tests", Guid.NewGuid().ToString("N"));

    private static T Named<T>(TopLevel window, string name) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private static T ByAutomationName<T>(Control window, string name) where T : Control =>
        Assert.Single(window.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetName(control) == name);

    private static Button ByText(TopLevel window, string content) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.Content as string == content);

    private static void Click(TopLevel window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseMove(centre.Value);
        window.MouseDown(centre.Value, MouseButton.Left);
        window.MouseUp(centre.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static (QuickAddViewModel Vm, QuickAddWindow Window) NewQuickAdd(CalendarViewFixture fixture)
    {
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForCreate(fixture.Today, fixture.Work);
        var window = new QuickAddWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (vm, window);
    }

    [AvaloniaFact]
    public void QuickAdd_BindsItsViewModel_AndFollowsTheAllDayToggle()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            // Title row and the start label come from the view model.
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "新建事项");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "开始时间");

            // A timed event shows both time fields; an all-day event hides them and relabels.
            var startTime = ByAutomationName<TextBox>(window, "开始时间");
            var endTime = ByAutomationName<TextBox>(window, "结束时间");
            Assert.True(startTime.IsVisible);
            Assert.True(endTime.IsVisible);
            vm.IsAllDay = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(startTime.IsVisible);
            Assert.False(endTime.IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "开始日期");

            // A time left incomplete is reported by the save attempt, paints the field's border and
            // keeps the window open (the box itself cannot hold an unparsable value any more).
            vm.IsAllDay = false;
            vm.StartTime = null;
            vm.SaveCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.StartTimeInvalid);
            Assert.Contains("invalid", startTime.Classes);
            Assert.Equal("请输入开始时间", vm.Error);
            Assert.True(window.IsVisible);

            // The advanced row follows the More command, and editing renames the window.
            Assert.False(vm.HasAdvanced);
            Click(window, ByText(window, "更多选项 ▾"));
            Assert.True(vm.HasAdvanced);
            Assert.True(ByText(window, "收起选项 ▴").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void QuickAdd_InEditMode_OffersDeletion_AndAFilledTitle()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForEdit((store.Events.FindByUidAsync(fixture.Personal.Id, "ongoing").GetAwaiter().GetResult())!);
        var window = new QuickAddWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "编辑事项");
            Assert.Equal("进行中的会议", Named<TextBox>(window, "TitleBox").Text);
            Assert.True(ByText(window, "删除").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void QuickAdd_AClearedDateGetsItsLastValueBack()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        try
        {
            var picker = Named<CalendarDatePicker>(window, "StartPicker");
            var before = picker.SelectedDate;
            Assert.NotNull(before);

            picker.SelectedDate = null;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(before, picker.SelectedDate);
            Assert.Equal(vm.StartDate.Date, before!.Value.Date);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Awaits the run an async relay command has just started (its ExecutionTask).</summary>
    private static Task Done(IAsyncRelayCommand command) => command.ExecutionTask ?? Task.CompletedTask;

    /// <summary>v0.4.1 regression, through the window: the view model's request is wired to
    /// <see cref="Window.Close"/> the way App wires it, and the window's Closing guard refuses a
    /// close while the view model is busy. A successful save used to request the close from inside
    /// the busy block, so the window stayed open and a second click created a duplicate.</summary>
    [AvaloniaFact]
    public async Task QuickAdd_ClosesItselfAfterASuccessfulSave()
    {
        using var fixture = new CalendarViewFixture();
        var (vm, window) = NewQuickAdd(fixture);
        var closed = 0;
        window.Closed += (_, _) => closed++;
        vm.RequestClose += window.Close;
        vm.Title = "保存后关窗";
        try
        {
            await fixture.Harness.Runner.ApplyConfigurationAsync(() => vm.SaveCommand.ExecuteAsync(null));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
            Assert.False(vm.IsBusy);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickAdd_ClosesItselfAfterAConfirmedDeletion_ButNotWhileTheUserRefuses()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var seeded = new CalendarEvent
        {
            CalendarId = fixture.Personal.Id,
            Uid = "close-after-delete",
            Summary = "待删除",
            StartUtc = new DateTimeOffset(2026, 1, 5, 1, 0, 0, TimeSpan.Zero),
            EndUtc = new DateTimeOffset(2026, 1, 5, 2, 0, 0, TimeSpan.Zero),
            SyncStatus = SyncStatus.Clean,
        };
        await store.Events.UpsertAsync(seeded);
        var confirm = false;
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => confirm);
        vm.InitializeForEdit(seeded);
        var window = new QuickAddWindow { DataContext = vm };
        var closed = 0;
        window.Closed += (_, _) => closed++;
        vm.RequestClose += window.Close;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            // Refused: nothing is deleted and the editor stays. The runner's gate is held across
            // the click, so the background sync the deletion starts waits until the assertions
            // have read the store.
            await fixture.Harness.Runner.ApplyConfigurationAsync(async () =>
            {
                Click(window, ByText(window, "删除"));
                await Done(vm.DeleteCommand);
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, closed);
            Assert.True(window.IsVisible);
            Assert.Null((await store.Events.GetAsync(seeded.Id))!.DeletedAt);

            // Confirmed: the tombstone is written, one DELETE is queued, and the window closes once.
            confirm = true;
            await fixture.Harness.Runner.ApplyConfigurationAsync(async () =>
            {
                Click(window, ByText(window, "删除"));
                await Done(vm.DeleteCommand);
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
            Assert.False(vm.IsBusy);
            Assert.NotNull((await store.Events.GetAsync(seeded.Id))!.DeletedAt);
            var delete = await store.SyncOperations.GetForEventAsync(seeded.Id);
            Assert.NotNull(delete);
            Assert.Equal(SyncOperationKind.Delete, delete.Kind);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    /// <summary>v0.4.1 regression: the bottom 关闭 button only declared IsCancel, which in Avalonia
    /// 12 binds the Escape key and does nothing on a click; the title-bar × was the only way out.</summary>
    [AvaloniaFact]
    public void SyncStatus_ClosesFromItsBottomButton()
    {
        using var fixture = new CalendarViewFixture();
        var window = new SyncStatusWindow { DataContext = fixture.Harness.Runner };
        var closed = 0;
        window.Closed += (_, _) => closed++;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Click(window, ByText(window, "关闭"));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    /// <summary>v0.4.1 regression: the 关闭 button declared IsCancel and IsDefault without an
    /// action, so neither a click, Enter nor Escape closed the about box.</summary>
    [AvaloniaTheory]
    [InlineData("click")]
    [InlineData("enter")]
    [InlineData("escape")]
    public void About_ClosesFromItsButton_ByClickEnterAndEscape(string input)
    {
        var window = new AboutWindow();
        var closed = 0;
        window.Closed += (_, _) => closed++;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            // KeyDown is what the default/cancel buttons listen for; the window is closed and
            // disposed by then, so no KeyRelease follows.
            switch (input)
            {
                case "click":
                    Click(window, ByText(window, "关闭"));
                    break;
                case "enter":
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "Return");
                    break;
                default:
                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "Escape");
                    break;
            }

            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Settings_ShowsItsGroups_AndTheSwatchesAndRadiosWriteBack()
    {
        using var fixture = new CalendarViewFixture();
        var settings = new SettingsService(NewSettingsDirectory());
        var credentials = new TestCredentialStore();
        var factory = new CalDavClientFactory(credentials);
        var vm = new SettingsViewModel(fixture.Harness.Store, settings, credentials, factory, fixture.Harness.Runner,
            _ => { }, _ => { }, (_, _) => false);
        await vm.InitializeAsync();

        var window = new SettingsWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var check = ByText(window, "检查更新");
            Assert.True(check.IsEffectivelyVisible);
            Assert.Same(vm.CheckUpdateCommand, check.Command);
            Assert.False(ByText(window, "取消更新").IsEffectivelyVisible);
            var groups = window.GetVisualDescendants().OfType<HeaderedContentControl>()
                .Where(control => control is not Expander).ToList();
            Assert.Equal(["常用设置"], groups.Select(control => control.Header as string));
            Assert.Contains(groups[0].GetVisualDescendants().OfType<CheckBox>(), box => box.Content as string == "开机启动");
            var sections = window.GetVisualDescendants().OfType<Expander>().ToList();
            Assert.Equal(["账户与同步", "日历与待办清单", "新建默认值"], sections.Select(section => section.Header as string));
            Assert.All(sections, section => Assert.False(section.IsExpanded));

            // The radio groups write back through EnumToBool.
            Click(window, ByText(window, "深色"));
            Assert.Equal(AppThemeMode.Dark, vm.Theme);
            Click(window, ByText(window, "大（L）"));
            Assert.Equal(FontSizeLevel.Large, vm.FontSize);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<RadioButton>(), r => r.GroupName == "WindowMode");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<CheckBox>(), b => Equals(b.Content, "锁定位置"));

            sections[0].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            // The password box masks and feeds the view model.
            var password = ByAutomationName<TextBox>(window, "密码");
            Assert.NotEqual(default, password.PasswordChar);
            password.Text = "secret";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("secret", vm.Password);

            sections[0].IsExpanded = false;
            sections[2].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(vm.SelectedCalendar, ByAutomationName<ComboBox>(sections[2], "默认日历").SelectedItem);
            Assert.Same(vm.DefaultTodoList, ByAutomationName<ComboBox>(sections[2], "默认待办清单").SelectedItem);
            ByAutomationName<TextBox>(sections[2], "默认时长（分钟）").Text = "45";
            sections[2].IsExpanded = false;
            sections[1].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("45", vm.DefaultDurationText);
            Assert.Equal("secret", vm.Password);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<CheckBox>(), box => box.Content as string == "日历显示待办");

            // One swatch per preset colour per calendar row.
            var swatches = window.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("swatch")).ToList();
            Assert.Equal(vm.CalendarRows.Count * CalendarPalette.Presets.Count, swatches.Count);

            // Clicking a swatch assigns its colour to the row.
            var first = swatches[0];
            var row = vm.CalendarRows[0];
            first.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Click(window, first);
            Assert.Equal((string)first.DataContext!, row.Color);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SyncStatus_ShowsTheRunnerStatus_WithoutConflicts()
    {
        using var fixture = new CalendarViewFixture();
        var window = new SyncStatusWindow { DataContext = fixture.Harness.Runner };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == fixture.Harness.Runner.StatusDetail);
            Assert.True(ByText(window, "重试上传").IsVisible);
            Assert.True(ByText(window, "关闭").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void About_ShowsTheBuildVersion()
    {
        var window = new AboutWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var version = Named<TextBlock>(window, "VersionText").Text;
            Assert.StartsWith("版本 ", version);
            Assert.NotEqual("版本 …", version);
        }
        finally
        {
            window.Close();
        }
    }
}
