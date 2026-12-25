using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

/// <summary>Shown when saving a task failed after the editor closed. The draft stays copyable and
/// the only forward action is an explicit reload of the latest server version.</summary>
public sealed class TodoSaveRecoveryWindow : Window
{
    public TodoSaveRecoveryWindow(string error, string draft)
    {
        Title = "保存失败";
        Width = 560;
        Height = 480;
        MinWidth = 440;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);
        this.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ForegroundBrush"));
        this.Bind(FontFamilyProperty, this.GetResourceObservable("AppFont"));
        this.Bind(FontSizeProperty, this.GetResourceObservable("FontBase"));

        var headingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var heading = new TextBlock { Text = "保存失败", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        heading.Bind(TextBlock.FontSizeProperty, heading.GetResourceObservable("FontHeader"));
        var closeX = new Button { Content = "✕", Padding = new Thickness(10, 4, 10, 4) };
        StyleControl(closeX, "CardGhostButton");
        closeX.Bind(Button.ForegroundProperty, closeX.GetResourceObservable("MutedForegroundBrush"));
        closeX.Click += (_, _) => Close(false);
        Grid.SetColumn(closeX, 1);
        headingRow.Children.Add(heading);
        headingRow.Children.Add(closeX);
        var header = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 10, 14, 10),
            Child = headingRow,
        };
        header.Bind(Border.BorderBrushProperty, header.GetResourceObservable("BorderBrush"));
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };

        var errorText = new TextBlock
        {
            Text = error,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        errorText.Bind(TextBlock.ForegroundProperty, errorText.GetResourceObservable("DangerBrush"));
        var guidance = new TextBlock
        {
            Text = "草稿未保存。请先复制需要保留的内容，再选择重新加载最新版本。",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        guidance.Bind(TextBlock.ForegroundProperty, guidance.GetResourceObservable("MutedForegroundBrush"));
        var warning = new Border
        {
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 4, Children = { errorText, guidance } },
        };
        warning.Bind(Border.BackgroundProperty, warning.GetResourceObservable("HeaderBrush"));
        warning.Bind(Border.BorderBrushProperty, warning.GetResourceObservable("DangerBrush"));

        var draftLabel = new TextBlock { Text = "未保存的草稿", FontSize = 12 };
        draftLabel.Bind(TextBlock.ForegroundProperty, draftLabel.GetResourceObservable("MutedForegroundBrush"));

        var draftBox = new TextBox
        {
            Text = draft,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 180,
            Height = 220,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        StyleControl(draftBox, "CardTextBox");

        var copy = new Button { Content = "复制草稿", MinWidth = 88 };
        StyleControl(copy, "CardButton");
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(draft);
                    copy.Content = "已复制";
                }
            }
            catch (Exception)
            {
                copy.Content = "复制失败";
            }
        };

        var reload = new Button { Content = "重新加载最新版本", MinWidth = 132 };
        StyleControl(reload, "CardPrimaryButton");
        reload.Click += (_, _) => Close(true);
        var cancel = new Button { Content = "关闭", MinWidth = 88 };
        StyleControl(cancel, "CardButton");
        cancel.Click += (_, _) => Close(false);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, reload },
        };
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(0, 4, 0, 0),
            Children = { copy, buttons },
        };
        Grid.SetColumn(buttons, 1);

        var content = new StackPanel
        {
            Margin = new Thickness(18, 12, 18, 16),
            Spacing = 10,
            Children = { warning, draftLabel, draftBox, footer },
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(content, 1);
        root.Children.Add(header);
        root.Children.Add(content);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape)
            {
                e.Handled = true;
                Close(false);
            }
        };
    }

    private static void StyleControl(Control control, string theme) =>
        control.Bind(ThemeProperty, control.GetResourceObservable(theme));

    public static string DraftText(TodoEditor draft) =>
        $"标题：{draft.Title}\n截止日期：{(draft.ChangeDue ? draft.Due?.ToString("yyyy-MM-dd") ?? "无" : draft.OriginalDue ?? "无")}\n\n{draft.Description}";
}
