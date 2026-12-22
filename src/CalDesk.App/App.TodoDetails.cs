using CalDesk.App.Diagnostics;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.App.Windowing;

namespace CalDesk.App;

public partial class App
{
    private void OpenTodoDetails(TodoCalendarIdentity identity) =>
        _ = StartupLog.ObserveAsync(OpenTodoDetailsAsync(identity), "Opening task details");

    private async Task OpenTodoDetailsAsync(TodoCalendarIdentity identity)
    {
        await using var session = new TodoSession(Store.Todos,
            async ct => (await Store.Accounts.GetAllAsync(ct)).FirstOrDefault(), () => NotifyTodoChanged());
        try
        {
            var row = await session.FindAsync(identity, CancellationToken.None);
            if (row == null)
            {
                ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, "此待办已不可用，请刷新后重试。", "CalDesk", () => _windows?.ReapplyWindowModes());
                return;
            }
            if (row.Conflict is { } conflict)
            {
                if (row.IsListReadOnly)
                    ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, "清单只读，无法处理此冲突。", "CalDesk", () => _windows?.ReapplyWindowModes());
                else
                    await ShowDialogAsync(new TodoConflictWindow(conflict));
                return;
            }
            var draft = row.Edit();
            string? error = null;
            while (true)
            {
                var editor = new TodoEditorWindow(draft);
                if (error != null) editor.Title = error;
                bool saved = false;
                var owner = _windows?.VisibleWindow;
                if (owner is not { IsVisible: true }) return;
                using var bounds = new DialogBounds(editor, owner);
                editor.Topmost = owner.Topmost;
                editor.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner;
                try { saved = await editor.ShowDialog<bool>(owner); }
                finally { _windows?.ReapplyWindowModes(); }
                if (!saved) return;
                try { await row.SaveAsync(draft, CancellationToken.None); return; }
                catch (Exception ex)
                {
                    error = TodoSession.ErrorMessage(ex);
                    var recovery = new TodoSaveRecoveryWindow(error, TodoSaveRecoveryWindow.DraftText(draft)) { Topmost = owner.Topmost };
                    bool reload;
                    try { reload = await recovery.ShowDialog<bool>(owner); }
                    finally { _windows?.ReapplyWindowModes(); }
                    if (!reload) return;
                    row = await session.FindAsync(identity, CancellationToken.None);
                    if (row == null || row.Conflict != null)
                    {
                        ShowMessageWithReapply(ShowMessage, owner, "最新待办不可用或存在同步冲突，请刷新后处理。", "CalDesk", () => _windows?.ReapplyWindowModes());
                        return;
                    }
                    draft = row.Edit();
                    error = null;
                }
            }
        }
        catch (Exception ex)
        {
            ShowMessageWithReapply(ShowMessage, _windows?.VisibleWindow, TodoSession.ErrorMessage(ex), "CalDesk", () => _windows?.ReapplyWindowModes());
        }
    }
}
