namespace Dydus.Core.Tests;

public class PluralsTests
{
    [Theory]
    [InlineData(0, PluralForm.Many)]
    [InlineData(1, PluralForm.One)]
    [InlineData(2, PluralForm.Few)]
    [InlineData(4, PluralForm.Few)]
    [InlineData(5, PluralForm.Many)]
    [InlineData(11, PluralForm.Many)]
    [InlineData(12, PluralForm.Many)]
    [InlineData(14, PluralForm.Many)]
    [InlineData(21, PluralForm.Many)]
    [InlineData(22, PluralForm.Few)]
    [InlineData(112, PluralForm.Many)]
    [InlineData(123, PluralForm.Few)]
    public void Polish(int number, PluralForm expected) => Assert.Equal(expected, Plurals.Of(number, "pl"));

    [Theory]
    [InlineData(0, PluralForm.Many)]
    [InlineData(1, PluralForm.One)]
    [InlineData(2, PluralForm.Few)]
    [InlineData(4, PluralForm.Few)]
    [InlineData(5, PluralForm.Many)]
    [InlineData(10, PluralForm.Many)]
    [InlineData(11, PluralForm.Many)]
    [InlineData(12, PluralForm.Many)]
    [InlineData(14, PluralForm.Many)]
    [InlineData(20, PluralForm.Many)]
    [InlineData(21, PluralForm.One)]
    [InlineData(22, PluralForm.Few)]
    [InlineData(25, PluralForm.Many)]
    [InlineData(101, PluralForm.One)]
    [InlineData(111, PluralForm.Many)]
    [InlineData(112, PluralForm.Many)]
    [InlineData(121, PluralForm.One)]
    [InlineData(123, PluralForm.Few)]
    public void Russian(int number, PluralForm expected) => Assert.Equal(expected, Plurals.Of(number, "ru"));

    [Theory]
    [InlineData(0, PluralForm.Many)]
    [InlineData(1, PluralForm.One)]
    [InlineData(2, PluralForm.Many)]
    [InlineData(21, PluralForm.Many)]
    [InlineData(22, PluralForm.Many)]
    public void English(int number, PluralForm expected) => Assert.Equal(expected, Plurals.Of(number, "en"));
}
