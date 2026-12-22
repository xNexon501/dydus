using System.ComponentModel;

namespace Dydus.Windows.Tests;

public sealed class MsiTests
{
    private static string NewCode() => Guid.NewGuid().ToString("B").ToUpperInvariant();

    [Fact]
    public void ACodeNobodyUses_IsNotInstalled()
    {
        Assert.Empty(Msi.FindProducts(NewCode()));
        Assert.False(Msi.IsForUser(NewCode()));
    }

    [Fact]
    public void AFileThatIsNoMsi_IsRefused()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "no MSI");
            Assert.Throws<Win32Exception>(() => Msi.ReadProperties(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
