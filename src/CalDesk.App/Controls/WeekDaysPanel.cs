using Avalonia;
using Avalonia.Controls;

namespace CalDesk.App.Controls;

/// <summary>Items panel of the week view's day cards (T8). Measures at the natural height of the
/// cards and shares any surplus height equally between them, so a sparse week shows seven cards of
/// equal height and a dense week scrolls inside the ScrollViewer. With an unbounded available width
/// the panel falls back to the widest card, so its DesiredSize stays finite.</summary>
public sealed class WeekDaysPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        if (double.IsInfinity(width))
        {
            // Unbounded (e.g. inside a horizontal StackPanel): measure once to learn the widest
            // card, then measure again with that width so every card gets the same effective width.
            foreach (var child in Children)
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            width = 0;
            foreach (var child in Children)
                width = Math.Max(width, child.DesiredSize.Width);
        }

        foreach (var child in Children)
            child.Measure(new Size(width, double.PositiveInfinity));

        var natural = Children.Sum(child => child.DesiredSize.Height);
        return new Size(width, natural);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = Children.Count;
        if (count == 0)
            return finalSize;

        // Only surplus is shared: when the panel gets more height than the cards need, each card
        // grows by the same share. Below the natural total the cards keep their desired heights and
        // overflow in order; they never overlap and never shrink below 1px.
        var natural = Children.Sum(child => child.DesiredSize.Height);
        var extra = finalSize.Height > natural
            ? (finalSize.Height - natural) / count
            : 0d;

        var y = 0d;
        for (var i = 0; i < count; i++)
        {
            var child = Children[i];
            double height;
            if (extra > 0 && i == count - 1)
            {
                // Sharing surplus: the last card takes what is left, so the row ends on the panel's
                // bottom edge (layout rounding may move that edge by at most a pixel).
                height = Math.Max(1.0, finalSize.Height - y);
            }
            else
            {
                height = Math.Max(1.0, child.DesiredSize.Height + extra);
            }

            child.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height;
        }

        return finalSize;
    }
}
