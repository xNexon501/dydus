using Dydus.Core.Hardware;
using Dydus.Sources.Oem;

namespace Dydus.Sources.Tests.Oem;

public class OemMachineTests
{
    private static SystemInfo System(string? maker, string? product = null, string? sku = null, string? board = null) => new()
    {
        OsVersion = "10.0.26100",
        OsBuild = 26100,
        Architecture = "X64",
        SystemManufacturer = maker,
        SystemProductName = product,
        SystemSku = sku,
        BaseBoardProduct = board,
    };

    [Fact]
    public void Dell_UsesTheSystemSku()
    {
        Assert.Equal(new OemMachine(OemVendor.Dell, "0C87"), OemMachine.From(System("Dell Inc.", "XPS 13 9340", sku: "0c87")));
        Assert.Equal(new OemMachine(OemVendor.Dell, "0C99"), OemMachine.From(System("Alienware", "Alienware m16 R2", sku: "0C99")));
    }

    [Fact]
    public void Dell_WithoutAUsableSku_IsNotLookedUp()
    {
        Assert.Null(OemMachine.From(System("Dell Inc.", "XPS 13 9340", sku: "XPS-13")));
        Assert.Null(OemMachine.From(System("Dell Inc.", "XPS 13 9340")));
    }

    [Fact]
    public void Hp_UsesTheBaseboardProductInLowerCase()
    {
        Assert.Equal(new OemMachine(OemVendor.Hp, "880d"), OemMachine.From(System("HP", "HP EliteBook 840 G8 Notebook PC", board: "880D")));
        Assert.Equal(OemVendor.Hp, OemMachine.From(System("Hewlett-Packard", board: "1825"))?.Vendor);
    }

    [Fact]
    public void Lenovo_UsesTheMachineType()
    {
        Assert.Equal(new OemMachine(OemVendor.Lenovo, "20XW"), OemMachine.From(System("LENOVO", "20xwcto1ww")));
        Assert.Null(OemMachine.From(System("LENOVO", "20X")));
    }

    [Fact]
    public void Acer_UsesTheProductName()
    {
        Assert.Equal(new OemMachine(OemVendor.Acer, "TravelMate P614-53"), OemMachine.From(System("Acer", " TravelMate P614-53 ")));
        Assert.Null(OemMachine.From(System("Acer", " ")));
    }

    [Fact]
    public void Asus_UsesTheBaseboardProduct()
    {
        Assert.Equal(new OemMachine(OemVendor.Asus, "GA403UV"), OemMachine.From(System("ASUSTeK COMPUTER INC.", "ROG Zephyrus G14 GA403UV_GA403UV", board: " ga403uv ")));
        Assert.Null(OemMachine.From(System("ASUSTeK COMPUTER INC.", "ROG Zephyrus G14 GA403UV_GA403UV")));

        // A PC built by hand on an ASUS board.
        Assert.Null(OemMachine.From(System("ASUS", "System Product Name", board: "TUF GAMING B650-PLUS WIFI")));
    }

    [Fact]
    public void OtherMakers_AreNotLookedUp()
    {
        // The dev PC: a Gigabyte board in a self-built desktop.
        Assert.Null(OemMachine.From(System("Gigabyte Technology Co., Ltd.", "Z590 D", sku: "Default string", board: "Z590 D")));
        Assert.Null(OemMachine.From(System(null)));
    }
}
