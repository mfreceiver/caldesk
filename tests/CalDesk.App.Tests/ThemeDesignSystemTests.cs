using System.Collections;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CalDesk.App.Services;
using CalDesk.App.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace CalDesk.App.Tests;

/// <summary>Design-system contracts: palette parity, WCAG AA contrast, opaque surfaces, font scale
/// monotonicity, workspace colour/ink invariants and the reusable theme primitives.</summary>
public sealed class ThemeDesignSystemTests
{
    private static readonly string[] OpaqueSurfaceKeys =
    [
        "SurfaceBrush", "HeaderBrush", "ControlBgBrush", "SubtleSurfaceBrush", "SurfaceElevatedBrush",
        "ControlHoverBrush", "ControlPressedBrush", "WindowBorderBrush", "BorderBrush", "BorderHoverBrush",
        "AccentSoftBrush", "InfoSoftBrush", "DangerSoftBrush", "WarningSoftBrush", "SuccessSoftBrush",
        "BadgeBgBrush", "OutsideMonthBrush",
    ];

    private static readonly string[] LegacyPaletteKeys =
    [
        "SurfaceBrush", "HeaderBrush", "ControlBgBrush", "ControlHoverBrush", "ControlPressedBrush", "WindowBorderBrush",
        "ForegroundBrush", "MutedForegroundBrush", "AccentTextBrush", "OnAccentBrush", "BorderBrush", "BorderHoverBrush",
        "AccentBrush", "AccentHoverBrush", "AccentPressedBrush", "AccentSoftBrush", "TodayBorderBrush", "SelectionBrush",
        "DangerBrush", "WarningBrush", "HoverOverlayBrush", "PressedOverlayBrush", "DayCardBrush", "WeekendOverlayBrush",
        "ScrollBarThumbBrush", "ScrollBarThumbHoverBrush", "ScrollBarTrackBrush", "SwatchRingBrush",
    ];

    private static readonly string[] FontSizeKeys =
    [
        "FontTiny", "FontMicro", "FontSmall", "FontBody", "FontBase", "FontHeader", "FontTitle", "FontMonthCell", "FontMonthDate",
    ];

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Palette_KeySetsMatch_AndLegacyKeysRemain(string themeName)
    {
        var light = ReadDictionary("Palette.Light.axaml");
        var dark = ReadDictionary("Palette.Dark.axaml");
        Assert.Equal(light.Keys.Order(StringComparer.Ordinal), dark.Keys.Order(StringComparer.Ordinal));

        var current = themeName == "Light" ? light : dark;
        foreach (var key in LegacyPaletteKeys)
            Assert.True(current.ContainsKey(key), $"Palette.{themeName} is missing legacy key {key}");
        foreach (var key in new[]
                 {
                     "SubtleSurfaceBrush", "SurfaceElevatedBrush", "InfoSoftBrush", "DangerSoftBrush", "WarningSoftBrush",
                     "SuccessBrush", "SuccessSoftBrush", "FocusRingBrush", "BadgeBgBrush", "BadgeForegroundBrush", "OutsideMonthBrush",
                 })
            Assert.True(current.ContainsKey(key), $"Palette.{themeName} is missing design-system key {key}");
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Palette_SurfacesStayOpaque(string themeName)
    {
        var palette = ReadDictionary($"Palette.{themeName}.axaml");
        foreach (var key in OpaqueSurfaceKeys)
        {
            var color = BrushColor(palette, key);
            Assert.True(color.A == 255, $"{themeName}.{key} must stay #FF opaque (got {color})");
        }

        // R7 core window surfaces in particular.
        foreach (var key in new[] { "SurfaceBrush", "HeaderBrush", "ControlBgBrush" })
            Assert.Equal(255, BrushColor(palette, key).A);
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void Palette_TextAndSemanticBrushesMeetWcagAA(string themeName)
    {
        var palette = ReadDictionary($"Palette.{themeName}.axaml");
        var surface = BrushColor(palette, "SurfaceBrush");
        foreach (var key in new[]
                 {
                     "ForegroundBrush", "MutedForegroundBrush", "AccentTextBrush", "DangerBrush", "WarningBrush", "SuccessBrush",
                 })
            AssertContrast(palette, key, surface, 4.5, $"{themeName}.{key} on Surface");

        foreach (var key in new[] { "SubtleSurfaceBrush", "SurfaceElevatedBrush", "ControlBgBrush", "ControlHoverBrush", "ControlPressedBrush" })
        {
            var bg = BrushColor(palette, key);
            AssertContrast(palette, "ForegroundBrush", bg, 4.5, $"{themeName}.Foreground on {key}");
            AssertContrast(palette, "MutedForegroundBrush", bg, 4.5, $"{themeName}.Muted on {key}");
        }

        var onAccent = BrushColor(palette, "OnAccentBrush");
        foreach (var key in new[] { "AccentBrush", "AccentHoverBrush", "AccentPressedBrush" })
            AssertContrast(palette, "OnAccentBrush", BrushColor(palette, key), 4.5, $"{themeName}.OnAccent on {key}");
        Assert.Equal(255, onAccent.A);

        foreach (var (fg, soft) in new[]
                 {
                     ("DangerBrush", "DangerSoftBrush"), ("WarningBrush", "WarningSoftBrush"), ("SuccessBrush", "SuccessSoftBrush"),
                     ("AccentTextBrush", "AccentSoftBrush"), ("AccentTextBrush", "InfoSoftBrush"),
                     ("BadgeForegroundBrush", "BadgeBgBrush"),
                 })
            AssertContrast(palette, fg, BrushColor(palette, soft), 4.5, $"{themeName}.{fg} on {soft}");
    }

    [AvaloniaFact]
    public void FontSizeTiers_HaveMatchingKeys_AndIncreaseMonotonically()
    {
        var small = ReadDictionary("FontSizes.S.axaml");
        var medium = ReadDictionary("FontSizes.M.axaml");
        var large = ReadDictionary("FontSizes.L.axaml");
        Assert.Equal(small.Keys.Order(StringComparer.Ordinal), medium.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(small.Keys.Order(StringComparer.Ordinal), large.Keys.Order(StringComparer.Ordinal));
        foreach (var key in FontSizeKeys)
        {
            Assert.True(small.ContainsKey(key), $"S missing {key}");
            var s = Number(small, key);
            var m = Number(medium, key);
            var l = Number(large, key);
            Assert.True(s > 0, $"{key} must be positive");
            Assert.True(s <= m, $"{key}: S ({s}) must be <= M ({m})");
            Assert.True(m <= l, $"{key}: M ({m}) must be <= L ({l})");
        }

        // Headline scale rows must strictly grow across tiers.
        foreach (var key in new[] { "FontBody", "FontHeader", "FontTitle", "FontMonthCell", "FontMonthDate" })
        {
            var s = Number(small, key);
            var m = Number(medium, key);
            var l = Number(large, key);
            Assert.True(s < m && m < l, $"{key} must strictly increase: {s} < {m} < {l}");
        }
    }

    [AvaloniaFact]
    public void WorkspaceColor_InkPicksHigherContrast_EvenAtExtremes()
    {
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FFFFFFFF")));
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FFFFFF00")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF000000")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF000080")));

        // Perceptual (APCA) contrast picks white on mid-tone saturated colours where WCAG 2.x
        // famously mis-picks black (including #33A02C green from the user report).
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF33A02C")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FFBC80BD")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF808080")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FFFF0000")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF16A34A")));
        Assert.Same(Brushes.White, WorkspaceColor.Ink(Color.Parse("#FF4CAF50")));
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FFFF7F00")));
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FFFDB462")));
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FFB3DE69")));
        Assert.Same(Brushes.Black, WorkspaceColor.Ink(Color.Parse("#FF8DD3C7")));

        var samples = CalDesk.Core.Services.CalendarPalette.Presets.Concat(new[]
        {
            "#000000", "#FFFFFF", "#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#00FFFF",
            "#FF00FF", "#777777", "#808080", "#2563EB", "#1565C0", "#2E7D32", "#6A1B9A",
        });
        foreach (var hex in samples)
        {
            var color = Color.Parse(hex);
            var ink = WorkspaceColor.Ink(color) is ISolidColorBrush b ? b.Color : Brushes.Black.Color;
            var lc = Math.Abs(WorkspaceColor.ApcaContrast(ink, color));
            var other = ink == Colors.Black ? Colors.White : Colors.Black;
            var otherLc = Math.Abs(WorkspaceColor.ApcaContrast(other, color));
            Assert.True(lc >= otherLc, $"{hex}: chosen ink |Lc| {lc:F1} < alternative {otherLc:F1}");
            Assert.True(lc >= 54.0, $"{hex}: chosen ink APCA |Lc| {lc:F1} below floor");
        }

        Assert.True(WorkspaceColor.ApcaContrast(Colors.Black, Colors.White) > 100);
        Assert.True(WorkspaceColor.ApcaContrast(Colors.White, Colors.Black) < -100);
        Assert.Equal(0, WorkspaceColor.ApcaContrast(Colors.White, Colors.White));
        Assert.Equal(21, WorkspaceColor.ContrastRatio(Colors.White, Colors.Black), 3);
        Assert.Equal(1, WorkspaceColor.ContrastRatio(Colors.White, Colors.White), 3);
    }

    [AvaloniaFact]
    public void WorkspaceColor_CachesBrushes_AndKeepsFillsOpaque()
    {
        var calendar = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var first = WorkspaceColor.Fill("#11223380", calendar);
        var second = WorkspaceColor.Fill("#11223380", calendar);
        Assert.Same(first, second);
        Assert.Equal(Color.FromRgb(0x11, 0x22, 0x33), first.Color);
        Assert.Equal(255, first.Color.A);

        var fallback1 = WorkspaceColor.Fill(null, calendar);
        var fallback2 = WorkspaceColor.Fill("not-a-color", calendar);
        Assert.Same(fallback1, fallback2);
        Assert.Equal(255, fallback1.Color.A);

        var surface = Color.Parse("#FFFFFFFF");
        var red = Color.Parse("#FFFF0000");
        var t1 = WorkspaceColor.SoftFill(red, surface, 0.5);
        var t2 = WorkspaceColor.SoftFill(red, surface, 0.5);
        Assert.Same(t1, t2);
        Assert.Equal(Color.FromRgb(255, 128, 128), t1.Color);
        Assert.Equal(255, t1.Color.A);

        Assert.Same(
            WorkspaceColor.SoftFill(red, surface, -1),
            WorkspaceColor.SoftFill(red, surface, 0));
        Assert.Equal(surface, WorkspaceColor.SoftFill(red, surface, 0).Color);
        Assert.Equal(red, WorkspaceColor.SoftFill(red, surface, 2).Color);

        var tinted = WorkspaceColor.SoftFill(red, Color.Parse("#FF1C2129"), 0.16);
        Assert.Equal(255, tinted.Color.A);
        Assert.NotEqual(surface, tinted.Color);
    }

    [AvaloniaFact]
    public void WorkspaceIcons_AllGeometriesParse_AndSetAppliesUnifiedStyle()
    {
        var geometries = new[]
        {
            WorkspaceIcons.Sync, WorkspaceIcons.Minimize, WorkspaceIcons.Expand, WorkspaceIcons.Collapse,
            WorkspaceIcons.Add, WorkspaceIcons.Previous, WorkspaceIcons.Next, WorkspaceIcons.Calendar,
            WorkspaceIcons.Todo, WorkspaceIcons.List, WorkspaceIcons.Search, WorkspaceIcons.Filter,
            WorkspaceIcons.Collections, WorkspaceIcons.Refresh, WorkspaceIcons.Edit, WorkspaceIcons.Delete,
            WorkspaceIcons.Move, WorkspaceIcons.Convert, WorkspaceIcons.Check, WorkspaceIcons.ChevronDown,
            WorkspaceIcons.ChevronUp, WorkspaceIcons.ChevronRight,
        };
        foreach (var geometry in geometries)
            Assert.True(Geometry.Parse(geometry).Bounds.Width > 0, "icon geometry should be non-empty");

        var button = new Button { Foreground = Brushes.CadetBlue };
        WorkspaceIcons.Set(button, WorkspaceIcons.Search, "搜索");
        Assert.Equal(WorkspaceIcons.ButtonSize, button.Width);
        Assert.Equal(WorkspaceIcons.ButtonSize, button.Height);
        Assert.Equal(0, button.Padding.Left);
        Assert.Equal("搜索", AutomationProperties.GetName(button));
        var path = Assert.IsType<Path>(button.Content);
        Assert.Equal(WorkspaceIcons.IconSize, path.Width);
        Assert.Equal(WorkspaceIcons.IconSize, path.Height);
        Assert.Equal(WorkspaceIcons.StrokeThickness, path.StrokeThickness);
        Assert.Equal(PenLineCap.Round, path.StrokeLineCap);
        Assert.Equal(PenLineJoin.Round, path.StrokeJoin);
    }

    [AvaloniaFact]
    public void AppControls_LoadInHeadlessWindow_WithReusableDesignPrimitives()
    {
        var include = new StyleInclude(new Uri("avares://CalDesk/")) { Source = new Uri("avares://CalDesk/Themes/AppControls.axaml") };
        Assert.NotNull(include.Loaded);

        var window = new Window { Width = 420, Height = 620 };
        ControlTheme Theme(string key) => Assert.IsType<ControlTheme>(window.FindResource(key));

        var cardButton = new Button { Content = "按钮", Theme = Theme("CardButton") };
        var iconButton = new Button { Theme = Theme("IconButton") };
        var badge = new Border { Theme = Theme("PillBadge"), Classes = { "success" }, Child = new TextBlock { Text = "已完成" } };
        var accentBadge = new Border { Theme = Theme("PillBadge"), Classes = { "accent" }, Child = new TextBlock { Text = "本地" } };
        var card = new Border { Theme = Theme("SurfaceCard"), Child = new TextBlock { Text = "卡片" } };
        var elevated = new Border { Theme = Theme("SurfaceCard"), Classes = { "elevated" }, Child = new TextBlock { Text = "浮起" } };
        var divider = new Border { Theme = Theme("SectionDivider"), Height = 1 };
        var toolbarDivider = new Border { Theme = Theme("ToolbarDivider"), Width = 1 };
        var expander = new Expander { Theme = Theme("CardExpander"), Header = "详情", Content = new TextBlock { Text = "内容" }, IsExpanded = true };
        var title = new TextBlock { Theme = Theme("SectionTitle"), Text = "分组" };
        var caption = new TextBlock { Theme = Theme("CaptionText"), Text = "说明" };
        var textBox = new TextBox { Theme = Theme("CardTextBox"), Text = "文本" };
        var comboBox = new ComboBox { Theme = Theme("CardComboBox"), ItemsSource = new[] { "每周" }, SelectedIndex = 0 };
        var radioButton = new RadioButton { Theme = Theme("CardRadioButton"), Content = "单选", IsChecked = true };
        var checkBox = new CheckBox { Theme = Theme("CardCheckBox"), Content = "复选", IsChecked = true };

        window.Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    cardButton, iconButton, badge, accentBadge, card, elevated, divider, toolbarDivider, expander, title, caption,
                    textBox, comboBox, radioButton, checkBox,
                },
            },
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // Micro-interactions are attached by the themes after they are applied.
            Assert.NotEmpty(cardButton.Transitions!);
            Border TemplatedBorder(Control control, string name)
            {
                var border = control.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == name);
                Assert.NotNull(border);
                Assert.NotEmpty(border.Transitions!);
                return border;
            }

            TemplatedBorder(textBox, "PART_BorderElement");
            TemplatedBorder(comboBox, "Background");
            TemplatedBorder(radioButton, "RootBorder");
            TemplatedBorder(checkBox, "NormalRectangle");
            Assert.IsType<Expander>(expander);

            // Reusable primitives resolve to their expected concrete control types.
            Assert.Equal(typeof(Border), Theme("PillBadge").TargetType);
            Assert.Equal(typeof(Button), Theme("IconButton").TargetType);
            Assert.Equal(typeof(Border), Theme("SurfaceCard").TargetType);
            Assert.Equal(typeof(Border), Theme("SectionDivider").TargetType);
            Assert.Equal(typeof(Border), Theme("ToolbarDivider").TargetType);
            Assert.Equal(typeof(Expander), Theme("CardExpander").TargetType);
            Assert.Equal(typeof(TextBlock), Theme("SectionTitle").TargetType);
            Assert.Equal(typeof(TextBlock), Theme("CaptionText").TargetType);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CardPrimaryButton_DisabledUsesLegibleNeutralPalette()
    {
        var window = new Window();
        var button = new Button { Content = "保存", Theme = Theme(window, "CardPrimaryButton"), IsEnabled = false };
        window.Content = button;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, button.Opacity);
            Assert.Same(Resource(window, "SubtleSurfaceBrush"), button.Background);
            Assert.Same(Resource(window, "BorderBrush"), button.BorderBrush);
            Assert.Same(Resource(window, "MutedForegroundBrush"), button.Foreground);
            var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(button.Foreground).Color;
            var background = Assert.IsAssignableFrom<ISolidColorBrush>(button.Background).Color;
            Assert.True(WorkspaceColor.ContrastRatio(foreground, background) >= 4.5,
                $"disabled primary text contrast {WorkspaceColor.ContrastRatio(foreground, background):F2}:1 is below AA");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ChipButtonAndFilterChip_ResolveWithCapsuleChromeAndAccentCheckedState()
    {
        var window = new Window();
        ControlTheme Theme(string key) => Assert.IsType<ControlTheme>(window.FindResource(key));
        var chip = new Button { Content = "本周", Theme = Theme("ChipButton") };
        var filter = new ToggleButton { Content = "工作", Theme = Theme("FilterChip"), IsChecked = true };
        window.Content = new StackPanel { Children = { chip, filter } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new CornerRadius(999), chip.CornerRadius);
            Assert.NotEmpty(chip.Transitions!);
            Assert.Equal(new CornerRadius(999), filter.CornerRadius);
            Assert.NotEmpty(filter.Transitions!);
            Assert.Same(Resource(window, "AccentSoftBrush"), filter.Background);
            Assert.Same(Resource(window, "AccentBrush"), filter.BorderBrush);
            Assert.Same(Resource(window, "AccentTextBrush"), filter.Foreground);
            Assert.Equal(FontWeight.SemiBold, filter.FontWeight);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExpanderChevron_PointsRightWhenCollapsed_AndHasSmoothRotation()
    {
        var window = new Window();
        ControlTheme Theme(string key) => Assert.IsType<ControlTheme>(window.FindResource(key));
        var expander = new Expander
        {
            Theme = Theme("CardExpander"),
            Header = "详情",
            Content = new TextBlock { Text = "内容" },
            IsExpanded = false,
        };
        var defaultExpander = new Expander
        {
            Header = "默认分组",
            Content = new TextBlock { Text = "内容" },
            IsExpanded = false,
        };
        window.Content = new StackPanel { Children = { expander, defaultExpander } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var control in new[] { expander, defaultExpander })
            {
                var header = control.GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Name == "ExpanderHeader");
                Assert.Same(Theme("ExpanderHeaderToggle"), header.Theme);
                var chevron = header.GetVisualDescendants().OfType<Path>().Single(p => p.Name == "ExpandCollapseChevron");
                var bounds = chevron.Data!.Bounds;
                // A right-pointing chevron is taller than wide; ">" points towards the content.
                Assert.True(bounds.Height > bounds.Width, $"chevron should point right when collapsed (bounds {bounds})");
                Assert.NotEmpty(chevron.Transitions!);
            }

            var cardHeader = expander.GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Name == "ExpanderHeader");
            Assert.Same(Resource(window, "SubtleSurfaceBrush"), cardHeader.Background);
            Assert.Same(Resource(window, "BorderBrush"), expander.BorderBrush);
            Assert.Equal(new CornerRadius(8), expander.CornerRadius);

            expander.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            var cardChevron = cardHeader.GetVisualDescendants().OfType<Path>().Single(p => p.Name == "ExpandCollapseChevron");
            Assert.NotEqual("rotate(0deg)", cardChevron.RenderTransform?.ToString());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AboutWindow_LongVersionStaysInsideWindow_AndKeepsFullVersionInTooltip()
    {
        var fullVersion = typeof(AboutWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        var window = new AboutWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var version = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Name == "VersionText");
            Assert.Equal(TextTrimming.CharacterEllipsis, version.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, version.TextWrapping);
            Assert.Equal("版本 " + fullVersion.Split('+', 2)[0], version.Text);
            var tip = Assert.IsType<string>(ToolTip.GetTip(version));
            Assert.Contains(fullVersion, tip);
            var rightInWindow = version.TranslatePoint(new Point(version.Bounds.Width, 0), window)?.X;
            Assert.NotNull(rightInWindow);
            Assert.True(rightInWindow <= window.ClientSize.Width,
                $"version text overflows the window ({rightInWindow} > {window.ClientSize.Width})");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SyncStatusWindow_EmptyStateIsFriendlyAndCompact()
    {
        using var fixture = new CalendarViewFixture();
        var runner = fixture.Harness.Runner;
        var window = new SyncStatusWindow { DataContext = runner };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var empty = Assert.Single(window.GetVisualDescendants().OfType<Border>(), b => b.Name == "EmptyStateCard");
            Assert.True(empty.IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "当前没有冲突或失败的上传");
            Assert.Equal(SizeToContent.Height, window.SizeToContent);
            Assert.True(window.Bounds.Height < 400, $"empty sync window should be compact (was {window.Bounds.Height})");

            runner.Severity = SyncSeverity.Error;
            Dispatcher.UIThread.RunJobs();
            Assert.False(empty.IsVisible);

            runner.Severity = SyncSeverity.Idle;
            Dispatcher.UIThread.RunJobs();
            Assert.True(empty.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    private static ControlTheme Theme(Control scope, string key) =>
        Assert.IsType<ControlTheme>(scope.FindResource(key));

    private static object Resource(Window window, string key)
    {
        Assert.True(window.TryFindResource(key, window.ActualThemeVariant, out var value), key);
        return value!;
    }

    private static PaletteDocument ReadDictionary(string fileName)
    {
        var include = new ResourceInclude(new Uri("avares://CalDesk/"))
        {
            Source = new Uri($"avares://CalDesk/Themes/{fileName}"),
        };
        var dictionary = Assert.IsAssignableFrom<ResourceDictionary>(include.Loaded);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in (IEnumerable)dictionary)
        {
            var type = item.GetType();
            if (type.GetProperty("Key")?.GetValue(item) is string key)
                keys.Add(key);
        }

        Assert.NotEmpty(keys);
        return new PaletteDocument(dictionary, keys);
    }

    private static Color BrushColor(PaletteDocument palette, string key)
    {
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(palette.Get(key));
        return brush.Color;
    }

    private static double Number(PaletteDocument dict, string key)
        => Convert.ToDouble(dict.Get(key), CultureInfo.InvariantCulture);

    private static void AssertContrast(PaletteDocument palette, string foregroundKey, Color background, double minimum, string label)
    {
        var foreground = BrushColor(palette, foregroundKey);
        var ratio = WorkspaceColor.ContrastRatio(foreground, background);
        Assert.True(ratio >= minimum, $"{label}: contrast {ratio:F2}:1 is below {minimum}:1 ({foreground} on {background})");
    }

    private sealed class PaletteDocument(ResourceDictionary dictionary, HashSet<string> keys)
    {
        public HashSet<string> Keys => keys;

        public bool ContainsKey(string key) => keys.Contains(key);

        public object Get(string key)
        {
            Assert.True(keys.Contains(key), $"missing resource key {key}");
            Assert.True(dictionary.TryGetResource(key, theme: null, out var value), $"could not resolve resource {key}");
            Assert.NotNull(value);
            return value;
        }
    }
}
