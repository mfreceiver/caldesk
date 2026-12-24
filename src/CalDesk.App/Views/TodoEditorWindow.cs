using Avalonia;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

/// <summary>Edits a draft. The caller writes it after a successful dialog result.</summary>
public sealed class TodoEditorWindow : Window
{
    private readonly TodoEditor _draft;
    private readonly StackPanel _rows = new() { Spacing = 4 };
    private readonly TextBlock _progress = new();
    private readonly TextBox _title = new();
    private readonly TextBox _notes = new() { AcceptsReturn = true, MinHeight = 100 };
    private readonly TextBox _newSteps = new() { AcceptsReturn = true, PlaceholderText = "添加步骤，每行一项" };
    private readonly TextBlock _message = new();
    private readonly CalendarDatePicker _due = new() { PlaceholderText = "无日期" };
    private readonly CheckBox _changeDue = new() { Content = "修改截止日期" };
    private string? _previewNotes;

    public TodoEditorWindow(TodoEditor draft)
    {
        _draft = draft;
        Title = draft.CanEdit ? "编辑待办" : "待办详情";
        Width = 500;
        Height = 480;
        ShowInTaskbar = false;
        this.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ForegroundBrush"));
        this.Bind(FontFamilyProperty, this.GetResourceObservable("AppFont"));
        this.Bind(FontSizeProperty, this.GetResourceObservable("FontBase"));
        StyleControl(_title, "CardTextBox");
        StyleControl(_notes, "CardTextBox");
        StyleControl(_newSteps, "CardTextBox");
        StyleControl(_due, "CardDatePicker");
        StyleControl(_changeDue, "CardCheckBox");
        _notes.TextWrapping = _newSteps.TextWrapping = TextWrapping.Wrap;
        _message.TextWrapping = TextWrapping.Wrap;
        _progress.FontWeight = FontWeight.SemiBold;
        _changeDue.IsChecked = draft.ChangeDue;
        _due.SelectedDate = (draft.ChangeDue ? draft.Due : TodoDueDate.Day(draft.DueValue, TimeZoneInfo.Local))?.ToDateTime(TimeOnly.MinValue);
        _due.IsVisible = draft.ChangeDue;
        _changeDue.IsCheckedChanged += (_, _) => _due.IsVisible = _changeDue.IsChecked == true;
        _title.Text = draft.Title;
        _title.IsReadOnly = !draft.CanEdit;
        _notes.IsReadOnly = !draft.CanEdit;
        _changeDue.IsEnabled = draft.CanEdit;
        _due.IsEnabled = draft.CanEdit;
        _notes.Text = draft.Description;
        _notes.TextChanged += (_, _) => UpdateNewStepsEnabled();
        var content = new StackPanel { Spacing = 10 };
        var name = new TextBlock { Text = draft.ListName, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold };
        name.Bind(FontSizeProperty, name.GetResourceObservable("FontHeader"));
        content.Children.Add(name);
        if (!draft.CanEdit) content.Children.Add(new TextBlock { Text = draft.ReadOnlyReason, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(Field("标题", _title));
        var currentDue = new TextBlock { Text = draft.OriginalDue ?? "无日期", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(_changeDue, 1);
        content.Children.Add(Field("截止", new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { currentDue, _changeDue } }));
        _due.HorizontalAlignment = HorizontalAlignment.Stretch;
        _due.Margin = new Thickness(64, 0, 0, 0);
        content.Children.Add(_due);
        content.Children.Add(_progress); content.Children.Add(_rows);
        content.Children.Add(_notes);
        var convert = new Button { Content = "逐行转为步骤（预览）", IsEnabled = draft.CanEdit };
        convert.Click += (_, _) => { if (_draft.Steps != null) return; _previewNotes = _notes.Text ?? ""; _message.Text = "将忽略空行：\n" + string.Join("\n", TodoEditor.ConversionPreview(_previewNotes)); _confirm.IsVisible = true; };
        StyleControl(convert, "CardGhostButton");
        StyleControl(_confirm, "CardButton");
        content.Children.Add(new WrapPanel { Children = { convert, _confirm } });
        convert.Bind(IsVisibleProperty, _notes.GetObservable(IsVisibleProperty));
        _confirm.Click += (_, _) =>
        {
            if (!_confirm.IsVisible) return;
            if ((_notes.Text ?? "") != _previewNotes)
            {
                _confirm.IsVisible = false;
                _message.Text = "备注已修改，请重新预览";
                return;
            }
            _draft.Description = _previewNotes!; _draft.ConvertToSteps(); _confirm.IsVisible = false; Refresh();
        };
        content.Children.Add(_newSteps);
        var add = new Button { Content = "添加步骤", IsEnabled = draft.CanEdit };
        add.Click += (_, _) => { if (!CommitNewSteps()) return; Refresh(); };
        _newSteps.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); e.Handled = true; } };
        StyleControl(add, "CardButton");
        var undo = new Button { Content = "撤销删除", IsEnabled = draft.CanEdit };
        undo.Click += (_, _) => { CommitRows(); _draft.UndoDelete(); Refresh(); };
        StyleControl(undo, "CardGhostButton");
        content.Children.Add(new WrapPanel { Children = { add, undo } });
        content.Children.Add(_message);
        var save = new Button { Content = "保存", IsEnabled = draft.CanEdit };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_title.Text)) { _message.Text = "请输入标题"; return; }
            if (!CommitNewSteps()) return;
            _draft.Title = _title.Text;
            if (_draft.Steps == null) _draft.Description = _notes.Text ?? "";
            _draft.ChangeDue = _changeDue.IsChecked == true;
            _draft.Due = _due.SelectedDate is { } d ? DateOnly.FromDateTime(d) : null;
            Close(true);
        };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        StyleControl(cancel, "CardButton");
        StyleControl(save, "CardPrimaryButton");
        var scroll = new ScrollViewer { Content = content };
        StyleControl(scroll, "SlimScrollViewer");
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 16, 0, 0),
            Children = { cancel, save }
        };
        Grid.SetRow(footer, 1);
        Content = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto"), Children = { scroll, footer } };
        Refresh();
    }
    private static void StyleControl(Control control, string theme) =>
        control.Bind(ThemeProperty, control.GetResourceObservable(theme));

    private static Grid Field(string label, Control input)
    {
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        caption.Bind(ForegroundProperty, caption.GetResourceObservable("MutedForegroundBrush"));
        Grid.SetColumn(input, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("64,*"), Children = { caption, input } };
    }

    private bool CommitNewSteps()
    {
        CommitRows();
        var pending = _newSteps.Text ?? "";
        if (string.IsNullOrWhiteSpace(pending)) return true;
        if (_draft.Steps == null)
        {
            if (!string.IsNullOrWhiteSpace(_notes.Text)) { _message.Text = "请先明确转换备注"; return false; }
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
    private readonly Button _confirm = new() { Content = "确认转换", IsVisible = false };
    private void Refresh()
    {
        _rows.Children.Clear();
        if (!_notes.IsVisible && _draft.Steps == null) _notes.Text = _draft.Description;
        _notes.IsVisible = _draft.Steps == null;
        _confirm.IsVisible = false;
        UpdateNewStepsEnabled();
        var steps = _draft.Steps;
        _progress.Text = steps == null ? "备注" : $"步骤 {steps.Count - _draft.Remaining}/{steps.Count}" + (steps.Count > 0 && _draft.Remaining == 0 && !_draft.Completed ? " · 可完成待办" : "");
        if (steps == null) return;
        for (var i = 0; i < steps.Count; i++)
        {
            var index = i;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var check = new CheckBox { IsChecked = steps[i].Completed, IsEnabled = _draft.CanEdit };
            var text = new TextBox { Text = steps[i].Text, Width = 220, IsReadOnly = !_draft.CanEdit };
            check.IsCheckedChanged += (_, _) => { _draft.SetStep(index, text.Text ?? "", check.IsChecked == true); _progress.Text = $"步骤 {_draft.Steps!.Count - _draft.Remaining}/{_draft.Steps.Count}"; };
            text.LostFocus += (_, _) => _draft.SetStep(index, text.Text ?? "", check.IsChecked == true);
            StyleControl(check, "CardCheckBox");
            StyleControl(text, "CardTextBox");
            row.Children.Add(check); row.Children.Add(text);
            foreach (var (label, delta) in new[] { ("↑", -1), ("↓", 1), ("删除", 0) })
            {
                var button = new Button { Content = label, IsEnabled = _draft.CanEdit };
                button.Click += (_, _) => { CommitRows(); if (delta == 0) _draft.DeleteStep(index); else _draft.MoveStep(index, delta); Refresh(); };
                StyleControl(button, "CardGhostButton");
                row.Children.Add(button);
            }
            _rows.Children.Add(row);
        }
    }
    private void UpdateNewStepsEnabled() => _newSteps.IsEnabled = _draft.CanEdit && (_draft.Steps != null || string.IsNullOrWhiteSpace(_notes.Text));
}
