using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CalDesk.App.Views;
using CalDesk.Core.Models;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(CalDesk.App.Tests.TestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace CalDesk.App.Tests;

/// <summary>Application for the headless tests: the production resources (App.axaml) and none of
/// the production start-up, so no test touches the real settings, database, tray or Win32.</summary>
public sealed class TestApp : App
{
    /// <summary>Production builder configuration with the headless platform in place of
    /// UsePlatformDetect(). Skia renders for real (UseHeadlessDrawing = false): text is measured
    /// with the system fonts, as in the app, and rendered frames can be captured for snapshots.</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = Program.BuildAvaloniaApp<TestApp>().UseSkia();

        if (OperatingSystem.IsLinux())
        {
            builder = builder.With(new FontManagerOptions { DefaultFamilyName = LinuxDefaultFamily() });
        }

        return builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    /// <summary>
    /// The development machine runs the headless tests on Linux. Without a named default family the
    /// font manager takes SystemFonts[0], which there is a Type 1 font Skia cannot read, and every
    /// text layout fails. Name the first installed CJK-capable candidate instead (Noto Sans CJK SC
    /// on this machine); the app's own families that are missing there, Microsoft YaHei UI included,
    /// fall back to it.
    /// </summary>
    private static string? LinuxDefaultFamily()
    {
        using var manager = SKFontManager.Default;
        foreach (var name in new[]
                 {
                     "Noto Sans CJK SC", "Noto Sans CJK TC", "Noto Sans CJK JP", "Noto Sans CJK KR",
                     "Noto Sans CJK", "Noto Sans SC", "Source Han Sans SC", "WenQuanYi Micro Hei",
                     "Droid Sans Fallback",
                 })
        {
            using var typeface = manager.MatchFamily(name);
            if (typeface is { UnitsPerEm: > 0 })
                return name;
        }

        return null;
    }

    protected override void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // Deliberately empty, see the class summary.
    }
}

/// <summary>Smoke tests of the shell itself: production AXAML with its compiled bindings in the real
/// week window, the theme resources as a shown control resolves them, and the embedded icon assets.</summary>
public sealed class HeadlessShellTests
{
    private static readonly string[] PaletteKeys =
    [
        "SurfaceBrush", "HeaderBrush", "ControlBgBrush", "ControlHoverBrush", "ControlPressedBrush", "WindowBorderBrush",
        "ForegroundBrush", "MutedForegroundBrush", "AccentTextBrush", "OnAccentBrush", "BorderBrush", "BorderHoverBrush",
        "AccentBrush", "AccentHoverBrush", "AccentPressedBrush", "AccentSoftBrush", "TodayBorderBrush", "SelectionBrush",
        "DangerBrush", "WarningBrush", "HoverOverlayBrush", "PressedOverlayBrush", "DayCardBrush", "WeekendOverlayBrush",
        "ScrollBarThumbBrush", "ScrollBarThumbHoverBrush", "ScrollBarTrackBrush", "SwatchRingBrush",
    ];

    private static readonly string[] FontSizeKeys =
        ["FontTiny", "FontMicro", "FontSmall", "FontBody", "FontBase", "FontHeader", "FontTitle", "FontMonthCell", "FontMonthDate"];

    /// <summary>Smoke test of the shell: the production week window, shown with real data, renders the
    /// text its templates bind (replaces the task-1 placeholder window test).</summary>
    [AvaloniaFact]
    public async Task WeekWindow_ShowsTextBoundInProductionXaml()
    {
        using var fixture = new CalendarViewFixture();
        var (week, _) = fixture.CreateViewModels();
        await week.NavigateTo(fixture.Monday);
        var window = new WeekWindow(week);
        window.Show();
        try
        {
            // The seven day headers are bound in the day template: each shows its own WeekDay.Header.
            var headers = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.Classes.Contains("dayheader"))
                .ToList();
            Assert.Equal(7, headers.Count);
            Assert.All(headers, text => Assert.Equal(Assert.IsType<WeekDay>(text.DataContext).Header, text.Text));

            // The title band is bound to the view model: week header and range label.
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
            Assert.Contains(week.WeekHeader, texts);
            Assert.Contains(week.WeekRangeLabel, texts);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Brushes and font sizes resolve the way real controls resolve them, a DynamicResource on a
    /// control inside a shown window, in both theme variants selected through
    /// RequestedThemeVariant. Every palette key of both variants and all nine font-size keys of the
    /// active tier are covered; the sampled values are the ones migrated from the WPF dictionaries.
    /// The live S/M/L switch is covered by CalendarWindowTests.
    /// </summary>
    [AvaloniaFact]
    public void DynamicResources_FollowTheRequestedThemeVariant()
    {
        var app = Assert.IsAssignableFrom<App>(Application.Current);
        var original = app.RequestedThemeVariant;

        // One probe per key, so each resolves through a DynamicResource exactly like a real control.
        var panel = new Panel();
        var probes = new Dictionary<string, Border>();
        var fontProbes = new Dictionary<string, TextBlock>();
        foreach (var key in PaletteKeys)
        {
            var probe = new Border();
            probe[!Border.BackgroundProperty] = new DynamicResourceExtension(key);
            probes[key] = probe;
            panel.Children.Add(probe);
        }

        foreach (var key in FontSizeKeys)
        {
            var probe = new TextBlock();
            probe[!TextBlock.FontSizeProperty] = new DynamicResourceExtension(key);
            fontProbes[key] = probe;
            panel.Children.Add(probe);
        }

        var window = new Window { Content = panel };
        window.Show();
        try
        {
            // Light: the surface is white, the foreground the dark slate of the light palette.
            var lightExpected = new Dictionary<string, Color>
            {
                ["SurfaceBrush"] = Color.Parse("#FFFFFFFF"),
                ["ForegroundBrush"] = Color.Parse("#FF1F2937"),
                ["AccentBrush"] = Color.Parse("#FF2563EB"),
                ["DayCardBrush"] = Color.Parse("#0D000000"),
            };
            var darkExpected = new Dictionary<string, Color>
            {
                ["SurfaceBrush"] = Color.Parse("#FF1C2129"),
                ["ForegroundBrush"] = Color.Parse("#FFE5E7EB"),
                ["AccentBrush"] = Color.Parse("#FF60A5FA"),
                ["DayCardBrush"] = Color.Parse("#12FFFFFF"),
            };

            foreach (var (variant, expected) in new[] { (ThemeVariant.Light, lightExpected), (ThemeVariant.Dark, darkExpected) })
            {
                app.RequestedThemeVariant = variant;
                Assert.Equal(variant, window.ActualThemeVariant);

                // Every palette key resolves to a brush, and the sampled ones carry the migrated values.
                foreach (var (key, probe) in probes)
                {
                    var brush = Assert.IsType<SolidColorBrush>(probe.Background);
                    if (expected.TryGetValue(key, out var color))
                        Assert.Equal(color, brush.Color);
                }

                // Every font-size key resolves (the current tier) to a positive size.
                foreach (var (key, probe) in fontProbes)
                    Assert.True(probe.FontSize > 0, key);
            }
        }
        finally
        {
            app.RequestedThemeVariant = original;
            window.Close();
        }
    }

    /// <summary>The icon assets the tray icon and the About window open through avares://.</summary>
    [AvaloniaFact]
    public void IconAssets_AreEmbeddedInCalDesk()
    {
        using var icon = AssetLoader.Open(new Uri("avares://CalDesk/Assets/app.ico"));
        using var logo = AssetLoader.Open(new Uri("avares://CalDesk/Assets/icon.png"));

        // ICONDIR (reserved 0, type 1 = icon) and the PNG signature.
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x00 }, ReadHead(icon, 4));
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, ReadHead(logo, 8));
    }

    private static byte[] ReadHead(Stream stream, int count)
    {
        var buffer = new byte[count];
        stream.ReadExactly(buffer);
        return buffer;
    }
}
