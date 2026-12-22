using System.Buffers.Binary;
using Dydus.Windows.Trust;
using SharpCompress.Compressors.LZMA;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Reading one file out of an NSIS installer. The installers are built here in the layout of AMD's chipset package:
/// a minimal PE file, then NSIS's first header, LZMA properties and one LZMA stream of length-prefixed blocks (the
/// script header first), then a CRC.
/// </summary>
public sealed class NsisArchiveTests : IDisposable
{
    private static readonly byte[] _launcher = [(byte)'M', (byte)'Z', .. "the launcher AMD_Chipset_Drivers"u8];

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    private string Target => Path.Combine(_dir, "out.exe");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ExtractOne_WritesTheOnlyMatchingBlock()
    {
        string installer = Installer(Nsis([.. "script header"u8], [.. "MZ a redistributable"u8], _launcher, new byte[100_000]));

        Assert.True(Extract(installer, IsLauncher));
        Assert.Equal(_launcher, File.ReadAllBytes(Target));
    }

    [Fact]
    public void ExtractOne_NoMatch_IsFalseAndWritesNothing()
    {
        string installer = Installer(Nsis([.. "script header"u8], [.. "MZ a redistributable"u8]));

        Assert.False(Extract(installer, IsLauncher));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void ExtractOne_ScriptHeaderIsNeverTheFile()
    {
        string installer = Installer(Nsis(_launcher, [.. "MZ a redistributable"u8]));

        Assert.False(Extract(installer, IsLauncher));
    }

    [Fact]
    public void ExtractOne_TwoMatches_IsRefused()
    {
        string installer = Installer(Nsis([.. "script header"u8], _launcher, [.. _launcher, 1]));

        var ex = Assert.Throws<PackageVerificationException>(() => Extract(installer, IsLauncher));
        Assert.Contains("More than one", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void ExtractOne_NotNsis_IsRefused()
    {
        byte[] data = Nsis([.. "script header"u8], _launcher);
        data[12] ^= 0xFF;

        Assert.Throws<PackageVerificationException>(() => Extract(Installer(data), IsLauncher));
    }

    [Fact]
    public void ExtractOne_UnknownFlag_IsRefused()
    {
        byte[] data = Nsis([.. "script header"u8], _launcher);
        data[0] = 0x10;

        Assert.Throws<PackageVerificationException>(() => Extract(Installer(data), IsLauncher));
    }

    [Fact]
    public void ExtractOne_DataPastTheSignature_IsRefused()
    {
        byte[] data = Nsis([.. "script header"u8], _launcher);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), data.Length + 1);

        var ex = Assert.Throws<PackageVerificationException>(() => Extract(Installer(data), IsLauncher));
        Assert.Contains("past its signature", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractOne_BlockCutOff_IsRefused()
    {
        // The stream ends inside a block: its length says more than is left.
        string installer = Installer(Nsis(Blocks([.. "script header"u8], _launcher)[..^5]));

        Assert.Throws<PackageVerificationException>(() => Extract(installer, IsLauncher));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void ExtractOne_BrokenStream_IsRefused()
    {
        byte[] data = Nsis([.. "script header"u8], _launcher, new byte[50_000]);
        for (int i = 40; i < data.Length - 8; i += 5)
        {
            data[i] ^= 0x5A;
        }

        Assert.Throws<PackageVerificationException>(() => Extract(Installer(data), IsLauncher));
    }

    [Fact]
    public void ExtractOne_OutputExists_IsAnIOException()
    {
        string installer = Installer(Nsis([.. "script header"u8], _launcher));
        File.WriteAllText(Target, "x");

        // WHY: a local problem must not be reported as a broken vendor package.
        Assert.Throws<IOException>(() => Extract(installer, IsLauncher));
    }

    [Fact]
    public void ExtractStartingWith_WritesEveryMatchingBlock_AlsoOnesTooBigForMemory()
    {
        byte[] big = new byte[NsisArchive.MaxFileBytes + 3];
        "MSI big"u8.CopyTo(big);
        big[^1] = 7;
        string installer = Installer(Nsis([.. "MSI script header"u8], [.. "MSI small"u8], [.. "MS"u8], [], big, [.. "other"u8], [.. "MSI"u8]));

        var files = ExtractStarting(installer);

        Assert.Equal(["0.msi", "1.msi", "2.msi"], files.Select(Path.GetFileName));
        Assert.Equal("MSI small"u8.ToArray(), File.ReadAllBytes(files[0]));
        Assert.True(big.AsSpan().SequenceEqual(File.ReadAllBytes(files[1])));
        Assert.Equal("MSI"u8.ToArray(), File.ReadAllBytes(files[2]));
    }

    [Fact]
    public void ExtractStartingWith_BlockCutOff_IsRefused()
    {
        string installer = Installer(Nsis(Blocks([.. "script header"u8], [.. "MSI small"u8])[..^3]));

        Assert.Throws<PackageVerificationException>(() => ExtractStarting(installer));
    }

    [Fact]
    public void ExtractStartingWith_OutputExists_IsAnIOException()
    {
        string installer = Installer(Nsis([.. "script header"u8], [.. "MSI small"u8]));
        File.WriteAllText(Path.Combine(_dir, "0.msi"), "x");

        Assert.Throws<IOException>(() => ExtractStarting(installer));
    }

    private IReadOnlyList<string> ExtractStarting(string installer)
    {
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        return NsisArchive.ExtractStartingWith(stream, "MSI"u8.ToArray(), _dir, ".msi", CancellationToken.None);
    }

    private static bool IsLauncher(ReadOnlySpan<byte> block) => block.StartsWith("MZ"u8) && block.IndexOf("AMD_Chipset_Drivers"u8) >= 0;

    private bool Extract(string installer, Func<ReadOnlySpan<byte>, bool> matches)
    {
        using var stream = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        return NsisArchive.ExtractOne(stream, matches, Target, CancellationToken.None);
    }

    private string Installer(byte[] nsis) => TestPe.Write(_dir, nsis);

    private static byte[] Nsis(params byte[][] blocks) => Nsis(Blocks(blocks));

    /// <summary>The blocks as NSIS writes them before compressing: each a 4-byte length, then its bytes.</summary>
    private static byte[] Blocks(params byte[][] blocks)
    {
        using var raw = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (byte[] block in blocks)
        {
            BinaryPrimitives.WriteInt32LittleEndian(length, block.Length);
            raw.Write(length);
            raw.Write(block);
        }

        return raw.ToArray();
    }

    /// <summary>First header (no flags), the LZMA properties, the stream with an end marker, a stand-in CRC.</summary>
    private static byte[] Nsis(byte[] raw)
    {
        using var compressed = new MemoryStream();
        byte[] properties;
        using (var lzma = LzmaStream.Create(new LzmaEncoderProperties(eos: true), false, compressed))
        {
            lzma.Write(raw);
            properties = lzma.Properties;
        }

        byte[] data = compressed.ToArray();
        int total = 28 + properties.Length + data.Length + 4;
        byte[] nsis = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(nsis.AsSpan(4), 0xDEADBEEF);
        "NullsoftInst"u8.CopyTo(nsis.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(nsis.AsSpan(20), 13);
        BinaryPrimitives.WriteInt32LittleEndian(nsis.AsSpan(24), total);
        properties.CopyTo(nsis, 28);
        data.CopyTo(nsis, 28 + properties.Length);
        return nsis;
    }
}
