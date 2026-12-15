using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Controls;
using CalDesk.App.Converters;
using CalDesk.App.Models;
using CalDesk.App.ViewModels;
using CalDesk.App.Views;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

/// <summary>The control themes of AppControls.axaml on shown controls (design §3, §8): the button
/// family with its pointerover / pressed / disabled states and the keyboard focus ring, the input,
/// combo box, radio, date picker and group themes following light / dark and S / M / L, a live
/// tooltip and context menu in the calendar look, the keyed slim scrollbar, the week days panel's
/// layout, and the converters.</summary>
public sealed class AppControlsTests
{
    private static readonly Color LightControlBg = Color.Parse("#FFFFFFFF");
    private static readonly Color DarkControlBg = Color.Parse("#FF232A37");

    // ── buttons ───────────────────────────────────────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData("GhostButton", "HoverOverlayBrush", "PressedOverlayBrush")]
    [InlineData("RowButton", "HoverOverlayBrush", "PressedOverlayBrush")]
    [InlineData("AddButton", "HoverOverlayBrush", "PressedOverlayBrush")]
    [InlineData("ToggleSegment", "HoverOverlayBrush", "PressedOverlayBrush")]
    [InlineData("CardButton", "ControlHoverBrush", "ControlPressedBrush")]
    [InlineData("CardPrimaryButton", "AccentHoverBrush", "AccentPressedBrush")]
    [InlineData("CardGhostButton", "HoverOverlayBrush", "PressedOverlayBrush")]
    public void Buttons_DrawTheirPointerOverAndPressedStates(string themeKey, string hoverKey, string pressedKey)
    {
        var window = new Window();
        var button = new Button { Content = "今天", Theme = Theme(window, themeKey) };
        window.Content = new Panel { Children = { button } };
        window.Show();
        try
        {
            var hover = Resource(window, hoverKey);
            var pressed = Resource(window, pressedKey);

            var point = Center(window, button);
            window.MouseMove(point);
            Assert.True(button.IsPointerOver);
            Assert.Same(hover, button.Background);

            window.MouseDown(point, MouseButton.Left);
            Assert.Same(pressed, button.Background);

            window.MouseUp(point, MouseButton.Left);
            Assert.Same(hover, button.Background);

            window.MouseMove(new Point(1, 1));
            Assert.False(button.IsPointerOver);
            Assert.NotSame(hover, button.Background);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PrimaryAndNeutralButtons_KeepTheirPaletteAndDimWhenDisabled()
    {
        var window = new Window();
        var primary = new Button { Content = "保存", Theme = Theme(window, "CardPrimaryButton") };
        var neutral = new Button { Content = "取消", Theme = Theme(window, "CardButton"), IsEnabled = false };
        var ghost = new Button { Content = "×", Theme = Theme(window, "CardGhostButton"), IsEnabled = false };
        var plus = new Button { Content = "＋", Theme = Theme(window, "AddButton") };
        window.Content = new StackPanel { Children = { primary, neutral, ghost, plus } };
        window.Show();
        try
        {
            Assert.Same(Resource(window, "AccentBrush"), primary.Background);
            Assert.Same(Resource(window, "AccentBrush"), primary.BorderBrush);
            Assert.Same(Resource(window, "OnAccentBrush"), primary.Foreground);
            Assert.Equal(FontWeight.SemiBold, primary.FontWeight);

            Assert.Same(Resource(window, "ControlBgBrush"), neutral.Background);
            Assert.Same(Resource(window, "BorderBrush"), neutral.BorderBrush);
            Assert.Equal(new Thickness(1), neutral.BorderThickness);
            Assert.Equal(new Thickness(14, 5), neutral.Padding);
            Assert.Equal(new CornerRadius(5), neutral.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Border").CornerRadius);

            // Disabled card buttons dim to 55 %; both keep the card font size.
            Assert.Equal(0.55, neutral.Opacity);
            Assert.Equal(0.55, ghost.Opacity);
            Assert.Equal(12, neutral.FontSize);
            Assert.Equal(12, ghost.FontSize);

            // The per-day ＋: 24×24 with no padding, in the header font size.
            Assert.Equal(24, plus.Width);
            Assert.Equal(24, plus.Height);
            Assert.Equal(default(Thickness), plus.Padding);
            Assert.Equal(15, plus.FontSize);

            // The ghost family: transparent, borderless, 6,2 padding, hand cursor.
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(ghost.Background!).Color);
            Assert.Equal(default(Thickness), ghost.BorderThickness);
            Assert.Equal(new Thickness(6, 2), ghost.Padding);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ActiveSegment_StaysSolidOnHoverAndTheInactiveOneIsMuted()
    {
        var window = new Window();
        var active = new Button { Content = "周", Theme = Theme(window, "ToggleSegmentActive"), IsEnabled = false };
        var inactive = new Button { Content = "月", Theme = Theme(window, "ToggleSegment") };
        window.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { active, inactive } };
        window.Show();
        try
        {
            Assert.Same(Resource(window, "ControlBgBrush"), active.Background);
            Assert.Same(Resource(window, "ForegroundBrush"), active.Foreground);
            Assert.Equal(FontWeight.SemiBold, active.FontWeight);
            Assert.Equal(12, inactive.FontSize);
            Assert.Equal(32, inactive.MinWidth);
            Assert.Equal(new Thickness(10, 3), inactive.Padding);
            Assert.Same(Resource(window, "MutedForegroundBrush"), inactive.Foreground);

            var point = Center(window, active);
            window.MouseMove(point);
            Assert.Same(Resource(window, "ControlBgBrush"), active.Background);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CalendarButtons_ShowTheFocusRingForKeyboardFocusOnly()
    {
        var window = new Window();
        var button = new Button { Content = "今天", Theme = Theme(window, "GhostButton") };
        var other = new TextBox { Text = "other" };
        window.Content = new StackPanel { Children = { other, button } };
        window.Show();
        try
        {
            var ring = button.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_FocusRing");
            var surface = button.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Border");
            Assert.Equal(new CornerRadius(5), surface.CornerRadius);
            Assert.Same(Resource(window, "AccentBrush"), ring.BorderBrush);
            Assert.False(ring.IsVisible);

            // Focus reached by pointer: focused, but no ring.
            var point = Center(window, button);
            window.MouseDown(point, MouseButton.Left);
            Assert.True(button.IsFocused);
            Assert.False(ring.IsVisible);
            window.MouseUp(point, MouseButton.Left);

            // Focus reached by the Tab key: the 2px ring appears.
            other.Focus();
            Assert.False(button.IsFocused);
            button.Focus(NavigationMethod.Tab);
            Assert.True(button.IsFocused);
            Assert.True(ring.IsVisible);
            Assert.Equal(new Thickness(2), ring.BorderThickness);
        }
        finally
        {
            window.Close();
        }
    }

    // ── inputs ────────────────────────────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void CardInputs_FollowThemeAndFontSize()
    {
        var window = new Window();
        var text = new TextBox { Theme = Theme(window, "CardTextBox"), Text = "标题" };
        var password = new TextBox { Theme = Theme(window, "CardPasswordBox") };
        var combo = new ComboBox { Theme = Theme(window, "CardComboBox"), ItemsSource = new[] { "每天", "每周" }, SelectedIndex = 0 };
        var radio = new RadioButton { Theme = Theme(window, "CardRadioButton"), Content = "全天", IsChecked = true };
        var check = new CheckBox { Theme = Theme(window, "CardCheckBox"), Content = "只读" };
        var date = new CalendarDatePicker { Theme = Theme(window, "CardDatePicker"), SelectedDate = new DateTime(2026, 11, 29) };
        var group = new HeaderedContentControl { Theme = Theme(window, "CardGroupBox"), Header = "显示", Content = "内容" };
        window.Content = new StackPanel { Children = { text, password, combo, radio, check, date, group } };
        window.Show();
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            void AssertLook(ThemeVariant variant, double body)
            {
                foreach (var input in new TemplatedControl[] { text, password, combo, radio, check, date, group })
                {
                    Assert.Equal(body, input.FontSize);
                    Assert.Same(Resource(window, "ForegroundBrush", variant), input.Foreground);
                }

                foreach (var input in new TemplatedControl[] { text, password, combo, date })
                {
                    Assert.Same(Resource(window, "ControlBgBrush", variant), input.Background);
                    Assert.Same(Resource(window, "BorderBrush", variant), input.BorderBrush);
                    Assert.Equal(new Thickness(1), input.BorderThickness);
                }

                Assert.Same(Resource(window, "SelectionBrush", variant), text.SelectionBrush);
                Assert.Equal('●', password.PasswordChar);
                Assert.Same(Theme(window, "CardComboBoxItem"), combo.ItemContainerTheme);
            }

            AssertLook(ThemeVariant.Light, 12);

            // The combo box opens its Fluent drop-down (aliased to the palette) and realises an item.
            combo.IsDropDownOpen = true;
            var items = window.GetVisualDescendants().OfType<ComboBoxItem>().ToList();
            Assert.NotEmpty(items);
            Assert.All(items, item => Assert.Same(Resource(window, "ForegroundBrush", ThemeVariant.Light), item.Foreground));
            combo.IsDropDownOpen = false;

            app.ApplyTheme(AppThemeMode.Dark);
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
            AssertLook(ThemeVariant.Dark, 12);

            app.ApplyFontSize(FontSizeLevel.Large);
            AssertLook(ThemeVariant.Dark, 15);

            // The Fluent keys the stock templates read in their pointerover / focus / selected /
            // disabled states are the palette brushes themselves (same object).
            var dark = ThemeVariant.Dark;
            Assert.Same(Resource(window, "AccentBrush", dark), Resource(window, "TextControlBorderBrushFocused", dark));
            Assert.Same(Resource(window, "BorderHoverBrush", dark), Resource(window, "ComboBoxBorderBrushPointerOver", dark));
            Assert.Same(Resource(window, "AccentSoftBrush", dark), Resource(window, "ComboBoxItemBackgroundSelected", dark));
            Assert.Same(Resource(window, "AccentBrush", dark), Resource(window, "RadioButtonCheckGlyphFill", dark));
            Assert.Same(Resource(window, "MutedForegroundBrush", dark), Resource(window, "TextControlForegroundDisabled", dark));
            Assert.Same(Resource(window, "ControlBgBrush", dark), Resource(window, "CalendarViewBackground", dark));
            Assert.Equal(DarkControlBg, Assert.IsType<SolidColorBrush>(Resource(window, "ControlBgBrush", dark)).Color);
            Assert.Equal(LightControlBg, Assert.IsType<SolidColorBrush>(Resource(window, "ControlBgBrush", ThemeVariant.Light)).Color);
        }
        finally
        {
            app.RequestedThemeVariant = originalTheme;
            app.ApplyFontSize(FontSizeLevel.Small);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TimeBox_UsesTheCardTheme_AndIsFocusable()
    {
        var window = new Window();
        var box = new TimeBox { Theme = Theme(window, "CardTimeBox"), Value = new TimeOnly(9, 5) };
        window.Content = new StackPanel { Children = { box } };
        window.Show();
        try
        {
            Assert.Equal(new TimeOnly(9, 5), box.Value);
            Assert.Equal("09:05", box.Text);
            Assert.Equal(64, box.MinWidth);
            Assert.False(box.IsUndoEnabled);
            Assert.Equal(5, box.MaxLength);
            Assert.Same(Resource(window, "ControlBgBrush"), box.Background);
            Assert.Same(Resource(window, "ForegroundBrush"), box.Foreground);

            Assert.True(box.Focus());
            Dispatcher.UIThread.RunJobs();
            Assert.True(box.IsFocused);
            Assert.Equal(0, box.CaretIndex);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ToolTipAndContextMenu_WearTheCalendarLook()
    {
        var window = new Window();
        var target = new Button { Content = "事项" };
        var menu = new ContextMenu { Items = { new MenuItem { Header = "删除事项" } } };
        target.ContextMenu = menu;
        window.Content = new Panel { Children = { target } };
        window.Show();
        try
        {
            var variant = window.ActualThemeVariant;

            // The framework creates the ToolTip control for a ToolTip.Tip: it gets the default theme,
            // which AppControls replaces with the calendar look.
            ToolTip.SetTip(target, "需求评审\n10:00 - 11:30");
            ToolTip.SetShowDelay(target, 0);
            ToolTip.SetIsOpen(target, true);
            var toolTip = window.GetVisualDescendants().OfType<ToolTip>().Single();
            Assert.Same(Resource(window, "ControlBgBrush", variant), toolTip.Background);
            Assert.Same(Resource(window, "BorderBrush", variant), toolTip.BorderBrush);
            Assert.Same(Resource(window, "ForegroundBrush", variant), toolTip.Foreground);
            Assert.Equal(new Thickness(1), toolTip.BorderThickness);
            Assert.Equal(new Thickness(8, 5), toolTip.Padding);
            Assert.Equal(560, toolTip.MaxWidth);
            Assert.Equal(12, toolTip.FontSize);
            ToolTip.SetIsOpen(target, false);

            menu.Open(target);
            try
            {
                Assert.Same(Resource(window, "ControlBgBrush", variant), menu.Background);
                Assert.Same(Resource(window, "BorderBrush", variant), menu.BorderBrush);
                Assert.Equal(12, menu.FontSize);
                Assert.Equal("Microsoft YaHei UI", menu.FontFamily.Name);
                var item = Assert.Single(menu.Items.OfType<MenuItem>());
                Assert.Same(Resource(window, "ForegroundBrush", variant), item.Foreground);
            }
            finally
            {
                menu.Close();
            }
        }
        finally
        {
            window.Close();
        }
    }

    // ── scrollbar and panel ──────────────────────────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData(400.0, true)]
    [InlineData(1400.0, false)]
    public async Task SlimScrollBar_ShowsOnlyWhileTheWeekScrolls(double height, bool scrolls)
    {
        using var fixture = new CalendarViewFixture();
        var (vm, _) = fixture.CreateViewModels();
        await vm.NavigateTo(fixture.Monday);
        var window = new WeekWindow(vm) { Height = height };
        window.Show();
        try
        {
            var viewer = window.Find<ScrollViewer>("WeekScrollViewer")!;
            Assert.Same(Theme(window, "SlimScrollViewer"), viewer.Theme);
            Assert.False(viewer.AllowAutoHide);
            Assert.Equal(new Thickness(4, 0, 4, 0), viewer.Padding);

            var bar = viewer.GetVisualDescendants().OfType<ScrollBar>().Single(scrollBar => scrollBar.Orientation == Orientation.Vertical);
            Assert.Same(Theme(window, "SlimScrollBar"), bar.Theme);
            Assert.Equal(scrolls, bar.IsVisible);
            Assert.Equal(scrolls, bar.Maximum > 0);

            if (scrolls)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(8, bar.Bounds.Width);
                var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                Assert.Same(Resource(window, "ScrollBarThumbBrush"), thumb.Background);
                Assert.Equal(6, thumb.Bounds.Width);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WeekDaysPanel_SharesSurplusHeightAndKeepsAFiniteWidth()
    {
        // Natural heights only (MinHeight): the cards may grow into their share.
        var shortCard = new Border { MinHeight = 20, Width = 100 };
        var tallCard = new Border { MinHeight = 40, Width = 160 };
        var panel = new WeekDaysPanel { Children = { shortCard, tallCard } };
        // A host of a known size hands the panel the whole available size (the window's content
        // presenter would leave a bare panel at its desired size).
        var window = new Window { Width = 300, Height = 200, Content = new Border { Width = 300, Height = 200, Child = panel } };
        window.Show();
        try
        {
            // Natural 60, surplus 140 shared equally: 20 + 70 and 40 + 70.
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(90, shortCard.Bounds.Height);
            Assert.Equal(110, tallCard.Bounds.Height);
            Assert.Equal(90, tallCard.Bounds.Top);
            Assert.Equal(300, panel.Bounds.Width);
        }
        finally
        {
            window.Close();
        }

        // Dense content (taller than the panel) keeps its natural heights in order, no overlap.
        var first = new Border { MinHeight = 150 };
        var second = new Border { MinHeight = 150 };
        var dense = new WeekDaysPanel { Children = { first, second } };
        var small = new Window { Width = 300, Height = 200, Content = new Border { Width = 300, Height = 200, Child = dense } };
        small.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(150, first.Bounds.Height);
            Assert.Equal(150, second.Bounds.Height);
            Assert.Equal(150, second.Bounds.Top);
        }
        finally
        {
            small.Close();
        }

        // Unbounded available size: the widest card becomes the effective width, never infinity.
        var narrow = new Border { Width = 50 };
        var wide = new Border { Width = 90 };
        var unbounded = new WeekDaysPanel { Children = { narrow, wide } };
        unbounded.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal(90, unbounded.DesiredSize.Width);
        Assert.Equal(0, unbounded.DesiredSize.Height);
    }

    // ── converters ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ColorOrAccent_ReturnsCachedBrushesAndTransparentForMissingColours()
    {
        var converter = new ColorOrAccentConverter();
        var culture = CultureInfo.InvariantCulture;
        var blue = Assert.IsType<ImmutableSolidColorBrush>(converter.Convert("#2563EB", typeof(IBrush), null, culture));
        Assert.Equal(Color.Parse("#FF2563EB"), blue.Color);
        Assert.Same(blue, converter.Convert("#2563EB", typeof(IBrush), null, culture));
        Assert.Equal(Color.Parse("#8016A34A"),
            Assert.IsType<ImmutableSolidColorBrush>(converter.Convert("#8016A34A", typeof(IBrush), null, culture)).Color);

        foreach (var missing in new object?[] { null, "", "   ", "not-a-colour", 42 })
            Assert.Same(Brushes.Transparent, converter.Convert(missing, typeof(IBrush), null, culture));
    }

    [Fact]
    public void MultiValueConverters_CompareDatesAndColourCodesAndTreatUnsetAsFalse()
    {
        var culture = CultureInfo.InvariantCulture;
        var dates = new DateEqualsConverter();
        Assert.True((bool)dates.Convert([new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 29)], typeof(bool), null, culture)!);
        Assert.False((bool)dates.Convert([new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 28)], typeof(bool), null, culture)!);
        Assert.False((bool)dates.Convert([new DateOnly(2026, 11, 29), null], typeof(bool), null, culture)!);
        Assert.False((bool)dates.Convert([null, new DateOnly(2026, 11, 29)], typeof(bool), null, culture)!);
        Assert.False((bool)dates.Convert([new DateOnly(2026, 11, 29), AvaloniaProperty.UnsetValue], typeof(bool), null, culture)!);
        Assert.False((bool)dates.Convert([], typeof(bool), null, culture)!);

        var equals = new EqualsConverter();
        Assert.True((bool)equals.Convert(["#2563EB", "#2563eb"], typeof(bool), null, culture)!);
        Assert.False((bool)equals.Convert(["#2563EB", "#2563EC"], typeof(bool), null, culture)!);
        Assert.False((bool)equals.Convert([null, "#2563EB"], typeof(bool), null, culture)!);
        Assert.False((bool)equals.Convert(["#2563EB", AvaloniaProperty.UnsetValue], typeof(bool), null, culture)!);
        Assert.False((bool)equals.Convert(["only one"], typeof(bool), null, culture)!);
    }

    [Fact]
    public void EnumToBool_MatchesTheParameterAndNeverWritesADeselectionBack()
    {
        var converter = new EnumToBoolConverter();
        var culture = CultureInfo.InvariantCulture;
        Assert.True((bool)converter.Convert(RecurrencePick.Weekly, typeof(bool), RecurrencePick.Weekly, culture)!);
        Assert.False((bool)converter.Convert(RecurrencePick.Daily, typeof(bool), RecurrencePick.Weekly, culture)!);
        Assert.False((bool)converter.Convert(null, typeof(bool), RecurrencePick.Weekly, culture)!);

        Assert.Equal(RecurrencePick.Weekly, converter.ConvertBack(true, typeof(RecurrencePick), RecurrencePick.Weekly, culture));
        Assert.Same(BindingOperations.DoNothing, converter.ConvertBack(false, typeof(RecurrencePick), RecurrencePick.Weekly, culture));
    }

    [Fact]
    public void MinimumWidth_AndRepeatLabels_KeepTheirSemantics()
    {
        var culture = CultureInfo.InvariantCulture;
        var width = new MinimumWidthConverter();
        Assert.False((bool)width.Convert(499.5, typeof(bool), "500", culture)!);
        Assert.True((bool)width.Convert(500.0, typeof(bool), "500", culture)!);
        Assert.True((bool)width.Convert(520.0, typeof(bool), "500.5", culture)!);
        Assert.False((bool)width.Convert(520.0, typeof(bool), "wide", culture)!);
        Assert.False((bool)width.Convert(AvaloniaProperty.UnsetValue, typeof(bool), "500", culture)!);
        Assert.False((bool)width.Convert("520", typeof(bool), "500", culture)!);

        var labels = new RepeatOptionLabelConverter();
        Assert.Equal("不重复", labels.Convert(RecurrencePick.None, typeof(string), null, culture));
        Assert.Equal("每天", labels.Convert(RecurrencePick.Daily, typeof(string), null, culture));
        Assert.Equal("每周", labels.Convert(RecurrencePick.Weekly, typeof(string), null, culture));
        Assert.Equal("每月", labels.Convert(RecurrencePick.Monthly, typeof(string), null, culture));
        Assert.Equal("自定义（保留）", labels.Convert(RecurrencePick.Custom, typeof(string), null, culture));
        Assert.Equal(string.Empty, labels.Convert(null, typeof(string), null, culture));
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────

    private static ControlTheme Theme(Control scope, string key) =>
        Assert.IsType<ControlTheme>(scope.FindResource(key));

    /// <summary>A palette brush of the window's active theme (a lookup without a theme only sees the
    /// Default dictionary, design §8).</summary>
    private static object Resource(Window window, string key, ThemeVariant? variant = null)
    {
        var theme = variant ?? window.ActualThemeVariant;
        Assert.True(window.TryFindResource(key, theme, out var value), key);
        return value!;
    }

    private static Point Center(TopLevel window, Control control)
    {
        Dispatcher.UIThread.RunJobs();
        return control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("control is not attached to the window");
    }
}
