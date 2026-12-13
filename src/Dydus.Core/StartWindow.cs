namespace Dydus.Core;

/// <summary>A window or a screen area in physical pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>Where the main window opens, and how small it can get.</summary>
public static class StartWindow
{
    /// <summary>The window's size at 100% scaling.</summary>
    public const int Width = 1100;

    public const int Height = 760;

    /// <summary>
    /// The smallest size at 100% scaling. WHY one: below it the menu, a row's name and its versions or buttons no
    /// longer fit next to each other.
    /// </summary>
    public const int MinWidth = 800;

    public const int MinHeight = 560;

    /// <summary>
    /// The start size times the screen's scaling, cut to the work area (the screen without the taskbar), and moved in
    /// when it would reach over the edge. WHY the scaling: windows are sized in physical pixels, so a fixed size is a
    /// far too small window at 150% (a usual laptop), where the results' texts and buttons no longer fit.
    /// </summary>
    /// <param name="x">Where Windows put the window, in the same coordinates as <paramref name="workArea"/>.</param>
    /// <param name="y">See <paramref name="x"/>.</param>
    /// <param name="scale">1.5 for 150%.</param>
    public static PixelRect Fit(int x, int y, PixelRect workArea, double scale)
    {
        int width = Math.Min((int)Math.Round(Width * scale), workArea.Width);
        int height = Math.Min((int)Math.Round(Height * scale), workArea.Height);
        return new PixelRect(
            Math.Clamp(x, workArea.X, workArea.X + workArea.Width - width),
            Math.Clamp(y, workArea.Y, workArea.Y + workArea.Height - height),
            width,
            height);
    }

    /// <summary>The smallest window in physical pixels, never larger than the work area (a small screen at 200%).</summary>
    /// <param name="scale">1.5 for 150%.</param>
    public static (int Width, int Height) Minimum(PixelRect workArea, double scale) =>
        (Math.Min((int)Math.Round(MinWidth * scale), workArea.Width), Math.Min((int)Math.Round(MinHeight * scale), workArea.Height));
}
