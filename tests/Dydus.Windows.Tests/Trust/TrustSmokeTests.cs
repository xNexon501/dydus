using System.Diagnostics;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// WinVerifyTrust and SetupIterateCabinet against real files that exist on every Windows machine (the .NET runtime's
/// own signed DLLs, packages in the DriverStore) and a CAB built with makecab. Read-only apart from temp folders.
/// </summary>
public sealed class TrustSmokeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void VerifyFile_SignedRuntimeDll_IsTrusted()
    {
        var check = SignatureVerifier.VerifyFile(typeof(object).Assembly.Location);

        Assert.True(check.IsTrusted, check.Describe());
        Assert.Contains("Microsoft Corporation", check.Chain[0].Subject, StringComparison.Ordinal);
        Assert.Equal(check.Chain[^1].Subject, check.Chain[^1].Issuer);
        Assert.Equal(RootTrust.Microsoft, check.Root);
        Assert.Equal(RootTrust.Microsoft, check.TimestampRoot);
    }

    [Fact]
    public void VerifyFile_UnsignedFile_IsNotTrusted()
    {
        string path = Path.Combine(_dir, "plain.txt");
        File.WriteAllText(path, "not signed");

        var check = SignatureVerifier.VerifyFile(path);

        Assert.False(check.IsTrusted);
        Assert.Empty(check.Chain);
    }

    [Fact]
    public void VerifyCatalogMember_DriverStoreInf_IsTrusted_AndATamperedCopyIsNot()
    {
        // Any package in the DriverStore: its INF is a member of its own catalog, signed by Microsoft (WHQL or inbox).
        string repository = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "DriverStore", "FileRepository");
        var package = Directory.EnumerateDirectories(repository)
            .Select(d => (Inf: Directory.EnumerateFiles(d, "*.inf").FirstOrDefault(), Cat: Directory.EnumerateFiles(d, "*.cat").FirstOrDefault()))
            .First(p => p.Inf is not null && p.Cat is not null);

        var check = SignatureVerifier.VerifyCatalogMember(package.Cat!, package.Inf!);
        Assert.True(check.IsTrusted, $"{package.Inf}: {check.Describe()}");
        Assert.Equal(RootTrust.Microsoft, check.Root);

        string tampered = Path.Combine(_dir, Path.GetFileName(package.Inf!));
        File.WriteAllBytes(tampered, [.. File.ReadAllBytes(package.Inf!), (byte)'\n']);
        Assert.False(SignatureVerifier.VerifyCatalogMember(package.Cat!, tampered).IsTrusted);
    }

    [Fact]
    public void VerifySystemFile_DriversThatShipWithWindows_AreTrusted_AndATamperedCopyIsNot()
    {
        // display.inf is what a graphics card goes back to; usbnet.inf names a catalog file that is not next to it
        // (not in every Windows edition).
        string windowsInf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        string[] infs =
        [
            "display.inf",
            .. File.Exists(Path.Combine(windowsInf, "usbnet.inf")) ? ["usbnet.inf"] : Array.Empty<string>(),
            .. DeviceScanner.Scan()
                .Select(d => d.Driver?.InfPath)
                .OfType<string>()
                .Where(i => !i.StartsWith("oem", StringComparison.OrdinalIgnoreCase)),
        ];
        foreach (string inf in infs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string store = DriverBackup.DriverStoreInf(inf);
            var check = SignatureVerifier.VerifySystemFile(store);

            Assert.True(check.IsTrusted, $"{store}: {check.Describe()}");
        }

        string tampered = Path.Combine(_dir, "display.inf");
        File.WriteAllBytes(tampered, [.. File.ReadAllBytes(DriverBackup.DriverStoreInf("display.inf")), (byte)'\n']);
        Assert.False(SignatureVerifier.VerifySystemFile(tampered).IsTrusted);
    }

    [Fact]
    public void Extract_CabBuiltWithMakecab_ExtractsEveryFile()
    {
        string source = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        File.WriteAllText(Path.Combine(source, "a.inf"), "[Version]\r\nSignature=\"$Windows NT$\"\r\n");
        File.WriteAllBytes(Path.Combine(source, "b.sys"), [.. Enumerable.Range(0, 50_000).Select(i => (byte)i)]);
        string cab = MakeCab((Path.Combine(source, "a.inf"), "a.inf"), (Path.Combine(source, "b.sys"), "b.sys"));

        string target = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        var files = CabinetExtractor.Extract(cab, target);

        Assert.Equal(["a.inf", "b.sys"], files);
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, "b.sys")), File.ReadAllBytes(Path.Combine(target, "b.sys")));
    }

    [Fact]
    public void ExtractSome_WritesOnlyTheChosenFiles_AndListsAll()
    {
        string source = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        string inf = Path.Combine(source, "a.inf");
        string sys = Path.Combine(source, "b.sys");
        File.WriteAllText(inf, "[Version]\r\n");
        File.WriteAllBytes(sys, new byte[50_000]);
        string cab = MakeCab((inf, "wifi\\a.inf"), (sys, "wifi\\b.sys"), (sys, "vga\\big.sys"));

        string target = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        var files = CabinetExtractor.ExtractSome(cab, target, f => f.StartsWith("wifi\\", StringComparison.OrdinalIgnoreCase), 1 << 20, TestContext.Current.CancellationToken, out var all);

        Assert.Equal(["wifi\\a.inf", "wifi\\b.sys"], files);
        Assert.Equal(["vga\\big.sys", "wifi\\a.inf", "wifi\\b.sys"], all);
        Assert.False(Directory.Exists(Path.Combine(target, "vga")));
    }

    [Fact]
    public void ExtractSome_LimitCountsOnlyTheChosenFiles()
    {
        string source = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        string sys = Path.Combine(source, "b.sys");
        File.WriteAllBytes(sys, new byte[50_000]);
        string cab = MakeCab((sys, "a.sys"), (sys, "b.sys"));
        string target = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

        Assert.Single(CabinetExtractor.ExtractSome(cab, target, f => f == "a.sys", 60_000, TestContext.Current.CancellationToken, out _));

        string again = Directory.CreateDirectory(Path.Combine(_dir, "out2")).FullName;
        Assert.Throws<PackageVerificationException>(() => CabinetExtractor.ExtractSome(cab, again, _ => true, 60_000, TestContext.Current.CancellationToken, out _));
    }

    [Fact]
    public void ExtractSome_Cancelled_Throws()
    {
        string source = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        string sys = Path.Combine(source, "b.sys");
        File.WriteAllBytes(sys, new byte[1000]);
        string cab = MakeCab((sys, "b.sys"));
        string target = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

        Assert.Throws<OperationCanceledException>(() => CabinetExtractor.ExtractSome(cab, target, _ => true, 1 << 20, new CancellationToken(canceled: true), out _));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public void Extract_FileAndFolderWithTheSameName_IsRefusedWithoutCrashing()
    {
        string source = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        string file = Path.Combine(source, "x.txt");
        File.WriteAllText(file, "x");

        // "a" as a file and as a folder can't both exist. Whichever side notices (SetupAPI or the callback), the
        // result must be a refused package, not a crashed process.
        string cab = MakeCab((file, "a"), (file, "a\\b.inf"));
        string target = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;

        Assert.Throws<PackageVerificationException>(() => CabinetExtractor.Extract(cab, target));
    }

    private string MakeCab(params (string Source, string NameInCab)[] files)
    {
        string cab = Path.Combine(_dir, "pkg.cab");
        string ddf = Path.Combine(_dir, "pkg.ddf");
        File.WriteAllLines(ddf,
        [
            ".OPTION EXPLICIT",
            $".Set CabinetNameTemplate={Path.GetFileName(cab)}",
            $".Set DiskDirectoryTemplate={_dir}",
            ".Set Cabinet=on",
            ".Set Compress=on",
            .. files.Select(f => $"\"{f.Source}\" \"{f.NameInCab}\""),
        ]);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            WorkingDirectory = _dir,
        };
        start.ArgumentList.Add("/F");
        start.ArgumentList.Add(ddf);
        using var makecab = Process.Start(start)!;
        makecab.StandardOutput.ReadToEnd();
        makecab.WaitForExit();
        Assert.Equal(0, makecab.ExitCode);
        return cab;
    }

    [Fact]
    public void Extract_IntoANonEmptyFolder_IsRefused()
    {
        File.WriteAllText(Path.Combine(_dir, "already-here.txt"), "x");

        Assert.Throws<PackageVerificationException>(() => CabinetExtractor.Extract(Path.Combine(_dir, "missing.cab"), _dir));
    }
}
