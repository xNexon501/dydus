using System.Runtime.InteropServices;

namespace Dydus.Engine.Tests;

public class StoreAppTests
{
    private const string User = "S-1-5-21-1-2-3-1001";

    private static readonly string _family = StoreApp.NvidiaControlPanel.FamilyName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsInstalled_AsksForTheLoggedOnUser(bool has)
    {
        (string User, string Family)? asked = null;

        bool? installed = StoreApp.IsInstalled(_family, () => User, (user, family) =>
        {
            asked = (user, family);
            return has;
        });

        Assert.Equal(has, installed);
        Assert.Equal((User, _family), asked);
    }

    [Fact]
    public void IsInstalled_NoLoggedOnUser_IsNotKnown() =>
        Assert.Null(StoreApp.IsInstalled(_family, () => throw new UnauthorizedAccessException("no shell"), (_, _) => false));

    [Fact]
    public void IsInstalled_WindowsReportsAnError_IsNotKnown() =>
        Assert.Null(StoreApp.IsInstalled(_family, () => User, (_, _) => throw Marshal.GetExceptionForHR(unchecked((int)0x80070422))!));

    [Fact]
    public void WebPage_IsTheAppsPage() =>
        Assert.Equal("https://apps.microsoft.com/detail/9NF8H0H7WMLT", StoreApp.NvidiaControlPanel.WebPage.AbsoluteUri);
}
