using System.Buffers.Binary;
using System.Text;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Intel's Wi-Fi and Bluetooth packages. The packages are built here around small stand-ins in <c>tests/fixtures/intel/</c>: MSI packages made with
/// Windows Installer (<c>package.msi</c> in the layout of Intel's Bluetooth one, <c>leaves-folder.msi</c> with a folder called "..", <c>folder-loop.msi</c> with folders
/// that are each other's parents) and the two cabinets of a WiX bundle.
/// </summary>
public sealed class IntelPackageTests : IDisposable
{
    private static readonly Lazy<string> _fixtures = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dydus.slnx")))
        {
            root = root.Parent;
        }

        return Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Repo root not found."), "tests", "fixtures", "intel");
    });

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    private string Out => Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

    private string Work => Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(_fixtures.Value, name));

    [Fact]
    public void Bluetooth_TheDriverFolderComesOutOfTheMsi_WithItsRealNames()
    {
        var files = Extract(Package(("WirelessSetup.exe", "program"u8.ToArray()), ("Intel Bluetooth.msi", Fixture("package.msi")), ("Lang\\setupENU.dll", [1, 2])));

        // Not license.txt: it lies above the folder with the INF.
        Assert.Equal(
            ["Intel\\drivers\\usb driver\\logs\\test.log", "Intel\\drivers\\usb driver\\test.cat", "Intel\\drivers\\usb driver\\test.inf", "Intel\\drivers\\usb driver\\test.sys"],
            files);
        Assert.Equal("driver", File.ReadAllText(Path.Combine(Out, "Intel\\drivers\\usb driver\\test.sys")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    [Fact]
    public void WiFi_TheDriverFolderComesOutOfTheBundle()
    {
        var files = Extract(Package(("WirelessSetup.exe", Bundle()), ("logs\\myeasylog.log", []), ("setup.xml", "<x/>"u8.ToArray())));

        // Not DocsManager.msi, and not the file the manifest puts into the bundle's own first cabinet.
        Assert.Equal(["WiFiDriver\\test.cat", "WiFiDriver\\test.inf", "WiFiDriver\\test.sys"], files);
        Assert.StartsWith("[Version]", File.ReadAllText(Path.Combine(Out, "WiFiDriver\\test.inf")), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    [Fact]
    public void WiFi_ABundleWithoutASignatureOfItsOwn_WorksToo()
    {
        Assert.Equal(3, Extract(Package(("WirelessSetup.exe", Bundle(signature: 0)))).Count);
    }

    [Theory]
    [InlineData("leaves-folder.msi")]
    [InlineData("folder-loop.msi")]
    [InlineData("bundle-files.cab")]
    public void AnMsiWithBadFolders_OrNoMsiAtAll_IsRefused(string fixture)
    {
        AssertRefused(Package(("Intel Bluetooth.msi", Fixture(fixture))));
    }

    [Fact]
    public void TwoMsiPackages_AreRefused()
    {
        AssertRefused(Package(("a.msi", Fixture("package.msi")), ("b.msi", Fixture("package.msi"))));
    }

    [Fact]
    public void ABundleThatIsNotOne_IsRefused()
    {
        AssertRefused(Package(("WirelessSetup.exe", TestPe.Build([(".text", new byte[64])], signed: false))));
        AssertRefused(Package(("WirelessSetup.exe", "program"u8.ToArray())));
        AssertRefused(Package(("WirelessSetup.exe", Bundle(version: 3))));
        AssertRefused(Package(("WirelessSetup.exe", Bundle(containers: 3))));
        AssertRefused(Package(("WirelessSetup.exe", Bundle(claimedFiles: 1 << 30))));
        AssertRefused(Package(("setup.xml", [])));
    }

    [Fact]
    public void AnotherContainer_IsRefused()
    {
        byte[] files = Files([("Intel Bluetooth.msi", Fixture("package.msi"))]);
        byte[] otherMagic = [.. files];
        otherMagic[0]++;
        byte[] tooMany = [.. files];
        BinaryPrimitives.WriteUInt32LittleEndian(tooMany.AsSpan(4), 100_000);
        byte[] tooLarge = [.. files];
        BinaryPrimitives.WriteUInt32LittleEndian(tooLarge.AsSpan(8 + 520), 1_000_000);

        foreach (byte[] data in new[] { otherMagic, tooMany, tooLarge, files[..200] })
        {
            AssertRefused(Write(TestPe.Build([(".text", new byte[64])], data)));
        }
    }

    [Fact]
    public void ACancelledRun_LeavesNoWorkBehind()
    {
        string package = Package(("Intel Bluetooth.msi", Fixture("package.msi")));
        using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.ThrowsAny<OperationCanceledException>(() => IntelPackage.ExtractDrivers(stream, Out, Work, new CancellationToken(canceled: true)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    private IReadOnlyList<string> Extract(string package)
    {
        using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        return IntelPackage.ExtractDrivers(stream, Out, Work, CancellationToken.None);
    }

    private void AssertRefused(string package)
    {
        Assert.Throws<PackageVerificationException>(() => Extract(package));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    private string Package(params (string Name, byte[] Data)[] files) => Write(TestPe.Build([(".text", new byte[64])], Files(files)));

    private string Write(byte[] data)
    {
        string path = Path.Combine(_dir, $"intel-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>What Intel appends to its program: 0x1337, the count, names and sizes, the files.</summary>
    private static byte[] Files((string Name, byte[] Data)[] files)
    {
        using var output = new MemoryStream();
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number, 0x1337);
        output.Write(number);
        BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)files.Length);
        output.Write(number);
        foreach (var (name, data) in files)
        {
            // The rest of a name's place holds whatever Intel's packer had in memory.
            byte[] place = new byte[520];
            place.AsSpan().Fill(0xAB);
            Encoding.Unicode.GetBytes(name + '\0').CopyTo(place, 0);
            output.Write(place);
            BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)data.Length);
            output.Write(number);
        }

        foreach (var (_, data) in files)
        {
            output.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>A WiX bundle: the program, its first cabinet, its signature, its second cabinet.</summary>
    private static byte[] Bundle(int signature = 24, uint version = 2, uint containers = 2, int? claimedFiles = null)
    {
        byte[] manifest = Fixture("bundle-manifest.cab");
        byte[] files = Fixture("bundle-files.cab");
        byte[] section = new byte[64];
        byte[] Program() => TestPe.Build([(".text", new byte[64]), (".wixburn", section)], signed: false);
        int program = Program().Length;
        void Set(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(at), value);
        Set(0, 0x00F14300);
        Set(4, version);
        Set(24, (uint)program);
        Set(32, signature > 0 ? (uint)(program + manifest.Length) : 0);
        Set(36, (uint)signature);
        Set(40, 1);
        Set(44, containers);
        Set(48, (uint)manifest.Length);
        Set(52, (uint)(claimedFiles ?? files.Length));
        return [.. Program(), .. manifest, .. new byte[signature], .. files];
    }
}
