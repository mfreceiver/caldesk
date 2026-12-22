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
    private readonly DatePicker _due = new();
    private readonly CheckBox _changeDue = new() { Content = "修改截止日期（留空为无日期）" };
    private string? _previewNotes;

    public TodoEditorWindow(TodoEditor draft)
    {
        _draft = draft;
        Title = "编辑待办"; Width = 520; Height = 650;
        _title.Text = draft.Title;
        _title.IsReadOnly = !draft.CanEdit;
        _notes.IsReadOnly = !draft.CanEdit;
        _changeDue.IsEnabled = draft.CanEdit;
        _due.IsEnabled = draft.CanEdit;
        _notes.Text = draft.Description;
        _notes.TextChanged += (_, _) => UpdateNewStepsEnabled();
        var content = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(16) };
        content.Children.Add(new TextBlock { Text = draft.ListName });
        content.Children.Add(_title);
        content.Children.Add(new TextBlock { Text = "当前截止：" + (draft.OriginalDue ?? "无") });
        content.Children.Add(_changeDue); content.Children.Add(_due);
        content.Children.Add(_progress); content.Children.Add(_rows);
        content.Children.Add(_notes);
        var convert = new Button { Content = "逐行转为步骤（预览）", IsEnabled = draft.CanEdit };
        convert.Click += (_, _) => { if (_draft.Steps != null) return; _previewNotes = _notes.Text ?? ""; _message.Text = "将忽略空行：\n" + string.Join("\n", TodoEditor.ConversionPreview(_previewNotes)); _confirm.IsVisible = true; };
        content.Children.Add(convert); content.Children.Add(_confirm);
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
        content.Children.Add(add);
        var undo = new Button { Content = "撤销删除", IsEnabled = draft.CanEdit };
        undo.Click += (_, _) => { CommitRows(); _draft.UndoDelete(); Refresh(); };
        content.Children.Add(undo); content.Children.Add(_message);
        var save = new Button { Content = "保存", IsEnabled = draft.CanEdit };
        save.Click += (_, _) => { if (string.IsNullOrWhiteSpace(_title.Text)) { _message.Text = "请输入标题"; return; } if (!CommitNewSteps()) return; _draft.Title = _title.Text; if (_draft.Steps == null) _draft.Description = _notes.Text ?? ""; _draft.ChangeDue = _changeDue.IsChecked == true; _draft.Due = _due.SelectedDate is { } d ? DateOnly.FromDateTime(d.DateTime) : null; Close(true); };
        content.Children.Add(save);
        var cancel = new Button { Content = "取消" }; cancel.Click += (_, _) => Close(false); content.Children.Add(cancel);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Refresh();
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
            row.Children.Add(check); row.Children.Add(text);
            foreach (var (label, delta) in new[] { ("↑", -1), ("↓", 1), ("删除", 0) })
            {
                var button = new Button { Content = label, IsEnabled = _draft.CanEdit };
                button.Click += (_, _) => { CommitRows(); if (delta == 0) _draft.DeleteStep(index); else _draft.MoveStep(index, delta); Refresh(); };
                row.Children.Add(button);
            }
            _rows.Children.Add(row);
        }
    }
    private void UpdateNewStepsEnabled() => _newSteps.IsEnabled = _draft.CanEdit && (_draft.Steps != null || string.IsNullOrWhiteSpace(_notes.Text));
}
