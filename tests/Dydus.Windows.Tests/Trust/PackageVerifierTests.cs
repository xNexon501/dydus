using Dydus.Core.Inf;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

public sealed class PackageVerifierTests : IDisposable
{
    private static readonly TargetPlatform _platform = new("amd64", 10, 0, 26100);

    private readonly string _folder = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Realtek's audio package 6.0.9982.1 in the Microsoft Update Catalog has 212 INF files.</summary>
    [Fact]
    public void ReadInfs_OneInfPerPcVariant_AreAllRead()
    {
        var infs = PackageVerifier.ReadInfs(_folder, WriteInfs(212), _platform, out var unreadable);

        Assert.Equal(212, infs.Count);
        Assert.Empty(unreadable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(PackageVerifier.MaxInfs + 1)]
    public void ReadInfs_NoneOrTooMany_Throws(int count)
    {
        // The count is checked before any file is read, so the files don't need to exist.
        string[] files = [.. Enumerable.Range(0, count).Select(i => $"driver{i}.inf")];

        var error = Assert.Throws<PackageVerificationException>(() => PackageVerifier.ReadInfs(_folder, files, _platform, out _));

        Assert.Contains($"{count} INF files", error.Message, StringComparison.Ordinal);
    }

    private List<string> WriteInfs(int count)
    {
        var names = new List<string>();
        for (int i = 0; i < count; i++)
        {
            string name = $"driver{i}.inf";
            File.WriteAllText(
                Path.Combine(_folder, name),
                $"""
                [Version]
                Signature="$WINDOWS NT$"
                Class=MEDIA
                ClassGuid={"{4d36e96c-e325-11ce-bfc1-08002be10318}"}
                Provider=Test
                CatalogFile=driver.cat
                DriverVer=01/01/2026,6.0.9982.{i}

                [Manufacturer]
                Test=Models,NTamd64

                [Models.NTamd64]
                Device=Install,HDAUDIO\FUNC_01&VEN_10EC&DEV_{i:X4}

                [Install]
                """);
            names.Add(name);
        }

        return names;
    }
}
