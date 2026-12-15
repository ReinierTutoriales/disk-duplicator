using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace RepartoCopier.WinUI;

/// <summary>
/// Running destination cards: as many equal columns as fit (never more than cards), each card measured
/// with its own content so the progress bar and speed line are never clipped. UniformGridLayout sizes every
/// item from one measurement, which hid or clipped the cards; N is the destination count, so no virtualization.
/// </summary>
public sealed class DestinationCardLayout : NonVirtualizingLayout
{
    public double MinItemWidth { get; set; } = 228;
    public double Spacing { get; set; } = 12;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        var children = context.Children;
        if (children.Count == 0) return new Size(0, 0);
        var (columns, itemWidth) = Columns(children.Count, availableSize.Width);
        double height = 0, rowHeight = 0;
        for (var index = 0; index < children.Count; index++)
        {
            children[index].Measure(new Size(itemWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, children[index].DesiredSize.Height);
            if (index % columns == columns - 1 || index == children.Count - 1)
            {
                height += rowHeight + (height > 0 ? Spacing : 0);
                rowHeight = 0;
            }
        }
        return new Size(columns * itemWidth + (columns - 1) * Spacing, height);
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        var children = context.Children;
        var (columns, itemWidth) = Columns(children.Count, finalSize.Width);
        double top = 0;
        for (var start = 0; start < children.Count; start += columns)
        {
            var end = Math.Min(start + columns, children.Count);
            double rowHeight = 0;
            for (var index = start; index < end; index++) rowHeight = Math.Max(rowHeight, children[index].DesiredSize.Height);
            for (var index = start; index < end; index++)
                children[index].Arrange(new Rect((index - start) * (itemWidth + Spacing), top, itemWidth, rowHeight));
            top += rowHeight + Spacing;
        }
        return finalSize;
    }

    private (int Columns, double ItemWidth) Columns(int count, double width)
    {
        if (count == 0) return (1, 0);
        if (double.IsInfinity(width) || double.IsNaN(width)) return (count, MinItemWidth);
        var columns = Math.Clamp((int)((width + Spacing) / (MinItemWidth + Spacing)), 1, count);
        return (columns, Math.Max(0, (width - (columns - 1) * Spacing) / columns));
    }
}
