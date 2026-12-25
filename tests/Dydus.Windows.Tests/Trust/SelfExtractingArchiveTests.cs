using System.Buffers.Binary;
using System.Text;
using Dydus.Windows.Trust;
using SharpCompress.Common;
using SharpCompress.Writers.SevenZip;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Extraction from a PE file with an appended 7z archive. The installers are built here: a minimal PE header with one
/// section, the archive right after it, then a stand-in certificate table. The archives in <c>tests/fixtures/sevenzip/</c>
/// were made with 7-Zip from random data in the layout of AMD's package: <c>lzma2-bcj.7z</c> (LZMA2 + BCJ, solid, like
/// AMD) and <c>lzma-bcj2.7z</c> (LZMA + BCJ2, solid, the filter NVIDIA uses).
/// </summary>
public sealed class SelfExtractingArchiveTests : IDisposable
{
    private static readonly string[] _driverFolders = ["Packages/Drivers/Display", "Packages\\Drivers\\Audio\\hdmi"];

    private static readonly string[] _expectedDriverFiles =
    [
        "Packages\\Drivers\\Audio\\hdmi\\AtihdWT6.inf",
        "Packages\\Drivers\\Display\\WT6A_INF\\B1\\driver.dll",
        "Packages\\Drivers\\Display\\WT6A_INF\\u0000001.cat",
        "Packages\\Drivers\\Display\\WT6A_INF\\u0000001.inf",
    ];

    private static readonly Lazy<string> _fixtures = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dydus.slnx")))
        {
            root = root.Parent;
        }

        return Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Repo root not found."), "tests", "fixtures", "sevenzip");
    });

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    private string Out => Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("lzma2-bcj.7z")]
    [InlineData("lzma-bcj2.7z")]
    public void ExtractFolders_TakesOnlyTheDriverFolders(string fixture)
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, fixture)));
        string target = Out;

        var files = Extract(installer, _driverFolders, target);

        Assert.Equal(_expectedDriverFiles, files);
        Assert.Equal(_expectedDriverFiles, Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(target, f)).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(12_000, new FileInfo(Path.Combine(target, _expectedDriverFiles[1])).Length);
        Assert.StartsWith("[Version]", File.ReadAllText(Path.Combine(target, _expectedDriverFiles[3])), StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractFolders_FolderNotInTheArchive_GivesNoFiles()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")));

        Assert.Empty(Extract(installer, ["Packages/Drivers/Missing"], Out));
    }

    [Fact]
    public void ExtractFolders_PrefixMatchesWholeFolderNamesOnly()
    {
        string installer = WriteInstaller(Archive(("Packages/Drivers/DisplayOther/x.inf", "x"u8.ToArray())));

        Assert.Empty(Extract(installer, ["Packages/Drivers/Display"], Out));
    }

    [Theory]
    [InlineData("Packages/Drivers/Display/../../../../evil.txt")]
    [InlineData("Packages/Drivers/Display/x.inf:stream")]
    [InlineData("Packages/Drivers/Display/x.inf.")]
    [InlineData("Packages/Drivers/Display/NUL")]
    [InlineData("Packages/Drivers/Display/com1.inf")]
    public void ExtractFolders_UnsafeName_IsRefusedAndNothingLeavesTheFolder(string name)
    {
        string installer = WriteInstaller(Archive((name, "evil"u8.ToArray())));

        var ex = Assert.Throws<PackageVerificationException>(() => Extract(installer, _driverFolders, Out));
        Assert.Contains(name, ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.Empty(Directory.EnumerateFiles(Out, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ExtractFolders_ArchiveFromTheTestWriter_Extracts()
    {
        // The cases built with this writer must fail for their own reason, not because the writer's output is bad.
        string installer = WriteInstaller(Archive(
            ("Packages/Drivers/Display/a.inf", "1"u8.ToArray()),
            ("Packages/Drivers/Display/b.inf", "22"u8.ToArray())));

        Assert.Equal(["Packages\\Drivers\\Display\\a.inf", "Packages\\Drivers\\Display\\b.inf"], Extract(installer, _driverFolders, Out));
    }

    [Fact]
    public void CopyChecked_OutputFailure_StaysAnIOException()
    {
        using var input = new MemoryStream("hello"u8.ToArray());
        using var output = new FailingStream();

        // WHY: a full disk must not be reported as a broken vendor package.
        var ex = Assert.Throws<IOException>(() =>
            SelfExtractingArchive.CopyChecked(input, output, 5, 0x3610A686u, "x", new byte[8], CancellationToken.None));
        Assert.Contains("disk full", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractFolders_SameFileTwice_IsRefused()
    {
        string installer = WriteInstaller(Archive(
            ("Packages/Drivers/Display/a.inf", "1"u8.ToArray()),
            ("packages/drivers/display/A.INF", "2"u8.ToArray())));

        var ex = Assert.Throws<PackageVerificationException>(() => Extract(installer, _driverFolders, Out));
        Assert.Contains("twice", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractFolders_BrokenData_IsRefused()
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z"));
        // Flip the packed data of the whole solid block (it sits between the 32-byte signature header and the end
        // header), so the selected files are damaged too, not only ones that are skipped.
        long packedEnd = 32 + BinaryPrimitives.ReadInt64LittleEndian(archive.AsSpan(12));
        for (int i = 64; i < packedEnd - 64; i += 7)
        {
            archive[i] ^= 0x5A;
        }

        string installer = WriteInstaller(archive);

        Assert.Throws<PackageVerificationException>(() => Extract(installer, _driverFolders, Out));
    }

    [Theory]
    [InlineData(5, 0x3610A686u, true)] // CRC-32 of "hello"
    [InlineData(5, 0x3610A687u, false)] // wrong checksum
    [InlineData(4, 0x3610A686u, false)] // more data than declared
    [InlineData(6, 0x3610A686u, false)] // less data than declared
    public void CopyChecked_NeedsTheDeclaredSizeAndChecksum(long size, uint crc, bool accepted)
    {
        using var input = new MemoryStream("hello"u8.ToArray());
        using var output = new MemoryStream();

        void Copy() => SelfExtractingArchive.CopyChecked(input, output, size, crc, "x", new byte[2], CancellationToken.None);

        if (accepted)
        {
            Copy();
            Assert.Equal("hello"u8.ToArray(), output.ToArray());
        }
        else
        {
            Assert.Throws<PackageVerificationException>(Copy);
        }
    }

    [Fact]
    public void ExtractFolders_IntoANonEmptyFolder_IsRefused()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")));
        string target = Out;
        File.WriteAllText(Path.Combine(target, "already-here.txt"), "x");

        Assert.Throws<PackageVerificationException>(() => Extract(installer, _driverFolders, target));
    }

    [Fact]
    public void ExtractFolders_Cancelled_Stops()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")));
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            SelfExtractingArchive.ExtractFolders(stream, _driverFolders, Out, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void ExtractAll_SevenZip_TakesEveryFile()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")));
        string target = Out;

        var files = ExtractAll(installer, target);

        Assert.Superset(_expectedDriverFiles.ToHashSet(), files.ToHashSet());
        Assert.True(files.Count > _expectedDriverFiles.Length);
        Assert.Equal(files.Count, Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void ExtractAll_ZipWithFileOffsets_LikeOlderDellPackages()
    {
        string installer = WriteInstaller(Zip(TestPe.SectionEnd, ("0/Drivers/a.inf", "[Version]"u8.ToArray()), ("0/Drivers/a.sys", new byte[5000])));
        string target = Out;

        var files = ExtractAll(installer, target);

        Assert.Equal(["0\\Drivers\\a.inf", "0\\Drivers\\a.sys"], files);
        Assert.Equal("[Version]", File.ReadAllText(Path.Combine(target, "0", "Drivers", "a.inf")));
        Assert.Equal(5000, new FileInfo(Path.Combine(target, "0", "Drivers", "a.sys")).Length);
    }

    [Fact]
    public void ExtractAll_ZipPointingIntoTheExecutablePart_IsRefused()
    {
        // A plain ZIP counts its offsets from its own start, so here they point into the PE headers and section.
        string installer = WriteInstaller(Zip(0, ("a.inf", "[Version]"u8.ToArray())));

        Assert.Throws<PackageVerificationException>(() => ExtractAll(installer, Out));
    }

    [Theory]
    [InlineData("../evil.inf")]
    [InlineData("C:/Windows/evil.inf")]
    [InlineData("sub/NUL")]
    public void ExtractAll_ZipWithAnUnsafeName_IsRefused(string name)
    {
        string installer = WriteInstaller(Zip(TestPe.SectionEnd, (name, "x"u8.ToArray())));
        string target = Out;

        Assert.Throws<PackageVerificationException>(() => ExtractAll(installer, target));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.inf")));
    }

    [Theory]
    [InlineData(unchecked((int)0xA1FF0000))] // Unix symlink, as a ZIP made on Unix stores it (no 0x8000 flag)
    [InlineData(0x400)] // Windows reparse point
    public void ExtractAll_ZipLinkEntry_IsRefused(int attributes)
    {
        string installer = WriteInstaller(Zip(TestPe.SectionEnd, attributes, ("link.inf", "target.inf"u8.ToArray())));
        string target = Out;

        Assert.Throws<PackageVerificationException>(() => ExtractAll(installer, target));
        Assert.False(File.Exists(Path.Combine(target, "link.inf")));
    }

    [Fact]
    public void ExtractAll_NoArchiveAfterTheSections_IsRefused()
    {
        string installer = WriteInstaller(new byte[256]);

        Assert.Throws<PackageVerificationException>(() => ExtractAll(installer, Out));
    }

    [Fact]
    public void Locate_FindsTheArchiveRightAfterTheLastSection()
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z"));
        string installer = WriteInstaller(archive);
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);

        var (start, length) = SelfExtractingArchive.Locate(stream.SafeFileHandle);

        Assert.Equal(TestPe.SectionEnd, start);
        Assert.Equal(archive.Length, length);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("")]
    public void Locate_SkipsA7ZipSfxConfigBlock(string lineBreak)
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma-bcj2.7z"));
        byte[] config = Encoding.UTF8.GetBytes($";!@Install@!UTF-8!\r\nTitle=\"Driver\"\r\nRunProgram=\"setup.exe\"\r\n;!@InstallEnd@!{lineBreak}");
        string installer = WriteInstaller([.. config, .. archive]);
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);

        var (start, length) = SelfExtractingArchive.Locate(stream.SafeFileHandle);

        Assert.Equal(TestPe.SectionEnd + config.Length, start);
        Assert.Equal(archive.Length, length);
        Assert.Equal(_expectedDriverFiles, Extract(installer, _driverFolders, Out));
    }

    [Fact]
    public void Locate_SkipsAnHpSoftPaqBlock()
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma-bcj2.7z"));
        byte[] block = [.. "SCG\0"u8, 0x00, 0x10, 0x28, 0x03, .. "TITLE:  Intel TXT/ACM Driver\r\n"u8];
        byte[] header = [.. BitConverter.GetBytes((uint)block.Length), .. block];
        string installer = WriteInstaller([.. header, .. archive]);
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);

        var (start, length) = SelfExtractingArchive.Locate(stream.SafeFileHandle);

        Assert.Equal(TestPe.SectionEnd + header.Length, start);
        Assert.Equal(archive.Length, length);
    }

    [Theory]
    [InlineData(2)] // shorter than its own marker
    [InlineData(70000)] // past the 64 KB limit
    [InlineData(39)] // one byte short: the archive would not start right after it
    [InlineData(41)] // one byte long
    public void Locate_HpSoftPaqBlockWithAWrongLength_IsRefused(int length)
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z"));
        byte[] block = [.. "SCG\0"u8, .. new byte[36]];
        string installer = WriteInstaller([.. BitConverter.GetBytes((uint)length), .. block, .. archive]);

        AssertRefused(installer);
    }

    [Theory]
    [InlineData(";!@Install@!UTF-8!\r\nTitle=\"x\"\r\n")] // no end marker
    [InlineData(";!@Install@!UTF-8!\r\n;!@InstallEnd@!\r\nJUNK")] // something between the block and the archive
    [InlineData("JUNK;!@Install@!UTF-8!\r\n;!@InstallEnd@!\r\n")] // block not right after the sections
    public void Locate_AnythingElseBeforeTheArchive_IsRefused(string before)
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z"));
        string installer = WriteInstaller([.. Encoding.UTF8.GetBytes(before), .. archive]);

        AssertRefused(installer);
    }

    [Fact]
    public void Locate_ArchiveNotRightAfterTheLastSection_IsRefused()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")), gap: 16);

        AssertRefused(installer);
    }

    [Fact]
    public void Locate_Unsigned_IsRefused()
    {
        string installer = WriteInstaller(File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")), signed: false);

        AssertRefused(installer);
    }

    [Fact]
    public void Locate_ArchiveRunningIntoTheCertificateTable_IsRefused()
    {
        byte[] archive = File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z"));

        // The certificate table starts 100 bytes before the archive's end header would.
        string installer = WriteInstaller(archive, certificateOffsetFromArchiveEnd: -100);

        AssertRefused(installer);
    }

    [Fact]
    public void Locate_NotAnExecutable_IsRefused()
    {
        string path = Path.Combine(_dir, "plain.exe");
        File.WriteAllBytes(path, File.ReadAllBytes(Path.Combine(_fixtures.Value, "lzma2-bcj.7z")));

        AssertRefused(path);
    }

    [Fact]
    public void Locate_TruncatedHeaders_IsRefused()
    {
        string path = Path.Combine(_dir, "short.exe");
        File.WriteAllBytes(path, File.ReadAllBytes(WriteInstaller([.. "7z"u8]))[..0x100]);

        AssertRefused(path);
    }

    [Theory]
    [InlineData("driver.sys", true)]
    [InlineData("sub\\driver.sys", true)]
    [InlineData("sub/driver.sys", true)]
    [InlineData("..\\driver.sys", false)]
    [InlineData("sub\\..\\..\\driver.sys", false)]
    [InlineData("C:\\Windows\\driver.sys", false)]
    [InlineData("\\driver.sys", false)]
    [InlineData("driver.sys:stream", false)]
    [InlineData("sub\\\\driver.sys", false)]
    [InlineData("driver.sys.", false)]
    [InlineData("...", false)]
    [InlineData("", false)]
    [InlineData("NUL", false)]
    [InlineData("sub\\con", false)]
    [InlineData("aux.inf", false)]
    [InlineData("LPT9.sys", false)]
    [InlineData("COM¹", false)]
    [InlineData("CONOUT$", false)]
    [InlineData("console.inf", true)]
    [InlineData("com10.inf", true)]
    [InlineData("nullable.sys", true)]
    public void ExtractionPath_OnlyNamesInsideTheFolder(string name, bool allowed)
    {
        string root = Path.TrimEndingDirectorySeparator(_dir) + "\\";

        string? target = ExtractionPath.Resolve(root, name, out string? reason);

        Assert.Equal(allowed, target is not null);
        Assert.Equal(allowed, reason is null);
        if (target is not null)
        {
            Assert.StartsWith(root, target, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ExtractResource_TakesTheArchiveOutOfTheProgram()
    {
        byte[] archive = Archive(("WLAN\\driver.inf", "inf"u8.ToArray()), ("Install.bat", "echo"u8.ToArray()));

        Assert.Equal(["Install.bat", "WLAN\\driver.inf"], ExtractResource(archive, Out));
        Assert.Equal("inf", File.ReadAllText(Path.Combine(Out, "WLAN", "driver.inf")));
    }

    [Fact]
    public void ExtractResource_AnotherTypeOrNumber_IsRefused()
    {
        byte[] archive = Archive(("driver.inf", "inf"u8.ToArray()));

        Assert.Throws<PackageVerificationException>(() => ExtractResource(archive, Out, type: "EXE"));
        Assert.Throws<PackageVerificationException>(() => ExtractResource(archive, Out, number: 102));
    }

    [Fact]
    public void ExtractResource_OneThatRunsPastItsSection_IsRefused()
    {
        byte[] archive = Archive(("driver.inf", "inf"u8.ToArray()));

        Assert.Throws<PackageVerificationException>(() => ExtractResource(archive, Out, claimedSize: archive.Length + 1));
        Assert.Throws<PackageVerificationException>(() => ExtractResource(archive, Out, claimedSize: archive.Length - 1));
        Assert.Throws<PackageVerificationException>(() => ExtractResource("not an archive, but long enough for its header"u8.ToArray(), Out));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Out));
    }

    [Fact]
    public void ExtractResource_AProgramWithoutResources_IsRefused()
    {
        string installer = WriteInstaller(Archive(("driver.inf", "inf"u8.ToArray())));
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Throws<PackageVerificationException>(() => SelfExtractingArchive.ExtractResource(stream, "ZIP", 103, Out, CancellationToken.None));
    }

    private IReadOnlyList<string> ExtractResource(byte[] archive, string target, string type = "ZIP", int number = 103, int? claimedSize = null)
    {
        byte[] resources = TestPe.Resource("ZIP", 103, archive, TestPe.AddressOf(1), claimedSize);
        string installer = Path.Combine(_dir, $"asus-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(installer, TestPe.Build([(".text", new byte[64]), (".rsrc", resources)]));
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SelfExtractingArchive.ExtractResource(stream, type, number, target, CancellationToken.None);
    }

    private static IReadOnlyList<string> Extract(string installer, IReadOnlyCollection<string> folders, string target)
    {
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SelfExtractingArchive.ExtractFolders(stream, folders, target, CancellationToken.None);
    }

    private static IReadOnlyList<string> ExtractAll(string installer, string target)
    {
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SelfExtractingArchive.ExtractAll(stream, target, CancellationToken.None);
    }

    /// <summary>
    /// A ZIP archive whose offsets count from <paramref name="placedAt"/> bytes before it, as if written after that
    /// many bytes of other data (older Dell packages: the PE part before the archive).
    /// </summary>
    private static byte[] Zip(int placedAt, params (string Name, byte[] Data)[] files) => Zip(placedAt, 0, files);

    private static byte[] Zip(int placedAt, int externalAttributes, params (string Name, byte[] Data)[] files)
    {
        using var output = new MemoryStream();
        output.Write(new byte[placedAt]);
        using (var zip = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = externalAttributes;
                using var stream = entry.Open();
                stream.Write(data);
            }
        }

        return output.ToArray()[placedAt..];
    }

    private static void AssertRefused(string installer)
    {
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<PackageVerificationException>(() => SelfExtractingArchive.Locate(stream.SafeFileHandle));
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
    }

    /// <summary>A 7z archive (LZMA2, not solid) with the given names as they are, including unsafe ones.</summary>
    private static byte[] Archive(params (string Name, byte[] Data)[] files)
    {
        using var output = new MemoryStream();
        using (var writer = new SevenZipWriter(output, new SevenZipWriterOptions(CompressionType.LZMA2)))
        {
            foreach (var (name, data) in files)
            {
                using var source = new MemoryStream(data);
                writer.Write(name, source, null);
            }
        }

        return output.ToArray();
    }

    /// <summary>A minimal installer around <paramref name="archive"/> (see <see cref="TestPe.Write"/>).</summary>
    private string WriteInstaller(byte[] archive, int gap = 0, bool signed = true, int certificateOffsetFromArchiveEnd = 0) =>
        TestPe.Write(_dir, archive, gap, signed, certificateOffsetFromArchiveEnd);
}
