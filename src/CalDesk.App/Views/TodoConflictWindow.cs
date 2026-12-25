using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

/// <summary>Shows the versions captured when the conflict was loaded. The two captured versions are
/// presented as parallel cards with field-level differences, while both the readable summary and the
/// raw iCalendar text remain available for copying.</summary>
public sealed class TodoConflictWindow : Window
{
    private bool _resolving;

    public TodoConflictWindow(TodoConflict conflict)
    {
        Title = "解决待办冲突";
        Width = 980;
        Height = 700;
        MinWidth = 720;
        MinHeight = 520;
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

        var local = TodoConflictSummary.Describe(conflict.LocalData);
        var remote = conflict.RemoteData == null ? null : TodoConflictSummary.Describe(conflict.RemoteData);

        var header = BuildHeader();
        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(18, 8, 18, 12),
                Spacing = 12,
                Children =
                {
                    BuildNotice(conflict.RemoteData == null
                        ? "服务器上的这个待办已被删除，而本地仍有修改。请选择保留本地版本，或接受删除。"
                        : "本地修改与服务器版本不一致。请对照下方高亮差异，选择要保留的版本。"),
                    BuildVersions(local, remote, conflict.LocalData, conflict.RemoteData),
                },
            },
        };

        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Margin = new Thickness(0, 0, 12, 0),
        };
        message.Bind(TextBlock.ForegroundProperty, message.GetResourceObservable("DangerBrush"));

        var cancel = MakeButton("取消", "CardButton");
        cancel.Click += (_, _) => { if (!_resolving) Close(false); };

        var keep = MakeButton("保留本地", "CardButton");
        var accept = MakeButton(conflict.RemoteData == null ? "接受删除" : "使用服务器版本", "CardPrimaryButton");

        async Task Resolve(bool server)
        {
            if (_resolving) return;
            _resolving = true;
            keep.IsEnabled = accept.IsEnabled = cancel.IsEnabled = false;
            message.Text = "";
            try
            {
                await conflict.ResolveAsync(server, CancellationToken.None);
                Close(true);
            }
            catch (Exception)
            {
                message.Text = "冲突可能已变化，或服务器版本缺少可用的 ETag。请刷新后重试。";
                keep.IsEnabled = accept.IsEnabled = cancel.IsEnabled = true;
                _resolving = false;
            }
        }

        keep.Click += async (_, _) => await Resolve(false);
        accept.Click += async (_, _) => await Resolve(true);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, keep, accept },
        };
        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 10, 18, 12),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children = { message, buttons },
            },
        };
        Grid.SetColumn(buttons, 1);
        footer.Bind(Border.BorderBrushProperty, footer.GetResourceObservable("BorderBrush"));
        footer.Bind(Border.BackgroundProperty, footer.GetResourceObservable("HeaderBrush"));

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(header);
        root.Children.Add(body);
        root.Children.Add(footer);
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_resolving)
            {
                e.Handled = true;
                Close(false);
            }
        };
    }

    private Control BuildHeader()
    {
        var title = new TextBlock
        {
            Text = "解决待办冲突",
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.Bind(TextBlock.FontSizeProperty, title.GetResourceObservable("FontHeader"));

        var close = MakeButton("✕", "CardGhostButton");
        close.Padding = new Thickness(10, 4, 10, 4);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => Close(false);

        var header = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 10, 14, 10),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children = { title, close },
            },
        };
        Grid.SetColumn(close, 1);
        header.Bind(Border.BorderBrushProperty, header.GetResourceObservable("BorderBrush"));
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
        return header;
    }

    private static Control BuildNotice(string text)
    {
        var icon = new TextBlock
        {
            Text = "!",
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 8, 0),
        };
        icon.Bind(TextBlock.ForegroundProperty, icon.GetResourceObservable("WarningBrush"));
        var copy = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { icon, copy },
        };
        Grid.SetColumn(copy, 1);
        var border = new Border
        {
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("HeaderBrush"));
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("WarningBrush"));
        return border;
    }

    private Control BuildVersions(TodoConflictVersionInfo local, TodoConflictVersionInfo? remote, string localData, string? remoteData)
    {
        var cards = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        var localCard = BuildVersionCard("本地版本", local, remote, false, localData, local: true);
        cards.Children.Add(localCard);

        Control remoteCard = remote == null
            ? BuildDeletedCard()
            : BuildVersionCard("服务器版本", remote, local, true, remoteData!, local: false);
        Grid.SetColumn(remoteCard, 1);
        remoteCard.Margin = new Thickness(10, 0, 0, 0);
        localCard.Margin = new Thickness(0, 0, 10, 0);
        cards.Children.Add(remoteCard);
        return cards;
    }

    private static Control BuildDeletedCard()
    {
        var title = new TextBlock { Text = "服务器版本", FontWeight = FontWeight.SemiBold };
        var deleted = new TextBlock { Text = "服务器版本：任务已删除。", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
        deleted.Bind(TextBlock.ForegroundProperty, deleted.GetResourceObservable("DangerBrush"));
        var hint = new TextBlock
        {
            Text = "服务器上的这个待办已经不存在。保留本地会重新提交本地副本；接受删除会从本地移除该待办。",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        hint.Bind(TextBlock.ForegroundProperty, hint.GetResourceObservable("MutedForegroundBrush"));

        var panel = new StackPanel { Spacing = 10, Children = { title, deleted, hint } };
        var card = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("HeaderBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("DangerBrush"));
        return card;
    }

    private Control BuildVersionCard(string label, TodoConflictVersionInfo version, TodoConflictVersionInfo? other, bool isRemote, string raw, bool local)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable(isRemote ? "AccentBrush" : "MutedForegroundBrush"));
        var title = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var badgeText = new TextBlock { Text = version.StatusText, FontSize = 11 };
        badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("AccentTextBrush"));
        var badge = new Border
        {
            Padding = new Thickness(8, 2),
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText,
        };
        badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("AccentSoftBrush"));
        heading.Children.Add(dot);
        heading.Children.Add(title);
        heading.Children.Add(badge);

        var rows = new StackPanel { Spacing = 6 };
        rows.Children.Add(DiffRow("标题", version.Title, other == null || other.Title != version.Title));
        rows.Children.Add(DiffRow("截止", version.Due ?? "无日期", other == null || other.Due != version.Due));
        rows.Children.Add(DiffRow("状态", version.StatusText, other == null || other.StatusText != version.StatusText));
        rows.Children.Add(DiffRow("步骤", version.StepsText, other == null || other.StepsText != version.StepsText));
        rows.Children.Add(DiffRow("备注", version.NotesText, other == null || other.NotesText != version.NotesText));
        rows.Children.Add(DiffRow("更新时间", version.UpdatedText ?? "未知", other == null || other.UpdatedText != version.UpdatedText));

        var summaryLabel = new TextBlock { Text = "摘要", FontSize = 12 };
        summaryLabel.Bind(TextBlock.ForegroundProperty, summaryLabel.GetResourceObservable("MutedForegroundBrush"));
        var summaryBox = new TextBox
        {
            Text = version.Summary,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxHeight = 150,
        };
        StyleControl(summaryBox, "CardTextBox");

        var rawLabel = new TextBlock { Text = "原始内容（可复制）", FontSize = 12 };
        rawLabel.Bind(TextBlock.ForegroundProperty, rawLabel.GetResourceObservable("MutedForegroundBrush"));
        var rawBox = new TextBox
        {
            Text = raw,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 130,
        };
        StyleControl(rawBox, "CardTextBox");

        var panel = new StackPanel
        {
            Spacing = 8,
            Children = { heading, rows, summaryLabel, summaryBox, rawLabel, rawBox },
        };
        var card = new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("HeaderBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("BorderBrush"));
        return card;
    }

    private static Control DiffRow(string label, string value, bool changed)
    {
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0), FontSize = 12 };
        caption.Bind(TextBlock.ForegroundProperty, caption.GetResourceObservable("MutedForegroundBrush"));
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*,Auto") };
        grid.Children.Add(caption);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (changed)
        {
            text.FontWeight = FontWeight.SemiBold;
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("AccentTextBrush"));
            var marker = new TextBlock { Text = "不同", FontSize = 10, Margin = new Thickness(6, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            marker.Bind(TextBlock.ForegroundProperty, marker.GetResourceObservable("AccentTextBrush"));
            var badge = new Border
            {
                Padding = new Thickness(5, 1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(6, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = marker,
            };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("AccentSoftBrush"));
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }
        return grid;
    }

    private static Button MakeButton(string text, string style)
    {
        var button = new Button { Content = text, MinWidth = 88 };
        StyleControl(button, style);
        return button;
    }

    private static void StyleControl(Control control, string theme) =>
        control.Bind(ThemeProperty, control.GetResourceObservable(theme));
}
