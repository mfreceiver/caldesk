using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Animation;
using Avalonia.Automation;
using CalDesk.App.ViewModels;
using CalDesk.App.Services;
using CalDesk.App.Windowing;

namespace CalDesk.App.Views;

/// <summary>Edits a draft. The caller writes it after a successful dialog result. The window is a
/// draft-only surface: it commits controls into <see cref="TodoEditor"/>, closes with true and lets
/// the caller save, so a failed save can be retried without reopening.</summary>
public sealed class TodoEditorWindow : Window
{
    private readonly TodoEditor _draft;
    private readonly StackPanel _rows = new() { Spacing = 4 };
    private readonly TextBlock _progress = new();
    private readonly TextBox _title = new();
    private readonly TextBox _notes = new() { AcceptsReturn = true, MinHeight = 100 };
    private readonly TextBox _newSteps = new() { AcceptsReturn = false, PlaceholderText = "添加步骤，按 Enter 连续添加，每行一项" };
    private readonly TextBlock _message = new();
    private readonly CalendarDatePicker _due = new() { PlaceholderText = "无日期" };
    private readonly CheckBox _changeDue = new() { Content = "修改截止日期" };
    private readonly Border _messageBanner = new() { IsVisible = false, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Margin = new Thickness(0, 8, 0, 0) };
    private readonly Border _readOnlyBanner = new() { IsVisible = false, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 8, 0, 0) };
    private readonly Border _discardBar = new() { IsVisible = false, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _emptySteps = new() { Text = "暂无步骤，在下方输入后按 Enter 添加。", TextWrapping = TextWrapping.Wrap };
    private readonly Button _confirm = new() { Content = "确认转换", IsVisible = false };
    private readonly Button _convert;
    private TextBlock _notesLabel = null!;
    private StackPanel _notesPanel = null!;
    private WrapPanel _notesActions = null!;
    private TextBlock _stepsHint = null!;
    private Button _add = null!;
    private Button _undo = null!;
    private int _undoDepth;
    private readonly Button _save;
    private readonly Button _cancel;
    private readonly Button _closeX;
    private string? _previewNotes;
    private string? _originalDueText;
    private bool _dirty;
    private bool _allowClose;

    /// <summary>Set when the user chooses "转为日程". The task is not modified; the caller opens a
    /// fresh event form prefilled from this snapshot, leaving the original task for the user to keep
    /// or delete explicitly.</summary>
    public TodoEventDraft? EventDraft { get; private set; }

    internal Action<PointerPressedEventArgs> MoveDragRequested { get; set; }

    public TodoEditorWindow(TodoEditor draft) : this(draft, null, false) { }
    public TodoEditorWindow(TodoEditor draft, string? initialError) : this(draft, initialError, false) { }
    public TodoEditorWindow(TodoEditor draft, string? initialError, bool allowConvertToEvent)
    {
        _draft = draft;
        Title = draft.CanEdit ? "编辑待办" : "待办详情";
        Width = 560; Height = 640; MinHeight = 420; MinWidth = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ForegroundBrush"));
        this.Bind(FontFamilyProperty, this.GetResourceObservable("AppFont"));
        this.Bind(FontSizeProperty, this.GetResourceObservable("FontBase"));
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);
        MoveDragRequested = BeginMoveDrag;

        StyleControl(_title, "CardTextBox");
        StyleControl(_notes, "CardTextBox");
        StyleControl(_newSteps, "CardTextBox");
        StyleControl(_due, "CardDatePicker");
        StyleControl(_changeDue, "CardCheckBox");
        _notes.TextWrapping = _newSteps.TextWrapping = TextWrapping.Wrap;
        _message.TextWrapping = TextWrapping.Wrap;
        _message.FontSize = 12;
        _progress.FontWeight = FontWeight.SemiBold;
        _progress.Bind(TextBlock.ForegroundProperty, _progress.GetResourceObservable("MutedForegroundBrush"));
        _emptySteps.Bind(TextBlock.ForegroundProperty, _emptySteps.GetResourceObservable("MutedForegroundBrush"));
        _emptySteps.Margin = new Thickness(0, 2, 0, 4);

        _changeDue.IsChecked = draft.ChangeDue;
        _due.SelectedDate = (draft.ChangeDue ? draft.Due : TodoDueDate.Day(draft.DueValue, TimeZoneInfo.Local))?.ToDateTime(TimeOnly.MinValue);
        _originalDueText = draft.OriginalDue ?? "无日期";
        _due.IsVisible = draft.ChangeDue;
        _changeDue.IsCheckedChanged += (_, _) =>
        {
            _due.IsVisible = _changeDue.IsChecked == true;
            MarkDirty();
        };
        _title.Text = draft.Title;
        _title.IsReadOnly = !draft.CanEdit;
        AutomationProperties.SetName(_title, "标题");
        _notes.IsReadOnly = !draft.CanEdit;
        AutomationProperties.SetName(_notes, "备注");
        _newSteps.IsReadOnly = !draft.CanEdit;
        AutomationProperties.SetName(_newSteps, "添加步骤");
        _changeDue.IsEnabled = draft.CanEdit;
        _due.IsEnabled = draft.CanEdit;
        _notes.Text = draft.Description;
        _notes.TextChanged += (_, _) => { UpdateNewStepsEnabled(); MarkDirty(); ClearMessageForEdit(); };
        _title.TextChanged += (_, _) => { MarkDirty(); ClearMessageForEdit(); };
        _newSteps.TextChanged += (_, _) => MarkDirty();
        _due.SelectedDateChanged += (_, _) => MarkDirty();

        _messageBanner.Child = _message;
        _messageBanner.Bind(Border.BackgroundProperty, _messageBanner.GetResourceObservable("HeaderBrush"));
        _messageBanner.Bind(Border.BorderBrushProperty, _messageBanner.GetResourceObservable("DangerBrush"));
        _message.Bind(TextBlock.ForegroundProperty, _message.GetResourceObservable("DangerBrush"));
        _messageBanner.Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) } };
        Grid.SetRow(_messageBanner, 4);

        _readOnlyBanner.Bind(Border.BackgroundProperty, _readOnlyBanner.GetResourceObservable("HeaderBrush"));
        _readOnlyBanner.Bind(Border.BorderBrushProperty, _readOnlyBanner.GetResourceObservable("BorderBrush"));
        _readOnlyBanner.BorderThickness = new Thickness(1);
        var readOnlyText = new TextBlock { Text = "只读：" + (draft.ReadOnlyReason ?? "当前待办不可编辑"), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        readOnlyText.Bind(TextBlock.ForegroundProperty, readOnlyText.GetResourceObservable("MutedForegroundBrush"));
        _readOnlyBanner.Child = readOnlyText;
        _readOnlyBanner.IsVisible = !draft.CanEdit;
        Grid.SetRow(_readOnlyBanner, 2);

        // ---- Title / drag row ----
        var titleText = new TextBlock { Text = Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        titleText.Bind(TextBlock.FontSizeProperty, titleText.GetResourceObservable("FontHeader"));
        _closeX = new Button { Content = "×", FontSize = 18, Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center, IsTabStop = false };
        StyleControl(_closeX, "CardGhostButton");
        _closeX.Bind(Button.ForegroundProperty, _closeX.GetResourceObservable("MutedForegroundBrush"));
        _closeX.Click += async (_, _) => await RequestCancelAsync();
        var titleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent };
        titleRow.Children.Add(titleText);
        Grid.SetColumn(_closeX, 1);
        titleRow.Children.Add(_closeX);
        titleRow.PointerPressed += OnDrag;
        Grid.SetRow(titleRow, 0);

        // ---- List identity row: same colour-dot language as QuickAdd and the task list ----
        var listRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        listRow.Children.Add(new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = WorkspaceColor.ListMarker(draft.List),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var listName = new TextBlock { Text = draft.ListName, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        listName.Bind(TextBlock.FontSizeProperty, listName.GetResourceObservable("FontSmall"));
        listRow.Children.Add(listName);
        var status = new TextBlock
        {
            Text = (draft.Completed ? "已完成" : "未完成") + (draft.CanEdit ? "" : " · 只读"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.Bind(TextBlock.FontSizeProperty, status.GetResourceObservable("FontSmall"));
        var badge = new Border { Child = status, VerticalAlignment = VerticalAlignment.Center };
        StyleControl(badge, "PillBadge");
        badge.Classes.Add(draft.Completed ? "success" : "accent");
        listRow.Children.Add(badge);
        Grid.SetRow(listRow, 1);

        // ---- Body ----
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(Field("标题", _title));
        body.Children.Add(BuildDueSection());
        body.Children.Add(BuildChecklistSection());
        body.Children.Add(BuildNotesSection());

        // ---- Footer: convert bridge left, cancel/save right ----
        _save = new Button { Content = "保存", IsEnabled = draft.CanEdit };
        StyleControl(_save, "CardPrimaryButton");
        _save.Click += async (_, _) => await TrySaveAsync();
        ToolTip.SetTip(_save, "Ctrl+Enter 保存");
        _cancel = new Button { Content = "取消" };
        StyleControl(_cancel, "CardButton");
        _cancel.Click += async (_, _) => await RequestCancelAsync();
        var footerRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _cancel, _save } };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetColumn(footerRight, 1);
        footer.Children.Add(footerRight);

        _convert = new Button
        {
            Content = "转为日程",
            IsVisible = allowConvertToEvent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        StyleControl(_convert, "CardGhostButton");
        _convert.Bind(Button.ForegroundProperty, _convert.GetResourceObservable("AccentTextBrush"));
        ToolTip.SetTip(_convert, "保留原待办，仅预填新建日程：复制标题、备注与截止日期（不会修改或删除原待办）");
        _convert.Click += (_, _) => ConvertToEvent();
        footer.Children.Add(_convert);
        Grid.SetRow(footer, 6);

        // ---- Discard confirmation bar (inline, so the deal is never a surprise modal) ----
        _discardBar.Bind(Border.BackgroundProperty, _discardBar.GetResourceObservable("HeaderBrush"));
        _discardBar.Bind(Border.BorderBrushProperty, _discardBar.GetResourceObservable("WarningBrush"));
        _discardBar.BorderThickness = new Thickness(1);
        var discardGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var discardText = new TextBlock { Text = "有未保存的更改，确定放弃吗？", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        discardGrid.Children.Add(discardText);
        var keepEditing = new Button { Content = "继续编辑", Padding = new Thickness(10, 4) };
        StyleControl(keepEditing, "CardButton");
        keepEditing.Click += (_, _) => _discardBar.IsVisible = false;
        Grid.SetColumn(keepEditing, 1);
        discardGrid.Children.Add(keepEditing);
        var discard = new Button { Content = "放弃更改", Padding = new Thickness(10, 4) };
        StyleControl(discard, "CardPrimaryButton");
        discard.Click += (_, _) => { _allowClose = true; _dirty = false; Close(false); };
        Grid.SetColumn(discard, 2);
        discardGrid.Children.Add(discard);
        _discardBar.Child = discardGrid;
        Grid.SetRow(_discardBar, 5);

        var scroll = new ScrollViewer
        {
            Content = body,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        StyleControl(scroll, "SlimScrollViewer");
        Grid.SetRow(scroll, 3);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto,Auto"),
            Children = { titleRow, listRow, _readOnlyBanner, scroll, _messageBanner, _discardBar, footer },
        };
        var surface = new Border { Padding = new Thickness(16), Child = root };
        surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("SurfaceBrush"));
        Content = surface;

        Refresh();
        if (!string.IsNullOrWhiteSpace(initialError)) ShowMessage(initialError, true);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Closing += (_, e) =>
        {
            if (!_dirty || _allowClose) return;
            e.Cancel = true;
            _discardBar.IsVisible = true;
        };
        Opened += (_, _) =>
        {
            if (draft.CanEdit && string.IsNullOrWhiteSpace(initialError))
            {
                _title.Focus();
                _title.SelectAll();
            }
            else if (!string.IsNullOrWhiteSpace(initialError))
            {
                _title.Focus();
            }
            DwmAppearance.ApplySystemChrome(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        };
    }

    private Control BuildDueSection()
    {
        var currentDue = new TextBlock { Text = _originalDueText ?? "无日期", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        currentDue.Bind(TextBlock.ForegroundProperty, currentDue.GetResourceObservable("MutedForegroundBrush"));
        var dueHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        dueHead.Children.Add(currentDue);
        Grid.SetColumn(_changeDue, 1);
        dueHead.Children.Add(_changeDue);
        _due.HorizontalAlignment = HorizontalAlignment.Stretch;
        _due.Margin = new Thickness(0, 6, 0, 0);
        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (label, date) in new (string, DateTime?)[]
        {
            ("今天", DateTime.Today),
            ("明天", DateTime.Today.AddDays(1)),
            ("下周一", QuickAddViewModel.NextMonday(DateTime.Today)),
            ("无日期", null),
        })
        {
            var value = date;
            var chip = new Button { Content = label, Padding = new Thickness(8, 3), MinHeight = 0, FontSize = 12, Margin = new Thickness(0, 0, 4, 4), IsEnabled = _draft.CanEdit };
            StyleControl(chip, "CardGhostButton");
            chip.Click += (_, _) =>
            {
                _changeDue.IsChecked = true;
                _due.IsVisible = true;
                _due.IsEnabled = _draft.CanEdit;
                _due.SelectedDate = value;
                MarkDirty();
            };
            chips.Children.Add(chip);
        }
        var stack = new StackPanel { Children = { dueHead, _due, chips } };
        return Field("截止", stack);
    }

    private Control BuildChecklistSection()
    {
        var section = new StackPanel { Spacing = 6 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(_progress);
        section.Children.Add(header);
        section.Children.Add(_emptySteps);
        section.Children.Add(_rows);

        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        addRow.Children.Add(_newSteps);
        _add = new Button { Content = "添加步骤", IsEnabled = _draft.CanEdit, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        StyleControl(_add, "CardButton");
        _add.Click += (_, _) => { if (!CommitNewSteps()) return; MarkDirty(); Refresh(); _newSteps.Focus(); };
        Grid.SetColumn(_add, 1);
        addRow.Children.Add(_add);
        _newSteps.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                if (!_add.IsEnabled) return;
                _add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                e.Handled = true;
            }
        };
        section.Children.Add(addRow);

        _undo = new Button { Content = "撤销删除", IsEnabled = _draft.CanEdit, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
        StyleControl(_undo, "CardGhostButton");
        _undo.Click += (_, _) =>
        {
            if (_undoDepth == 0) return;
            CommitRows();
            _draft.UndoDelete();
            _undoDepth = Math.Max(0, _undoDepth - 1);
            MarkDirty();
            Refresh();
        };
        section.Children.Add(_undo);
        return section;
    }

    private Control BuildNotesSection()
    {
        var panel = new StackPanel { Spacing = 6 };
        _notesPanel = new StackPanel { Spacing = 6 };
        _notesLabel = new TextBlock { Text = "备注" };
        _notesLabel.Bind(TextBlock.ForegroundProperty, _notesLabel.GetResourceObservable("MutedForegroundBrush"));
        _notesPanel.Children.Add(_notesLabel);
        _notesPanel.Children.Add(_notes);
        _convertPreview = new Button { Content = "逐行转为步骤（预览）" };
        StyleControl(_convertPreview, "CardGhostButton");
        _convertPreview.IsEnabled = _draft.CanEdit;
        _convertPreview.Click += (_, _) =>
        {
            if (_draft.Steps != null) return;
            _previewNotes = _notes.Text ?? "";
            ShowMessage("将忽略空行：\n" + string.Join("\n", TodoEditor.ConversionPreview(_previewNotes)), false);
            _confirm.IsVisible = true;
        };
        StyleControl(_confirm, "CardButton");
        _confirm.IsEnabled = _draft.CanEdit;
        _confirm.Click += (_, _) =>
        {
            if (!_confirm.IsVisible) return;
            if ((_notes.Text ?? "") != _previewNotes)
            {
                _confirm.IsVisible = false;
                ShowMessage("备注已修改，请重新预览", true);
                return;
            }
            _draft.Description = _previewNotes!;
            _draft.ConvertToSteps();
            _confirm.IsVisible = false;
            MarkDirty();
            ClearMessage();
            Refresh();
        };
        _notesActions = new WrapPanel { Margin = new Thickness(0, 2, 0, 0), Children = { _convertPreview, _confirm } };
        _notesPanel.Children.Add(_notesActions);
        panel.Children.Add(_notesPanel);
        _stepsHint = new TextBlock
        {
            Text = "步骤已保存在备注字段中（Markdown 清单）",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            IsVisible = false,
        };
        _stepsHint.Bind(TextBlock.ForegroundProperty, _stepsHint.GetResourceObservable("MutedForegroundBrush"));
        panel.Children.Add(_stepsHint);
        return panel;
    }

    private Button _convertPreview = null!;

    private static Control Field(string label, Control input)
    {
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
        caption.Bind(TextBlock.ForegroundProperty, caption.GetResourceObservable("MutedForegroundBrush"));
        Grid.SetColumn(input, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("64,*"),
            Margin = new Thickness(0, 0, 0, 2),
            Children = { caption, input },
        };
    }

    private static void StyleControl(Control control, string theme) =>
        control.Bind(ThemeProperty, control.GetResourceObservable(theme));

    private void MarkDirty()
    {
        if (_draft.CanEdit) _dirty = true;
    }

    private void ClearMessageForEdit()
    {
        if (_messageBanner.IsVisible && _message.Text != "备注已修改，请重新预览")
            ClearMessage();
    }

    private void ClearMessage()
    {
        _message.Text = "";
        _messageBanner.IsVisible = false;
    }

    private void ShowMessage(string text, bool error)
    {
        _message.Text = text;
        _messageBanner.IsVisible = true;
        _messageBanner.Bind(Border.BorderBrushProperty, _messageBanner.GetResourceObservable(error ? "DangerBrush" : "AccentTextBrush"));
        _message.Bind(TextBlock.ForegroundProperty, _message.GetResourceObservable(error ? "DangerBrush" : "AccentTextBrush"));
        _messageBanner.Opacity = 0.3;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _messageBanner.Opacity = 1, Avalonia.Threading.DispatcherPriority.Background);
    }

    private bool CommitNewSteps()
    {
        CommitRows();
        var pending = _newSteps.Text ?? "";
        if (string.IsNullOrWhiteSpace(pending)) return true;
        if (_draft.Steps == null)
        {
            if (!string.IsNullOrWhiteSpace(_notes.Text))
            {
                ShowMessage("请先明确转换备注", true);
                return false;
            }
            _draft.Description = _notes.Text ?? "";
        }
        _draft.AddSteps(pending);
        _newSteps.Clear();
        return true;
    }

    private void CommitRows()
    {
        for (var i = _rows.Children.Count - 1; i >= 0; i--)
        {
            var row = (StackPanel)_rows.Children[i];
            var check = (CheckBox)row.Children[0];
            var text = (TextBox)row.Children[1];
            _draft.SetStep(i, text.Text ?? "", check.IsChecked == true);
        }
    }

    private void Refresh()
    {
        foreach (var oldRow in _rows.Children.OfType<StackPanel>())
        {
            if (oldRow.Children.Count > 1 && oldRow.Children[1] is TextBox oldText)
                DetachAdorner(oldText);
        }
        _rows.Children.Clear();
        if (!_notes.IsVisible && _draft.Steps == null) _notes.Text = _draft.Description;
        var stepsMode = _draft.Steps != null;
        _notesPanel.IsVisible = !stepsMode;
        _notes.IsVisible = !stepsMode;
        _notesLabel.IsVisible = !stepsMode;
        _notesActions.IsVisible = !stepsMode;
        _convertPreview.IsVisible = !stepsMode;
        _stepsHint.IsVisible = stepsMode;
        if (stepsMode) _confirm.IsVisible = false;
        _undo.IsVisible = _draft.CanEdit && _undoDepth > 0;
        UpdateNewStepsEnabled();
        var steps = _draft.Steps;
        _progress.Text = steps == null ? "步骤（可选）" : $"步骤 {steps.Count - _draft.Remaining}/{steps.Count}" + (steps.Count > 0 && _draft.Remaining == 0 && !_draft.Completed ? " · 可完成待办" : "");
        _emptySteps.IsVisible = steps == null || steps.Count == 0;
        if (steps == null) return;
        for (var i = 0; i < steps.Count; i++)
        {
            var index = i;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var check = new CheckBox { IsChecked = steps[i].Completed, IsEnabled = _draft.CanEdit };
            var text = new TextBox { Text = steps[i].Text, Width = 300, IsReadOnly = !_draft.CanEdit };
            ApplyStepVisual(text, check.IsChecked == true);
            check.IsCheckedChanged += (_, _) =>
            {
                var done = check.IsChecked == true;
                _draft.SetStep(index, text.Text ?? "", done);
                ApplyStepVisual(text, done);
                UpdateProgress();
                MarkDirty();
            };
            text.LostFocus += (_, _) => { _draft.SetStep(index, text.Text ?? "", check.IsChecked == true); MarkDirty(); };
            text.TextChanged += (_, _) => MarkDirty();
            StyleControl(check, "CardCheckBox");
            StyleControl(text, "CardTextBox");
            row.Children.Add(check); row.Children.Add(text);
            foreach (var (label, delta) in new[] { ("↑", -1), ("↓", 1), ("删除", 0) })
            {
                var button = new Button { Content = label, IsEnabled = _draft.CanEdit, Padding = new Thickness(7, 3), MinHeight = 0 };
                StyleControl(button, "CardGhostButton");
                button.Click += (_, _) =>
                {
                    CommitRows();
                    if (delta == 0)
                    {
                        var before = _draft.Steps?.Count ?? 0;
                        _draft.DeleteStep(index);
                        if ((_draft.Steps?.Count ?? 0) < before) _undoDepth++;
                    }
                    else _draft.MoveStep(index, delta);
                    MarkDirty();
                    Refresh();
                };
                row.Children.Add(button);
            }
            _rows.Children.Add(row);
        }
    }

    private void ApplyStepVisual(TextBox text, bool done)
    {
        text.FontStyle = done ? FontStyle.Italic : FontStyle.Normal;
        text.Opacity = done ? 0.65 : 1.0;
        text.Classes.Set("completed", done);
        text.Bind(TextBox.ForegroundProperty, text.GetResourceObservable(done ? "MutedForegroundBrush" : "ForegroundBrush"));
        if (done)
        {
            if (AdornerLayer.GetAdorner(text) is not StrikethroughAdorner)
                AdornerLayer.SetAdorner(text, new StrikethroughAdorner(text));
        }
        else
        {
            DetachAdorner(text);
        }
    }

    private static void DetachAdorner(TextBox text)
    {
        if (AdornerLayer.GetAdorner(text) is StrikethroughAdorner adorner)
        {
            adorner.Detach();
            AdornerLayer.SetAdorner(text, null);
        }
    }

    /// <summary>Avalonia's TextBox has no TextDecorations; a thin non-interactive adorner draws
    /// the completed-step strike line over the text without changing the row's editing controls.</summary>
    internal sealed class StrikethroughAdorner : Control, IDisposable
    {
        private readonly TextBox _target;
        private bool _attached;

        internal bool IsAttached => _attached;

        public static readonly StyledProperty<IBrush?> StrokeProperty =
            AvaloniaProperty.Register<StrikethroughAdorner, IBrush?>(nameof(Stroke));

        public IBrush? Stroke
        {
            get => GetValue(StrokeProperty);
            set => SetValue(StrokeProperty, value);
        }

        public StrikethroughAdorner(TextBox target)
        {
            _target = target;
            IsHitTestVisible = false;
            Focusable = false;
            this.Bind(StrokeProperty, this.GetResourceObservable("MutedForegroundBrush"));
            target.PropertyChanged += OnTargetPropertyChanged;
            target.TextChanged += OnTargetTextChanged;
            _attached = true;
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _target.PropertyChanged -= OnTargetPropertyChanged;
            _target.TextChanged -= OnTargetTextChanged;
        }

        public void Dispose() => Detach();

        private void OnTargetTextChanged(object? sender, TextChangedEventArgs e)
        {
            if (!_attached) return;
            InvalidateVisual();
        }

        private void OnTargetPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (!_attached) return;
            if (e.Property == TextBox.TextProperty
                || e.Property == TextBox.FontFamilyProperty
                || e.Property == TextBox.FontSizeProperty
                || e.Property == TextBox.FontStyleProperty
                || e.Property == TextBox.FontWeightProperty
                || e.Property == TextBox.FontStretchProperty
                || e.Property == TextBox.PaddingProperty)
            {
                InvalidateVisual();
            }
        }

        protected override Size MeasureOverride(Size availableSize) =>
            new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

        public override void Render(DrawingContext context)
        {
            var height = Bounds.Height;
            if (height <= 0) return;
            var text = _target.Text;
            if (string.IsNullOrEmpty(text)) return;
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(_target.FontFamily, _target.FontStyle, _target.FontWeight, _target.FontStretch),
                _target.FontSize,
                Brushes.Black);
            var startX = Math.Max(0, _target.Padding.Left);
            var width = Math.Max(0, Bounds.Width);
            var endX = Math.Min(startX + formatted.Width, width);
            if (endX <= startX) return;
            var pen = new Pen(Stroke ?? Brushes.Gray, 1.2);
            var y = Math.Round(height / 2) + 0.5;
            context.DrawLine(pen, new Point(startX, y), new Point(endX, y));
        }
    }

    private void UpdateProgress()
    {
        var steps = _draft.Steps;
        if (steps == null) return;
        _progress.Text = $"步骤 {steps.Count - _draft.Remaining}/{steps.Count}" + (steps.Count > 0 && _draft.Remaining == 0 && !_draft.Completed ? " · 可完成待办" : "");
    }

    private void UpdateNewStepsEnabled()
    {
        var enabled = _draft.CanEdit && (_draft.Steps != null || string.IsNullOrWhiteSpace(_notes.Text));
        _newSteps.IsEnabled = enabled;
        if (_add != null) _add.IsEnabled = enabled;
    }

    private async Task TrySaveAsync()
    {
        if (!_draft.CanEdit) return;
        if (string.IsNullOrWhiteSpace(_title.Text))
        {
            ShowMessage("请输入标题", true);
            _title.Focus();
            return;
        }
        if (!CommitNewSteps()) return;
        _draft.Title = _title.Text;
        if (_draft.Steps == null) _draft.Description = _notes.Text ?? "";
        _draft.ChangeDue = _changeDue.IsChecked == true;
        _draft.Due = _due.SelectedDate is { } d ? DateOnly.FromDateTime(d) : null;
        _dirty = false;
        _allowClose = true;
        Close(true);
        await Task.CompletedTask;
    }

    private async Task RequestCancelAsync()
    {
        if (_dirty && _draft.CanEdit)
        {
            _discardBar.IsVisible = true;
            return;
        }
        _allowClose = true;
        Close(false);
        await Task.CompletedTask;
    }

    private void ConvertToEvent()
    {
        if (_convert.IsVisible == false) return;
        // Snapshot the current UI state without writing pending new steps into the original task.
        CommitRows();
        var due = _changeDue.IsChecked == true
            ? (_due.SelectedDate is { } d ? DateOnly.FromDateTime(d) : (DateOnly?)null)
            : ParseOriginalDue();
        var notes = _draft.Steps == null
            ? (_notes.Text ?? "")
            : string.Join("\n", (_draft.Steps ?? []).Select(s => (s.Completed ? "[x] " : "[ ] ") + s.Text));
        var pending = (_newSteps.Text ?? "")
            .ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pending.Length > 0)
        {
            var pendingNotes = string.Join("\n", pending);
            notes = string.IsNullOrWhiteSpace(notes) ? pendingNotes : notes.TrimEnd('\r', '\n') + "\n" + pendingNotes;
        }
        EventDraft = new TodoEventDraft(_title.Text ?? "", notes, due);
        _allowClose = true;
        Close(false);
    }

    private DateOnly? ParseOriginalDue()
    {
        if (_draft.DueValue is { } dv) return TodoDueDate.Day(dv, TimeZoneInfo.Local);
        return DateOnly.TryParse(_draft.OriginalDue, out var parsed) ? parsed : null;
    }

    private void OnDrag(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled) return;
        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
        {
            MoveDragRequested(e);
            e.Handled = true;
        }
    }

    private async void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            e.Handled = true;
            await TrySaveAsync();
            return;
        }
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_discardBar.IsVisible) { _discardBar.IsVisible = false; return; }
            await RequestCancelAsync();
        }
    }
}
