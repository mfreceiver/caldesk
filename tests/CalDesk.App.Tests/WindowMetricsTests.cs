using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

/// <summary>
/// The headless window platform (Avalonia's internal <c>HeadlessWindowImpl</c>) reached through
/// reflection, for the tests of the window clamp: its client area, which a test sets the way a
/// DPI change does (the platform knows at once; the window's own <c>ClientSize</c> follows with
/// the next layout), and the frame size the window caches at its last resize (<c>TopLevel.FrameSize</c>
/// has a protected setter, and the headless platform reports no frame of its own).
/// </summary>
internal static class HeadlessPlatform
{
    private static System.Reflection.PropertyInfo ClientSizeProperty(Window window) =>
        window.PlatformImpl!.GetType().GetProperty("ClientSize")
            ?? throw new InvalidOperationException("the headless platform has no ClientSize");

    /// <summary>The client area (DIP) the platform reports for the window right now.</summary>
    public static Size ClientSize(Window window) =>
        Assert.IsType<Size>(ClientSizeProperty(window).GetValue(window.PlatformImpl));

    /// <summary>Sets the platform's client area without a resize notification: the window's own
    /// copy (<see cref="TopLevel.ClientSize"/>) stays behind, as it does until the layout of a
    /// resize runs.</summary>
    public static void SetClientSize(Window window, Size clientSize) =>
        ClientSizeProperty(window).SetValue(window.PlatformImpl, clientSize);

    /// <summary>Delivers a platform resize before Avalonia has arranged the new bounds.</summary>
    public static void ReportResize(Window window, Size clientSize, WindowResizeReason reason)
    {
        SetClientSize(window, clientSize);
        var callback = window.PlatformImpl!.GetType().GetProperty("Resized")!.GetValue(window.PlatformImpl);
        Assert.IsType<Action<Size, WindowResizeReason>>(callback)(clientSize, reason);
    }

    /// <summary>Writes the frame size as the window caches it at a resize: a stand-in for the
    /// value its last resize left behind.</summary>
    public static void SetCachedFrameSize(Window window, Size? frameSize) =>
        typeof(TopLevel).GetProperty("FrameSize")!.GetSetMethod(nonPublic: true)!.Invoke(window, [frameSize]);
}

/// <summary>
/// The one reading of a window's sizes (<see cref="WindowMetrics.Snapshot"/>) on the headless
/// platform: the client area and the scaling are the platform's as they are now, ahead of the
/// window's own copies where the platform has moved on; the frame size is the platform's, where
/// it reports one, else the client area — never the value the window cached at its last resize;
/// and the reader a test may inject stands in for the frame alone.
/// </summary>
public sealed class WindowMetricsTests
{
    [AvaloniaFact]
    public void Snapshot_ReadsTheClientAreaAndTheScalingFromThePlatform_AndNeverTheCachedFrameSize()
    {
        var window = new Window { Width = 300, Height = 200 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var platform = window.PlatformImpl!;
            Assert.Equal(new Size(300, 200), window.ClientSize);
            Assert.Null(window.FrameSize);

            // The platform has moved on (a DPI change: 300 × 200 DIP at 150 % keep their pixels as
            // 200 × 133 DIP, as WM_DPICHANGED's suggested rectangle does), the window's own copies
            // have not yet; and the frame size is one a resize left cached, say.
            HeadlessPlatform.SetClientSize(window, new Size(200, 133));
            platform.GetType().GetProperty("RenderScaling")!.GetSetMethod(nonPublic: true)!.Invoke(platform, [1.5]);
            HeadlessPlatform.SetCachedFrameSize(window, new Size(316, 209));
            Assert.Equal(new Size(300, 200), window.ClientSize);
            Assert.Equal(1.0, window.RenderScaling);
            Assert.Equal(new Size(316, 209), window.FrameSize);

            // The platform's client area and scaling; no frame reported (headless), so the frame
            // is that client area, with nothing added.
            var snapshot = WindowMetrics.Snapshot(window);
            Assert.Equal(new Size(200, 133), snapshot.ClientSize);
            Assert.Equal(new Size(200, 133), snapshot.FrameSize);
            Assert.Equal(1.5, snapshot.Scaling);
            Assert.Equal(default(Size), snapshot.FrameExtra);
            Assert.Equal(new PixelRect(10, 20, 300, 200), snapshot.FrameRect(new PixelPoint(10, 20)));

            // The injected reader covers the frame alone: the border difference comes from it and
            // the platform's client area, in the platform's scaling.
            var withFrame = WindowMetrics.Snapshot(window, _ => new Size(224, 146));
            Assert.Equal(new Size(200, 133), withFrame.ClientSize);
            Assert.Equal(new Size(224, 146), withFrame.FrameSize);
            Assert.Equal(new Size(24, 13), withFrame.FrameExtra);
            Assert.Equal(1.5, withFrame.Scaling);
            Assert.Equal(new PixelRect(10, 20, 336, 219), withFrame.FrameRect(new PixelPoint(10, 20)));

            // A reader with no answer (a platform yet to report a frame) falls through to the
            // platform's client area, not to the cached value.
            Assert.Equal(snapshot, WindowMetrics.Snapshot(window, _ => null));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Snapshot_OnTheHeadlessPlatform_IsTheClientAreaAtItsScaling()
    {
        var window = new Window { Width = 300, Height = 200 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            // The platform's client area is the window's own once the resize has run; the scaling
            // is one on the headless platform; no frame is reported.
            var snapshot = WindowMetrics.Snapshot(window);
            Assert.Equal(window.ClientSize, snapshot.ClientSize);
            Assert.Equal(window.ClientSize, snapshot.FrameSize);
            Assert.Equal(1.0, snapshot.Scaling);
            Assert.Equal(default(Size), snapshot.FrameExtra);
        }
        finally
        {
            window.Close();
        }
    }
}

