using System.Buffers.Binary;
using System.Text;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Intel's Wi-Fi, Bluetooth, graphics and NPU packages. The packages are built here around small stand-ins in <c>tests/fixtures/intel/</c>: MSI packages made with
/// Windows Installer (<c>package.msi</c> in the layout of Intel's Bluetooth one, <c>leaves-folder.msi</c> with a folder called "..", <c>folder-loop.msi</c> with folders
/// that are each other's parents) and the two cabinets of a WiX bundle (<c>packed-*.cab</c>: one file in it is packed once more).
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

    [Fact]
    public void Graphics_TheDriverFolderComesOutOfTheRar()
    {
        var files = Extract(Write(TestPe.Build([(".text", new byte[64])], Rar(
            ("Installer.exe", "program"), ("Graphics\\iigd_dch.inf", "[Version]"), ("Resources\\Extras\\Game\\addon.inf", "[Version]"), ("Graphics\\audio\\snd.inf", "[Version]"),
            ("Graphics\\empty.bin", ""), ("Graphics\\sub\\igd.sys", "driver"), ("license.txt", "text")))));

        // Not the setup, and not the add-on for games, which has an INF too.
        Assert.Equal(["Graphics\\audio\\snd.inf", "Graphics\\empty.bin", "Graphics\\iigd_dch.inf", "Graphics\\sub\\igd.sys"], files);
        Assert.Equal("driver", File.ReadAllText(Path.Combine(Out, "Graphics\\sub\\igd.sys")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    [Fact]
    public void Graphics_AProgramThatIsABundleItself_WorksToo()
    {
        Assert.Equal(["WiFiDriver\\test.cat", "WiFiDriver\\test.inf", "WiFiDriver\\test.sys"], Extract(Write(Bundle(signed: true))));
        AssertRefused(Write(Bundle(signed: true, claimedFiles: 1 << 30)));
    }

    /// <summary>Intel's 6th generation package has "igdkmd64.sy_", a cabinet with igdkmd64.sys in it.</summary>
    [Fact]
    public void Graphics_FilesPackedOneByOne_GetTheirRealNames()
    {
        Assert.Equal(["Graphics\\igd.sys", "Graphics\\iigd_dch.inf"], Extract(Write(Bundle(signed: true, fixture: "packed"))));
        Assert.Equal("driver", File.ReadAllText(Path.Combine(Out, "Graphics\\igd.sys")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Work));
    }

    [Fact]
    public void ARarThatIsNotSafe_IsRefused()
    {
        var driver = ("Graphics\\iigd_dch.inf", "[Version]");
        AssertRefused(WithRar(Rar(("iigd_dch.inf", "[Version]"), ("igd.sys", "driver"))));
        AssertRefused(WithRar(Rar(driver, ("Graphics\\..\\..\\evil.dll", "x"))));
        AssertRefused(WithRar(Rar(driver, ("Graphics\\IIGD_DCH.inf", "[Version]"))));
        AssertRefused(WithRar(Rar([driver, ("Graphics\\link.dll", "")], linkTo: @"C:\Windows\System32\kernel32.dll")));
        AssertRefused(WithRar(Rar([driver, ("Graphics\\igd.sys", "driver")], linkTo: null, damage: true)));
        AssertRefused(WithRar(Rar(driver, ("Graphics\\igd.sys", "driver"))[..^30]));

        string WithRar(byte[] rar) => Write(TestPe.Build([(".text", new byte[64])], rar));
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
    /// <param name="signed">The bundle is the whole signed program, as Intel's 6th generation graphics package is.</param>
    private static byte[] Bundle(int signature = 24, uint version = 2, uint containers = 2, int? claimedFiles = null, bool signed = false, string fixture = "bundle")
    {
        byte[] manifest = Fixture(fixture + "-manifest.cab");
        byte[] files = Fixture(fixture + "-files.cab");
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
        return signed
            ? TestPe.Build([(".text", new byte[64]), (".wixburn", section)], [.. manifest, .. new byte[signature], .. files])
            : [.. Program(), .. manifest, .. new byte[signature], .. files];
    }

    private static byte[] Rar(params (string Name, string Text)[] files) => Rar(files, linkTo: null);

    /// <summary>
    /// A solid RAR 5 archive with files that are only stored, written after RARLAB's technical note on the format. WHY by hand: nothing
    /// but WinRAR makes one. Packed data is covered by the trial on Intel's real packages.
    /// </summary>
    /// <param name="linkTo">The last file is a symbolic link to this.</param>
    /// <param name="damage">The last file has another checksum than its data.</param>
    private static byte[] Rar((string Name, string Text)[] files, string? linkTo, bool damage = false)
    {
        using var output = new MemoryStream();
        output.Write([(byte)'R', (byte)'a', (byte)'r', (byte)'!', 0x1A, 0x07, 0x01, 0x00]);
        const int solid = 4;
        Header([1, 0, solid], []);
        foreach (var (name, text) in files)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            byte[] path = Encoding.UTF8.GetBytes(name.Replace('\\', '/'));
            bool last = name == files[^1].Name;
            uint crc = Crc(data) + (last && damage ? 1u : 0);
            byte[] extra = [];
            if (last && linkTo is not null)
            {
                const int redirection = 5, windowsLink = 2;
                byte[] target = Encoding.UTF8.GetBytes(linkTo);
                byte[] record = [redirection, windowsLink, 0, .. Number(target.Length), .. target];
                extra = [.. Number(record.Length), .. record];
            }

            const int hasExtra = 1, hasData = 2, file = 2, hasCrc = 4, archive = 0x20, windows = 0;
            Header(
                [file, (byte)(hasData | (extra.Length > 0 ? hasExtra : 0)), .. extra.Length > 0 ? Number(extra.Length) : [], .. Number(data.Length), hasCrc, .. Number(data.Length), archive, .. BitConverter.GetBytes(crc),
                    0, windows, .. Number(path.Length), .. path, .. extra],
                data);
        }

        Header([5, 0, 0], []);
        return output.ToArray();

        void Header(byte[] content, byte[] data)
        {
            byte[] header = [.. Number(content.Length), .. content];
            output.Write(BitConverter.GetBytes(Crc(header)));
            output.Write(header);
            output.Write(data);
        }

        static uint Crc(byte[] bytes)
        {
            uint crc = uint.MaxValue;
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc >> 1) ^ ((crc & 1) * 0xEDB88320);
                }
            }

            return ~crc;
        }

        static byte[] Number(int value) => value < 0x80 ? [(byte)value] : [(byte)(value | 0x80), .. Number(value >> 7)];
    }
}
