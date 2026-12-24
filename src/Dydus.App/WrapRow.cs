using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Dydus.App;

/// <summary>Buttons side by side, those that don't fit in a next line. WHY our own: WinUI has no such panel, and a narrow window cut the last ones off.</summary>
public sealed partial class WrapRow : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return Lay(availableSize.Width, place: null);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Lay(finalSize.Width, (child, at) => child.Arrange(at));
        return finalSize;
    }

    /// <returns>The room all lines take.</returns>
    private Size Lay(double width, Action<UIElement, Rect>? place)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (size.Width == 0)
            {
                // A hidden button takes no gap either.
                continue;
            }

            if (x > 0 && x + size.Width > width)
            {
                (x, y, line) = (0, y + line + Gap, 0);
            }

            place?.Invoke(child, new Rect(new Point(x, y), size));
            x += size.Width + Gap;
            line = Math.Max(line, size.Height);
            widest = Math.Max(widest, x - Gap);
        }

        return new Size(widest, y + line);
    }
}
