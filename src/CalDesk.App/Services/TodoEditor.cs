using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Services;

/// <summary>A snapshot of the task editor, used to start a new event without touching the task.</summary>
public sealed record TodoEventDraft(string Title, string Notes, DateOnly? Due);

/// <summary>A task draft; callers retain it when a conditional write fails.</summary>
public sealed class TodoEditor
{
    private readonly CalDavClient? _client;
    private readonly CalendarInfo _list;
    private readonly TodoItem _item;
    private readonly Stack<(int Index, string Line)> _deleted = new();
    private string _description;
    private DateOnly? _due;
    private bool _changeDue;
    private bool _moveDue;

    public TodoEditor(CalDavClient client, CalendarInfo list, TodoItem item)
    {
        _client = client;
        _list = list;
        _item = item;
        Title = item.Title;
        _description = item.Description;
        Steps = TodoChecklist.Parse(_description)?.ToList();
    }

    public TodoEditor(CalendarInfo list, TodoItem item) : this(null!, list, item) { }

    public string Title { get; set; }
    public string Description { get => _description; set { _description = value; Steps = TodoChecklist.Parse(value)?.ToList(); } }
    public List<TodoChecklist.Item>? Steps { get; private set; }
    public DateOnly? Due { get => _due; set { _due = value; _moveDue = false; } }
    public bool ChangeDue { get => _changeDue; set { _changeDue = value; _moveDue = false; } }
    public void MoveTo(DateOnly date) { _due = date; _changeDue = true; _moveDue = true; }
    public bool CanEdit => _item.CanToggle && !_list.IsReadOnly;
    public string? ReadOnlyReason => _list.IsReadOnly ? "清单只读" : _item.ReadOnlyReason;
    public string ListName => _list.DisplayName ?? "";
    public CalendarInfo List => _list;
    public string? OriginalDue => _item.Due;
    internal TodoCalendarDue? DueValue => TodoDueDate.FromIcal(_item.DueValue);
    public int Remaining => Steps?.Count(x => !x.Completed) ?? 0;
    public bool Completed => _item.Completed;

    public IReadOnlyList<string> ConversionPreview() => ConversionPreview(_description);
    public static IReadOnlyList<string> ConversionPreview(string description) => description.ReplaceLineEndings("\n").Split('\n').Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
    private void RefreshSteps() => Steps = TodoChecklist.Parse(_description)?.ToList();
    public void ConvertToSteps() { _description = TodoChecklist.Convert(_description); RefreshSteps(); }
    public void AddSteps(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (lines.Length == 0) return;
        var separator = _description.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var converted = TodoChecklist.Convert(string.Join("\n", lines)).ReplaceLineEndings(separator);
        _description += (_description.Length > 0 && !_description.EndsWith('\n') ? separator : "") + converted;
        RefreshSteps();
    }
    public void SetStep(int index, string text, bool completed)
    {
        if (Steps == null || index < 0 || index >= Steps.Count) return;
        if (Steps[index].Completed != completed) _description = TodoChecklist.Toggle(_description, index);
        _description = TodoChecklist.Edit(_description, index, text);
        RefreshSteps();
    }
    public void DeleteStep(int index)
    {
        if (Steps == null || index < 0 || index >= Steps.Count) return;
        _deleted.Push((index, TodoChecklist.LineAt(_description, index)!));
        _description = TodoChecklist.Remove(_description, index); RefreshSteps();
    }
    public void UndoDelete() { if (_deleted.TryPop(out var deleted)) { _description = TodoChecklist.Insert(_description, deleted.Index, deleted.Line); RefreshSteps(); } }
    public void MoveStep(int index, int delta) { _description = TodoChecklist.Move(_description, index, index + delta); RefreshSteps(); }
    public string BuildIcs() => _moveDue ? _item.MoveDue(Title, Description, _due!.Value) : _item.Update(Title, Description, Due, ChangeDue);
    public Task<PutResult> SaveAsync(CancellationToken ct = default) => _moveDue
        ? throw new InvalidOperationException("快捷改期须通过 BuildIcs 保存。")
        : (_client ?? throw new InvalidOperationException("此草稿没有在线客户端")).UpdateTodoAsync(_list, _item, Title, Description, Due, ChangeDue, ct);
}
