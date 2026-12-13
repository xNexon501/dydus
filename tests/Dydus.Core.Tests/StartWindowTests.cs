using Dydus.Core;

namespace Dydus.Core.Tests;

public class StartWindowTests
{
    private static readonly PixelRect _fullHd = new(0, 0, 1920, 1032);

    [Fact]
    public void At_100_percent_the_window_has_its_normal_size_where_Windows_put_it() =>
        Assert.Equal(new PixelRect(200, 100, 1100, 760), StartWindow.Fit(200, 100, _fullHd, 1));

    [Fact]
    public void Scaling_makes_the_window_bigger_in_physical_pixels() =>
        Assert.Equal(new PixelRect(100, 50, 1375, 950), StartWindow.Fit(100, 50, _fullHd, 1.25));

    [Fact]
    public void It_never_gets_bigger_than_the_work_area()
    {
        Assert.Equal(new PixelRect(270, 0, 1650, 1032), StartWindow.Fit(400, 300, _fullHd, 1.5));
        Assert.Equal(_fullHd, StartWindow.Fit(50, 50, _fullHd, 2));
    }

    [Fact]
    public void It_is_moved_in_when_it_would_reach_over_the_edge() =>
        Assert.Equal(new PixelRect(820, 272, 1100, 760), StartWindow.Fit(1500, 900, _fullHd, 1));

    [Fact]
    public void It_stays_on_a_second_screen()
    {
        var right = new PixelRect(2560, 357, 1920, 1032);
        Assert.Equal(new PixelRect(2600, 400, 1100, 760), StartWindow.Fit(2600, 400, right, 1));

        var left = new PixelRect(-1920, 0, 1920, 1032);
        Assert.Equal(new PixelRect(-1100, 0, 1100, 760), StartWindow.Fit(-300, -50, left, 1));
    }

    [Fact]
    public void The_smallest_size_scales_too_and_fits_the_work_area()
    {
        Assert.Equal((800, 560), StartWindow.Minimum(_fullHd, 1));
        Assert.Equal((1200, 840), StartWindow.Minimum(_fullHd, 1.5));
        Assert.Equal((1366, 728), StartWindow.Minimum(new PixelRect(0, 0, 1366, 728), 2));
    }
}
