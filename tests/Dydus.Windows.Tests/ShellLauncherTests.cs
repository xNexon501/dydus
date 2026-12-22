namespace Dydus.Windows.Tests;

public class ShellLauncherTests
{
    [Fact]
    public void StorePage_IsTheProductsPageInTheStore() =>
        Assert.Equal("ms-windows-store://pdp/?ProductId=9NF8H0H7WMLT", ShellLauncher.StorePage("9NF8H0H7WMLT"));

    [Theory]
    [InlineData("")]
    [InlineData("9NF8H0H7WML")]
    [InlineData("9NF8H0H7WMLT1")]
    [InlineData("9NF8H0H7WML&")]
    [InlineData("9NF8H0H7WML ")]
    [InlineData("9NF8H0H7WML\n")]
    [InlineData("9NF8H0H7WMLĄ")]
    [InlineData("https://a.pl")]
    public void StorePage_AnythingButAProductId_IsRefused(string productId) =>
        Assert.Throws<ArgumentException>(() => ShellLauncher.StorePage(productId));

    [Theory]
    [InlineData("ms-windows-store://pdp/?ProductId=9NF8H0H7WMLT")]
    [InlineData("http://example.com/")]
    public async Task OpenPage_OnlyTakesHttps(string address) =>
        await Assert.ThrowsAsync<ArgumentException>(() => ShellLauncher.OpenPageAsync(new Uri(address)));
}
