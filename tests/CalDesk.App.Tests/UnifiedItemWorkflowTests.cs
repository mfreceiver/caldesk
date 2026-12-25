using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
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
using CalDesk.Storage;
using Microsoft.Data.Sqlite;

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

    [AvaloniaFact]
    public void TodoEditorWindowUsesSinglePaddingHidesOrphanNotesAndStrikesCompletedSteps()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("- [x] 收集资料\n- [ ] 整理文档");
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            // One 16px surface padding only (root carries neither extra padding nor margin).
            var surface = Assert.IsType<Border>(window.Content);
            Assert.Equal(new Thickness(16), surface.Padding);
            var root = Assert.IsType<Grid>(surface.Child);
            Assert.Equal(new Thickness(0), root.Margin);

            // Step mode replaces the notes editor instead of leaving an orphan "备注" caption.
            Assert.NotNull(draft.Steps);
            Assert.False(Field<StackPanel>(window, "_notesPanel").IsVisible);
            Assert.False(Field<TextBlock>(window, "_notesLabel").IsVisible);
            Assert.False(Field<TextBox>(window, "_notes").IsVisible);
            Assert.True(Field<TextBlock>(window, "_stepsHint").IsVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "备注");

            // Completed steps keep editing controls but receive a strike adorner and muted style.
            var rows = Field<StackPanel>(window, "_rows");
            var doneRow = Assert.IsType<StackPanel>(rows.Children[0]);
            var doneText = Assert.IsType<TextBox>(doneRow.Children[1]);
            var openRow = Assert.IsType<StackPanel>(rows.Children[1]);
            var openText = Assert.IsType<TextBox>(openRow.Children[1]);
            Assert.Equal("收集资料", doneText.Text);
            Assert.Contains("completed", doneText.Classes);
            Assert.Equal(FontStyle.Italic, doneText.FontStyle);
            Assert.True(doneText.Opacity < 1);
            var strike = Assert.IsAssignableFrom<Control>(Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(doneText));
            Assert.True(strike.Bounds.Width > 14 && strike.Bounds.Height > 0);
            Assert.DoesNotContain("completed", openText.Classes);
            Assert.Equal(FontStyle.Normal, openText.FontStyle);
            Assert.Equal(1, openText.Opacity);
            Assert.Null(Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(openText));

            // Status is a themed PillBadge (accent for open tasks) rather than bare text.
            var badge = Assert.Single(window.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("accent") && border.Child is TextBlock { Text: "未完成" });
            var status = Assert.IsType<TextBlock>(badge.Child);
            Assert.True(window.TryFindResource("AccentTextBrush", window.ActualThemeVariant, out var accentText));
            Assert.Same(accentText, status.Foreground);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowShowsUndoDeleteOnlyWhenAStepWasDeleted()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("- [ ] 第一步\n- [ ] 第二步");
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            var undo = Field<Button>(window, "_undo");
            Assert.False(undo.IsVisible);
            Assert.Equal(2, draft.Steps!.Count);

            var firstRow = Assert.IsType<StackPanel>(Field<StackPanel>(window, "_rows").Children[0]);
            firstRow.Children.OfType<Button>().Single(button => Equals(button.Content, "删除"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(undo.IsVisible);
            Assert.Single(draft.Steps!);

            Click(window, "撤销删除");
            Assert.False(undo.IsVisible);
            Assert.Equal(2, draft.Steps!.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorDateChipsAutoEnableDueEditingAndUpdateThePicker()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("备注");
        Assert.False(draft.ChangeDue);
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            var changeDue = Field<CheckBox>(window, "_changeDue");
            var due = Field<CalendarDatePicker>(window, "_due");
            Assert.False(changeDue.IsChecked);
            Assert.False(due.IsVisible);

            Click(window, "无日期");
            Assert.True(changeDue.IsChecked);
            Assert.True(due.IsVisible);
            Assert.Null(due.SelectedDate);

            Click(window, "下周一");
            Assert.True(changeDue.IsChecked);
            Assert.True(due.IsVisible);
            Assert.Equal(QuickAddViewModel.NextMonday(DateTime.Today), due.SelectedDate?.Date);

            Click(window, "今天");
            Assert.Equal(DateTime.Today, due.SelectedDate?.Date);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void QuickAddChipsHaveCapsuleSurfaceAndEventConversionIsNonDestructive()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var original = store.Events.FindByUidAsync(fixture.Personal.Id, "ongoing").GetAwaiter().GetResult()!;
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForEdit(original);
        var window = new QuickAddWindow { DataContext = vm };
        var closed = 0;
        window.Closed += (_, _) => closed++;
        vm.RequestClose += window.Close;
        window.Show();
        try
        {
            Button Chip(string label) => window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && Equals(button.Content, label));

            vm.EventTodayCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var todayChip = Chip("今天");
            var tomorrowChip = Chip("明天");
            Assert.Equal(new CornerRadius(12), todayChip.CornerRadius);
            Assert.Equal(new Thickness(1), todayChip.BorderThickness);
            Assert.Equal(new CornerRadius(12), tomorrowChip.CornerRadius);
            Assert.True(window.TryFindResource("SubtleSurfaceBrush", window.ActualThemeVariant, out var subtle));
            Assert.True(window.TryFindResource("BorderBrush", window.ActualThemeVariant, out var border));
            Assert.True(window.TryFindResource("AccentSoftBrush", window.ActualThemeVariant, out var accentSoft));
            Assert.True(window.TryFindResource("AccentTextBrush", window.ActualThemeVariant, out var accentText));
            Assert.Contains("active", todayChip.Classes);
            Assert.Same(accentSoft, todayChip.Background);
            Assert.Same(accentText, todayChip.Foreground);
            Assert.DoesNotContain("active", tomorrowChip.Classes);
            Assert.Same(subtle, tomorrowChip.Background);
            Assert.Same(border, tomorrowChip.BorderBrush);

            vm.EventTomorrowCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("active", todayChip.Classes);
            Assert.Same(subtle, todayChip.Background);
            Assert.Contains("active", tomorrowChip.Classes);
            Assert.Same(accentSoft, tomorrowChip.Background);
            Assert.Same(accentText, tomorrowChip.Foreground);
            Assert.Equal(new CornerRadius(12), Chip("30m").CornerRadius);
            Assert.Same(border, Chip("30m").BorderBrush);

            // Snapshot current draft as a task; the original event stays untouched in the store.
            var dueDate = fixture.Today.AddDays(2);
            vm.Title = "复制后的标题";
            vm.Notes = "复制后的备注";
            vm.StartDate = dueDate.ToDateTime(TimeOnly.MinValue);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var convert = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "转为待办"));
            Assert.True(convert.IsEffectivelyVisible);
            Assert.Contains("保留原日程", ToolTip.GetTip(convert) as string);
            ClickControl(window, convert);

            Assert.Equal(1, closed);
            Assert.False(window.IsVisible);
            var snapshot = vm.TodoDraft;
            Assert.NotNull(snapshot);
            Assert.Equal("复制后的标题", snapshot.Title);
            Assert.Equal("复制后的备注", snapshot.Notes);
            Assert.Equal(dueDate, snapshot.Due);

            var after = store.Events.FindByUidAsync(fixture.Personal.Id, "ongoing").GetAwaiter().GetResult()!;
            Assert.Equal(original.Summary, after.Summary);
            Assert.Equal(original.Description, after.Description);
            Assert.Equal(original.StartUtc, after.StartUtc);
            Assert.Equal(original.EndUtc, after.EndUtc);
            Assert.Equal(original.Uid, after.Uid);

            // A fresh task form seeded from the snapshot starts as todo with copied fields.
            var bridgeVm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
            bridgeVm.InitializeForTodoFromEvent(snapshot);
            Assert.True(bridgeVm.IsTodo);
            Assert.Equal(snapshot.Title, bridgeVm.Title);
            Assert.Equal(snapshot.Notes, bridgeVm.Notes);
            Assert.Equal(dueDate, DateOnly.FromDateTime(bridgeVm.TodoDue!.Value));
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void QuickAddDoesNotOfferEventConversionWhenCreatingANewItem()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, [fixture.Work]);
        vm.InitializeForCreate(fixture.Today, fixture.Work);
        var window = new QuickAddWindow { DataContext = vm };
        window.Show();
        try
        {
            Assert.False(vm.CanConvertToTodo);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && Equals(button.Content, "转为待办"));
            vm.ConvertToTodoCommand.Execute(null);
            Assert.Null(vm.TodoDraft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task EventToTodoConversionPersistsNotesAndDueThroughLocalSqliteStore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        using var todoDb = await TempTodoStorage.CreateAsync(ct);
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var original = store.Events.FindByUidAsync(fixture.Personal.Id, "ongoing").GetAwaiter().GetResult()!;
        var originalSnapshot = (original.Summary, original.Description, original.StartUtc, original.EndUtc, original.Uid);

        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        vm.InitializeForEdit(original);
        vm.Title = "日程转待办";
        vm.Notes = "第一行备注\n第二行，含逗号；与反斜杠\\与换行";
        var due = fixture.Today.AddDays(4);
        vm.StartDate = due.ToDateTime(TimeOnly.MinValue);
        vm.EndDate = vm.StartDate;
        vm.IsAllDay = true;
        vm.ConvertToTodoCommand.Execute(null);

        Assert.True(vm.CloseAfterSave);
        var snapshot = Assert.IsType<EventTodoDraft>(vm.TodoDraft);
        Assert.Equal("日程转待办", snapshot.Title);
        Assert.Equal(vm.Notes, snapshot.Notes);
        Assert.Equal(due, snapshot.Due);

        await using var session = new TodoSession(todoDb.Store.Todos,
            _ => Task.FromResult<Account?>(todoDb.Account), () => { });
        var saveVm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        await saveVm.InitializeTodosAsync(session, due, false, ct);
        saveVm.InitializeForTodoFromEvent(snapshot);
        Assert.True(saveVm.IsTodo);
        Assert.NotNull(saveVm.SelectedTodoList);
        Assert.Equal(snapshot.Title, saveVm.Title);
        Assert.Equal(snapshot.Notes, saveVm.Notes);

        await saveVm.SaveCommand.ExecuteAsync(null);
        Assert.True(saveVm.TodoSaved);
        Assert.True(saveVm.CloseAfterSave);

        // Reopen from SQLite through a fresh session: DESCRIPTION, title and due must round-trip.
        await using var reopened = new TodoSession(todoDb.Store.Todos,
            _ => Task.FromResult<Account?>(todoDb.Account), () => { });
        var row = Assert.Single(await reopened.LoadAsync(todoDb.List, ct));
        Assert.Equal("日程转待办", row.Title);
        Assert.Equal(due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row.Due);
        var editor = row.Edit();
        Assert.Equal("日程转待办", editor.Title);
        Assert.Equal(snapshot.Notes, editor.Description);
        Assert.Equal(due, DateOnly.Parse(editor.OriginalDue!, CultureInfo.InvariantCulture));

        var after = store.Events.FindByUidAsync(fixture.Personal.Id, "ongoing").GetAwaiter().GetResult()!;
        Assert.Equal(originalSnapshot.Summary, after.Summary);
        Assert.Equal(originalSnapshot.Description, after.Description);
        Assert.Equal(originalSnapshot.StartUtc, after.StartUtc);
        Assert.Equal(originalSnapshot.EndUtc, after.EndUtc);
        Assert.Equal(originalSnapshot.Uid, after.Uid);
    }

    [AvaloniaFact]
    public void TodoToEventConversionIncludesCommittedStepsAndUncommittedDraftLines()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("- [x] 已完成步骤\n- [ ] 未完成步骤");
        var window = new TodoEditorWindow(draft, null, allowConvertToEvent: true);
        window.Show();
        try
        {
            Field<TextBox>(window, "_newSteps").Text = "未提交草稿一\n未提交草稿二";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Click(window, "转为日程");

            Assert.False(window.IsVisible);
            var snapshot = window.EventDraft;
            Assert.NotNull(snapshot);
            Assert.Equal("[x] 已完成步骤\n[ ] 未完成步骤\n未提交草稿一\n未提交草稿二", snapshot.Notes);
            Assert.Equal(2, draft.Steps!.Count);
            Assert.DoesNotContain(draft.Steps, step => step.Text.Contains("未提交", StringComparison.Ordinal));
            Assert.Equal("- [x] 已完成步骤\n- [ ] 未完成步骤", draft.Description);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public async Task QuickAddSaveLocksFormClosesCleanlyAndDoesNotDuplicate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CalendarViewFixture();
        using var todoDb = await TempTodoStorage.CreateAsync(ct);
        var gate = new TaskCompletionSource<Account?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = false;
        Func<CancellationToken, Task<Account?>> account = _ =>
            gated ? gate.Task : Task.FromResult<Account?>(todoDb.Account);
        await using var session = new TodoSession(todoDb.Store.Todos, account, () => { });
        var store = fixture.Harness.Store;
        var events = new EventService(store.Events, store.SyncOperations, store);
        var calendars = store.Calendars.GetAllAsync().GetAwaiter().GetResult().ToList();
        var vm = new QuickAddViewModel(events, new AppSettings(), fixture.Harness.Runner, calendars, _ => false);
        await vm.InitializeTodosAsync(session, fixture.Today, true, ct);
        Assert.NotNull(vm.SelectedTodoList);
        vm.Title = "保存中锁定";

        var discardChecks = 0;
        var closeRequests = 0;
        var window = new QuickAddWindow
        {
            DataContext = vm,
            ConfirmDiscardTodo = () => { discardChecks++; return false; },
        };
        vm.RequestClose += () => { closeRequests++; window.Close(); };
        window.Show();
        try
        {
            gated = true;
            var save = vm.SaveCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaving);
            Assert.True(vm.IsBusy);

            var fields = window.FindControl<Grid>("FieldsPanel")!;
            var titleBox = window.FindControl<TextBox>("TitleBox")!;
            Assert.False(fields.IsEnabled);
            Assert.False(titleBox.IsEffectivelyEnabled);
            var eventKind = window.GetVisualDescendants().OfType<RadioButton>()
                .Single(button => Equals(button.Content, "日程"));
            var todoKind = window.GetVisualDescendants().OfType<RadioButton>()
                .Single(button => Equals(button.Content, "待办"));
            Assert.False(eventKind.IsEffectivelyEnabled);
            Assert.False(todoKind.IsEffectivelyEnabled);
            var saveButton = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "保存"));
            Assert.False(saveButton.IsEffectivelyEnabled);

            eventKind.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(vm.IsTodo);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaving);
            Assert.Equal(0, closeRequests);

            gate.SetResult(todoDb.Account);
            await save;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsSaving);
            Assert.False(vm.IsBusy);
            Assert.True(vm.TodoSaved);
            Assert.True(vm.CloseAfterSave);
            Assert.Equal(1, closeRequests);
            Assert.Equal(0, discardChecks);
            Assert.False(window.IsVisible);
            Assert.Single(await session.LoadAsync(todoDb.List, ct));
        }
        finally
        {
            gate.TrySetResult(todoDb.Account);
            if (window.IsVisible) window.Close();
        }
    }

    [AvaloniaFact]
    public void TodoEditorWindowSystemCloseOnDirtyDraftShowsDiscardConfirmation()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("原始备注");
        var window = new TodoEditorWindow(draft, null, allowConvertToEvent: true);
        window.Show();
        try
        {
            Field<TextBox>(window, "_title").Text = "尚未保存的标题";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            window.Close();
            Assert.True(window.IsVisible);
            Assert.True(Field<Border>(window, "_discardBar").IsVisible);

            Click(window, "放弃更改");
            Assert.False(window.IsVisible);
            Assert.Equal("原始备注", draft.Description);
            Assert.Equal("整理本周会议记录", draft.Title);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void QuickAddTodoWithOnlyNotesPromptsBeforeClosing()
    {
        using var fixture = new CalendarViewFixture();
        var store = fixture.Harness.Store;
        var vm = new QuickAddViewModel(new EventService(store.Events, store.SyncOperations, store),
            new AppSettings(), fixture.Harness.Runner, []);
        vm.IsTodo = true;
        vm.Notes = "仅备注草稿";
        var confirmed = false;
        var prompts = 0;
        var window = new QuickAddWindow
        {
            DataContext = vm,
            ConfirmDiscardTodo = () => { prompts++; return confirmed; },
        };
        window.Show();
        try
        {
            Assert.Equal("", vm.Title);
            window.Close();
            Assert.True(window.IsVisible);
            Assert.Equal(1, prompts);

            confirmed = true;
            window.Close();
            Assert.False(window.IsVisible);
            Assert.Equal(2, prompts);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public void TodoEditorWindowRepeatedStepTogglesDetachPreviousStrikethroughAdorners()
    {
        var draft = TodoEditorDraftRegressionTests.Draft("- [x] 收集资料");
        var window = new TodoEditorWindow(draft);
        window.Show();
        try
        {
            var row = Assert.IsType<StackPanel>(Field<StackPanel>(window, "_rows").Children[0]);
            var check = Assert.IsType<CheckBox>(row.Children[0]);
            var text = Assert.IsType<TextBox>(row.Children[1]);
            var seen = new List<TodoEditorWindow.StrikethroughAdorner>();

            for (var i = 0; i < 10; i++)
            {
                var old = Assert.IsType<TodoEditorWindow.StrikethroughAdorner>(
                    Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(text));
                Assert.True(old.IsAttached);
                Assert.DoesNotContain(old, seen);

                check.IsChecked = false;
                Assert.False(old.IsAttached);
                Assert.Null(Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(text));
                seen.Add(old);

                // Detached adorners must ignore later text edits from the step box.
                text.Text = $"修改 {i}";

                check.IsChecked = true;
                var next = Assert.IsType<TodoEditorWindow.StrikethroughAdorner>(
                    Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(text));
                Assert.True(next.IsAttached);
                Assert.NotSame(old, next);
            }

            Assert.Equal(10, seen.Count);
            Assert.False(seen[^1].IsAttached);
            Assert.True(draft.Steps![0].Completed);
        }
        finally { window.Close(); }
    }

    private static void ClickControl(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseMove(centre.Value);
        window.MouseDown(centre.Value, MouseButton.Left);
        window.MouseUp(centre.Value, MouseButton.Left);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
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

    private sealed class TempTodoStorage : IDisposable
    {
        private readonly string _path;

        public StorageServices Store { get; }
        public Account Account { get; }
        public CalendarInfo List { get; }

        private TempTodoStorage(string path, StorageServices store, Account account, CalendarInfo list)
        {
            _path = path;
            Store = store;
            Account = account;
            List = list;
        }

        public static async Task<TempTodoStorage> CreateAsync(CancellationToken ct)
        {
            var directory = Path.Combine(Environment.CurrentDirectory, ".build");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"unified-todo-{Guid.NewGuid():N}.db");
            var db = new CalDeskDatabase(path);
            await db.InitializeAsync(ct);
            var store = new StorageServices(db);
            var account = new Account { ServerUrl = "https://example.test", Username = "a", CredentialTarget = "a" };
            await store.Accounts.UpsertAsync(account, ct);
            var list = new CalendarInfo
            {
                AccountId = account.Id,
                RemoteUrl = "https://example.test/tasks/",
                DisplayName = "工作待办",
            };
            await store.Todos.CacheListAsync(list, ct);
            return new TempTodoStorage(path, store, account, list);
        }

        public void Dispose()
        {
            using var pool = new SqliteConnection(CalDeskDatabase.GetConnectionString(_path));
            SqliteConnection.ClearPool(pool);
            File.Delete(_path);
            File.Delete(_path + "-wal");
            File.Delete(_path + "-shm");
        }
    }
}
