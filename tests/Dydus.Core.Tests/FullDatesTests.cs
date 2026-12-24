using System.Globalization;

namespace Dydus.Core.Tests;

public class FullDatesTests
{
    [Theory]
    [InlineData("d.MM.yyyy", "dd.MM.yyyy")]
    [InlineData("M/d/yyyy", "MM/dd/yyyy")]
    [InlineData("dd/MM/yyyy", "dd/MM/yyyy")]
    [InlineData("yyyy-MM-dd", "yyyy-MM-dd")]
    [InlineData("d.M.yy 'd.'", "dd.MM.yyyy 'd.'")]
    [InlineData("d MMM yyyy", "dd MMM yyyy")]
    public void EveryDigitIsThere_TheOrderStays(string pattern, string expected) => Assert.Equal(expected, FullDates.Pattern(pattern));

    [Fact]
    public void PolishDates()
    {
        var polish = (CultureInfo)CultureInfo.GetCultureInfo("pl-PL").Clone();
        polish.DateTimeFormat.ShortDatePattern = FullDates.Pattern(polish.DateTimeFormat.ShortDatePattern);

        Assert.Equal("01.01.2027", new DateOnly(2027, 1, 1).ToString("d", polish));
        Assert.Equal("01.12.2027", new DateTime(2027, 12, 1).ToString("d", polish));
        Assert.StartsWith("01.12.2027 ", new DateTime(2027, 12, 1, 9, 5, 0).ToString("g", polish), StringComparison.Ordinal);
    }
}
