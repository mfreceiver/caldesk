using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using CalDesk.App.Models;
using CalDesk.App.Services;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Tests;

/// <summary>Regression coverage for the unified event/task add-edit and conversion workflow.</summary>
public sealed class UnifiedItemWorkflowTests
{
    [Fact]
    public async Task QuickAddSwitchesKindsWithoutLosingDraftAndSyncsDates()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, [fixture.Work, fixture.Personal]);
        vm.InitializeForCreate(fixture.Today.AddDays(3), fixture.Work);
        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(null), () => { });
        await vm.InitializeTodosAsync(session, fixture.Today.AddDays(3), false, TestContext.Current.CancellationToken);

        vm.Title = "跨类型草稿";
        vm.Location = "会议室 A";
        vm.Notes = "保留备注";
        var planned = vm.StartDate;

        vm.IsTodo = true;
        Assert.Equal("跨类型草稿", vm.Title);
        Assert.Equal("保留备注", vm.Notes);
        Assert.Equal(planned, vm.TodoDue);

        vm.TodoTomorrowCommand.Execute(null);
        Assert.Equal(DateTime.Today.AddDays(1), vm.TodoDue);
        vm.IsTodo = false;
        Assert.Equal("跨类型草稿", vm.Title);
        Assert.Equal("会议室 A", vm.Location);
        Assert.Equal("保留备注", vm.Notes);
        Assert.Equal(DateTime.Today.AddDays(1), vm.StartDate);

        vm.TodoNoDateCommand.Execute(null);
        vm.IsTodo = true;
        Assert.Equal("跨类型草稿", vm.Title);
        Assert.Null(vm.TodoDue);
    }

    [Fact]
    public async Task QuickAddChipsAndValidationStayConsistentAcrossKinds()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, [fixture.Work]);
        vm.InitializeForCreate(fixture.Today, fixture.Work);
        vm.Title = "快捷芯片";
        vm.StartTime = new TimeOnly(9, 0);
        vm.SetDurationCommand.Execute("30");
        Assert.Equal(new TimeOnly(9, 30), vm.EndTime);
        vm.SetReminderCommand.Execute("15");
        Assert.Equal("15", vm.ReminderText);
        vm.SetReminderCommand.Execute(null);
        Assert.Equal("", vm.ReminderText);
        vm.EventNextMondayCommand.Execute(null);
        Assert.Equal(QuickAddViewModel.NextMonday(DateTime.Today), vm.StartDate);
        vm.MoreCommand.Execute(null);
        Assert.True(vm.HasAdvanced);
        vm.MoreCommand.Execute(null);
        Assert.False(vm.HasAdvanced);

        vm.ReminderText = "abc";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.HasError);
        Assert.Contains("提醒须为", vm.Error);

        vm.ReminderText = "15";
        vm.Title = "";
        vm.ReportCannotSave();
        Assert.Equal("请输入标题", vm.Error);

        var noCalendar = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, []);
        noCalendar.InitializeForCreate(fixture.Today, null);
        noCalendar.Title = "无日历事项";
        Assert.True(noCalendar.CalendarEmpty);
        Assert.Contains("设置", noCalendar.CalendarHint);
        noCalendar.ReportCannotSave();
        Assert.Contains("设置", noCalendar.Error);

        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(null), () => { });
        await vm.InitializeTodosAsync(session, null, true, TestContext.Current.CancellationToken);
        Assert.True(vm.TodoNeedsSettings);
        Assert.Contains("托盘", vm.TodoHint);
        vm.Title = "待办";
        vm.ReportCannotSave();
        Assert.Contains("清单", vm.Error);
    }

    [Fact]
    public async Task CalendarDefaultAndTodoListMemoryStillWork()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var ct = TestContext.Current.CancellationToken;
        var settings = new AppSettings();
        QuickAddViewModel Create() => new(new EventService(store.Events, store.SyncOperations, store),
            settings, fixture.Harness.Runner, [fixture.Work, fixture.Personal]);
        var calendarVm = Create();
        calendarVm.InitializeForCreate(fixture.Today, fixture.Personal);
        Assert.Equal(fixture.Personal.Id, calendarVm.SelectedCalendar?.Id);

        var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
        await store.Accounts.UpsertAsync(account, ct);
        var first = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/work/", DisplayName = "工作清单", Color = "#2563EB" };
        var second = new CalendarInfo { AccountId = account.Id, RemoteUrl = "https://example.test/life/", DisplayName = "生活清单", Color = "#16A34A" };
        await store.Todos.CacheListAsync(first, ct);
        await store.Todos.CacheListAsync(second, ct);
        await using var session = new TodoSession(store.Todos, _ => Task.FromResult<Account?>(account), () => { });
        var vm = Create();
        await vm.InitializeTodosAsync(session, null, true, ct);
        Assert.Equal(2, vm.TodoLists.Count);
        vm.SelectedTodoList = second;
        vm.Title = "记住清单";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.TodoSaved);

        var next = Create();
        await next.InitializeTodosAsync(session, null, true, ct);
        Assert.Equal(second.RemoteUrl, next.SelectedTodoList?.RemoteUrl);
    }

    [Fact]
    public void CalendarAndTodoPickersShareTheSameColorDotConverter()
    {
        using var fixture = new CalendarViewFixture();
        var converted = QuickAddWindow.ListColor.Convert(fixture.Work, typeof(IBrush), null, CultureInfo.InvariantCulture);
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(converted);
        Assert.Equal(Color.Parse(fixture.Work.Color!), brush.Color);
    }

    [AvaloniaFact]
    public void QuickAddWindowKeepsDraftAcrossKindSwitchAndOffersVisibleChips()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, [fixture.Work, fixture.Personal]);
        vm.InitializeForCreate(fixture.Today, fixture.Personal);
        var window = new QuickAddWindow { DataContext = vm, ConfirmDiscardTodo = () => true };
        window.Show();
        try
        {
            var title = window.FindControl<TextBox>("TitleBox")!;
            title.Text = "窗口草稿";
            var eventKind = window.GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "日程"));
            var todoKind = window.GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "待办"));
            todoKind.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(vm.IsTodo);
            Assert.Equal("窗口草稿", title.Text);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "下周一"));
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "无日期"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "30m"));

            eventKind.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(vm.IsTodo);
            Assert.Equal("窗口草稿", title.Text);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "30m"));
            var calendarCombo = window.FindControl<ComboBox>("CalendarCombo")!;
            Assert.NotNull(calendarCombo.ItemTemplate);
            Assert.Equal(fixture.Personal.Id, vm.SelectedCalendar?.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowShowsInlineErrorBannerWithoutOverwritingTitle()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("备注");
        var window = new TodoEditorWindow(draft, "保存失败：网络不可用");
        window.Show();
        try
        {
            Assert.Equal(draft.Title, Field<TextBox>(window, "_title").Text);
            Assert.Equal("保存失败：网络不可用", Field<TextBlock>(window, "_message").Text);
            Assert.True(Field<Border>(window, "_messageBanner").IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "保存失败：网络不可用");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowReadOnlyDisablesEditingAndExplainsWhy()
    {
        var item = ParseItem("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:vtodo-arch-1\r\nETAG:\"v1\"\r\nSUMMARY:归档任务\r\nSTATUS:CANCELLED\r\nEND:VTODO\r\nEND:VCALENDAR\r\n");
        var draft = new TodoEditor(new CalendarInfo { DisplayName = "归档清单" }, item);
        Assert.False(draft.CanEdit);
        var window = new TodoEditorWindow(draft, null, true);
        window.Show();
        try
        {
            Assert.False(Field<Button>(window, "_save").IsEnabled);
            Assert.True(Field<TextBox>(window, "_title").IsReadOnly);
            Assert.True(Field<TextBox>(window, "_newSteps").IsReadOnly);
            Assert.True(Field<Border>(window, "_readOnlyBanner").IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text != null && t.Text.StartsWith("只读："));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowEnterAddsStepAndCtrlEnterSaves()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("");
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            var steps = Field<TextBox>(window, "_newSteps");
            steps.Text = "第一步";
            steps.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal("第一步", Assert.Single(draft.Steps!).Text);
            Assert.Equal("", steps.Text);

            steps.Text = "第二步";
            Field<TextBox>(window, "_title").Text = "键盘保存";
            PressKey(window, Key.Enter, KeyModifiers.Control);
            Assert.False(window.IsVisible);
            Assert.Equal("键盘保存", draft.Title);
            Assert.Equal(new[] { "第一步", "第二步" }, draft.Steps!.Select(s => s.Text).ToArray());
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowEscAndCancelProtectUnsavedChanges()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("原始备注");
        Assert.True(draft.CanEdit, draft.ReadOnlyReason ?? "expected editable");
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            Field<TextBox>(window, "_title").Text = "未保存修改";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            PressKey(window, Key.Escape);
            Assert.True(window.IsVisible);
            Assert.True(Field<Border>(window, "_discardBar").IsVisible);
            Click(window, "继续编辑");
            Assert.False(Field<Border>(window, "_discardBar").IsVisible);
            Click(window, "取消");
            Assert.True(Field<Border>(window, "_discardBar").IsVisible);
            Click(window, "放弃更改");
            Assert.False(window.IsVisible);
            Assert.Equal("原始备注", draft.Description);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorConversionIsNonDestructiveAndPrefillsNewEvent()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("备注内容");
        draft.ChangeDue = true;
        draft.Due = new DateOnly(2026, 12, 30);
        var window = new TodoEditorWindow(draft, null, allowConvertToEvent: true);
        window.Show();
        try
        {
            Field<TextBox>(window, "_notes").Text = "新的说明";
            Click(window, "转为日程");
            var snapshot = window.EventDraft;
            Assert.NotNull(snapshot);
            Assert.Equal(draft.Title, snapshot.Title);
            Assert.Equal("新的说明", snapshot.Notes);
            Assert.Equal(new DateOnly(2026, 12, 30), snapshot.Due);
            Assert.Equal("备注内容", draft.Description);
            Assert.Equal(new DateOnly(2026, 12, 30), draft.Due);
            Assert.Equal(draft.Title, draft.Title);
        }
        finally { if (window.IsVisible) window.Close(); }

        var eventSnapshot = window.EventDraft!;
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, [fixture.Work]);
        vm.InitializeForEventFromTodo(eventSnapshot);
        Assert.False(vm.IsTodo);
        Assert.Equal(eventSnapshot.Title, vm.Title);
        Assert.Equal(eventSnapshot.Notes, vm.Notes);
        Assert.True(vm.IsAllDay);
        Assert.Equal(new DateTime(2026, 12, 30), vm.StartDate);
        Assert.Equal(new DateTime(2026, 12, 30), vm.EndDate);
        Assert.Equal(fixture.Work.Id, vm.SelectedCalendar?.Id);
    }

    [AvaloniaFact]
    public void TodoConflictWindowHighlightsFieldDifferencesAndKeepsRawContent()
    {
        const string localData = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:t\r\nSUMMARY:本地标题\r\nDUE;VALUE=DATE:20261225\r\nSTATUS:NEEDS-ACTION\r\nDESCRIPTION:第一行\\n第二行\r\nLAST-MODIFIED:20261220T100000Z\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        const string remoteData = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:t\r\nSUMMARY:服务器标题\r\nDUE;VALUE=DATE:20261226\r\nSTATUS:COMPLETED\r\nDESCRIPTION:单行\r\nLAST-MODIFIED:20261221T110000Z\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var window = new TodoConflictWindow(new TodoConflict(localData, remoteData, (_, _) => Task.CompletedTask));
        window.Show();
        try
        {
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("本地版本", texts);
            Assert.Contains("服务器版本", texts);
            Assert.Contains("本地标题", texts);
            Assert.Contains("服务器标题", texts);
            Assert.Contains("已完成", texts);
            Assert.Contains("未完成", texts);
            Assert.True(texts.Count(t => t == "不同") >= 4);
            var boxes = window.GetVisualDescendants().OfType<TextBox>().Select(t => t.Text).ToArray();
            Assert.Contains(localData, boxes);
            Assert.Contains(remoteData, boxes);
            Assert.Contains(boxes, b => b != null && b.Contains("标题：本地标题") && b.Contains("截止：2026-12-25"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoSaveRecoveryWindowShowsErrorDraftAndExplicitReload()
    {
        var window = new TodoSaveRecoveryWindow("服务器连接超时", "标题：草稿\n\n正文");
        window.Show();
        try
        {
            var draft = Assert.Single(window.GetVisualDescendants().OfType<TextBox>());
            Assert.True(draft.IsReadOnly);
            Assert.Contains("正文", draft.Text);
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("服务器连接超时", texts);
            Assert.Contains("复制草稿", window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string));
            var reload = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "重新加载最新版本"));
            reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    private static TodoItem ParseItem(string raw) =>
        (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [new RemoteEventEntry("/a", "\"v1\"", raw)])!;

    private static T Field<T>(TodoEditorWindow window, string name) =>
        (T)typeof(TodoEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static void Click(TodoEditorWindow window, string label) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void PressKey(Window window, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
        window.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
        });
}
