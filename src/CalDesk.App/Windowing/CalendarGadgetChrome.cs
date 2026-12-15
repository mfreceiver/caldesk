using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace CalDesk.App.Windowing;

/// <summary>Shared chrome configuration, even-padding, drag-area and resize-grip handlers for
/// the week and month gadget windows.</summary>
internal static class CalendarGadgetChrome
{
    /// <summary>Configures a borderless, resizable, opaque desktop gadget window (design FR-601).</summary>
    public static void Configure(Window window)
    {
        window.WindowDecorations = WindowDecorations.BorderOnly;
        window.ExtendClientAreaToDecorationsHint = true;
        window.ExtendClientAreaTitleBarHeightHint = 0;
        window.CanResize = true;
        window.ShowInTaskbar = false;
        window.TransparencyLevelHint = [WindowTransparencyLevel.None];
    }

    /// <summary>Applies base padding minus native frame insets and stretches the top title strip
    /// across the side padding, then flushes layout so drag bounds are immediately current.</summary>
    public static void ApplyEvenPadding(
        Window window,
        Thickness basePadding,
        ref Thickness? lastValidFrameInsets,
        Border rootBorder,
        Control titleStrip)
    {
        var insets = WindowFrameInsets.Measure(window, ref lastValidFrameInsets);
        var padding = WindowFrameInsets.PaddingFor(basePadding, insets);
        rootBorder.Padding = new Thickness(padding.Left, 0, padding.Right, padding.Bottom);
        titleStrip.Height = padding.Top;
        titleStrip.Margin = new Thickness(-padding.Left, 0, -padding.Right, 0);
        window.UpdateLayout();
    }

    /// <summary>Starts a native move drag when pressing free space inside a drag area and unlocked.</summary>
    public static void HandleHeaderPressed(
        object? sender,
        PointerPressedEventArgs e,
        bool isPositionLocked,
        Action<PointerPressedEventArgs> moveDragRequested)
    {
        if (isPositionLocked || e.Handled || WindowDrag.LandedOnAButton(e, sender as Visual))
            return;

        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
        {
            moveDragRequested(e);
            e.Handled = true;
        }
    }

    /// <summary>Shows or clears the locked-position tooltip on the gadget drag bands (FR-603).</summary>
    public static void UpdateLockHint(bool isLocked, Control titleStrip, Control headerBand)
    {
        var hint = isLocked ? WindowDrag.LockedHint : null;
        ToolTip.SetTip(titleStrip, hint);
        ToolTip.SetTip(headerBand, hint);
    }

    /// <summary>Starts a South-East native resize drag from the corner grip.</summary>
    public static void HandleResizeGrip(Window window, object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
            window.BeginResizeDrag(WindowEdge.SouthEast, e);
    }
}
