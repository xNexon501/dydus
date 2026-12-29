using System.Security.Cryptography.X509Certificates;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// The expected signers against the real certificate chains of the installers (public certificates only, read from
/// the installers' Authenticode signatures on 2026-11-30, in <c>tests/fixtures/signers/</c>).
/// </summary>
public sealed class VendorSignerTests
{
    private static readonly Lazy<string> _dir = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dydus.slnx")))
        {
            root = root.Parent;
        }

        return Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Repo root not found."), "tests", "fixtures", "signers");
    });

    private static readonly string[] _parts = ["leaf", "ca", "root"];

    private static X509Certificate2 Load(string name) => X509CertificateLoader.LoadCertificateFromFile(Path.Combine(_dir.Value, $"{name}.cer"));

    private static X509Certificate2[] Chain(string vendor) => [.. _parts.Select(part => Load($"{vendor}-{part}"))];

    /// <summary>What <see cref="SignatureVerifier"/> says of the chain: the roots of the recorded ones are on Microsoft's list, one is not any more.</summary>
    private static SignatureCheck Signed(IReadOnlyList<X509Certificate2> chain) => new(0, chain)
    {
        Root = chain[^1].Subject.Contains("CN=Microsoft Root", StringComparison.Ordinal) ? RootTrust.Microsoft
            : chain[^1].Subject.Contains("AAA Certificate Services", StringComparison.Ordinal) ? RootTrust.ThisPcOnly
            : RootTrust.MicrosoftsList,
    };

    [Theory]
    [InlineData("nvidia")]
    [InlineData("amd")]
    public void RealInstallerChain_FitsItsVendor(string vendor)
    {
        var chain = Chain(vendor);
        var signer = vendor == "nvidia" ? ExpectedSigner.Nvidia : ExpectedSigner.Amd;

        Assert.Null(signer.Mismatch(Signed(chain)));
    }

    [Fact]
    public void Nvidia_ChainThroughTheCrossCertificate_Fits()
    {
        // The chain WinVerifyTrust built for the 621.40 installer on the dev PC (2026-11-30).
        var chain = Chain("nvidia");
        X509Certificate2[] crossSigned = [chain[0], chain[1], Load("nvidia-crossroot"), Load("nvidia-oldroot")];

        Assert.Null(ExpectedSigner.Nvidia.Mismatch(Signed(crossSigned)));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Signed(crossSigned)));
    }

    [Fact]
    public void Amd_ChainThroughTheCrossCertificate_Fits_ButOnlyToTheRootWindowsStillTrusts()
    {
        // Sectigo's file with the R46 root, which AMD's issuer certificate points to, holds two cross-certificates (2026-12-22).
        var chain = Chain("amd");
        X509Certificate2[] userTrust = [chain[0], chain[1], Load("amd-crossroot"), Load("amd-oldroot")];
        X509Certificate2[] aaa = [chain[0], chain[1], Load("amd-aaacrossroot"), Load("amd-aaaroot")];

        Assert.Null(ExpectedSigner.Amd.Mismatch(Signed(userTrust)));
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(Signed(userTrust)));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Signed(aaa)));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Signed(userTrust[..3])));
    }

    [Fact]
    public void Microsoft_OwnProgramsChain_Fits_AndIsNotTheOneOfDrivers()
    {
        var chain = Chain("microsoft");

        Assert.Null(ExpectedSigner.Microsoft.Mismatch(Signed(chain)));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(chain)));
        Assert.NotNull(ExpectedSigner.Microsoft.Mismatch(Signed(Chain("amd"))));
    }

    [Fact]
    public void CatalogCabinet_FromBefore2019_IsMicrosoftsOwn_ButItsDriverIsNot()
    {
        // The cabinet of Intel's chipset driver 10.1.5.1 of 2018 (issue #20), 2026-12-29: root "Microsoft Root Certificate Authority" of 2001.
        var cabinet = Signed(Chain("microsoftcab"));

        Assert.Null(ExpectedSigner.MismatchAll(ExpectedSigner.CatalogCabinet, cabinet));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(cabinet));
    }

    [Fact]
    public void CatalogCabinet_OfAnybodyElse_IsRefused()
    {
        var chain = Chain("microsoftcab");

        Assert.NotNull(ExpectedSigner.MismatchAll(ExpectedSigner.CatalogCabinet, Signed(chain) with { Root = RootTrust.MicrosoftsList }));
        Assert.NotNull(ExpectedSigner.MismatchAll(ExpectedSigner.CatalogCabinet, Signed(Chain("intel"))));
        Assert.NotNull(ExpectedSigner.MismatchAll(ExpectedSigner.CatalogCabinet, Signed(chain) with { Status = unchecked((int)0x80096010) }));
    }

    [Fact]
    public void EachVendorRefusesTheOthersInstaller()
    {
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(Signed(Chain("amd"))));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Signed(Chain("nvidia"))));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(Chain("nvidia"))));
    }

    [Fact]
    public void Dell_CatalogChain_Fits()
    {
        // XPS 13 9340 platform catalog, 2026-12-02.
        var dell = Chain("dell");

        Assert.Null(ExpectedSigner.Dell.Mismatch(Signed(dell)));
        Assert.NotNull(ExpectedSigner.DellLegacy.Mismatch(Signed(dell)));
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(Signed(dell)));
    }

    [Fact]
    public void Dell_OlderPackageChain_FitsOnlyTheLegacySigner()
    {
        // Goodix fingerprint driver HRXRJ (2023): Dell Inc under Entrust, four certificates.
        X509Certificate2[] legacy = [Load("dellinc-leaf"), Load("dellinc-ca"), Load("dellinc-crossca"), Load("dellinc-root")];

        Assert.Null(ExpectedSigner.DellLegacy.Mismatch(Signed(legacy)));
        Assert.NotNull(ExpectedSigner.Dell.Mismatch(Signed(legacy)));
        Assert.Null(ExpectedSigner.MismatchAll([ExpectedSigner.Dell, ExpectedSigner.DellLegacy], Signed(legacy)));
        Assert.NotNull(ExpectedSigner.MismatchAll([ExpectedSigner.Dell], Signed(legacy)));
    }

    [Fact]
    public void Hp_CatalogAndSoftPaqChains_Fit()
    {
        // platformList.cab and SoftPaq sp144427, 2026-12-01: the same CA, the SoftPaq leaf adds OU "HP Cybersecurity".
        var catalog = Chain("hp");
        X509Certificate2[] softPaq = [Load("hpsoftpaq-leaf"), catalog[1], catalog[2]];

        Assert.Null(ExpectedSigner.Hp.Mismatch(Signed(catalog)));
        Assert.Null(ExpectedSigner.Hp.Mismatch(Signed(softPaq)));
        Assert.NotNull(ExpectedSigner.Dell.Mismatch(Signed(catalog)));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(Signed(Chain("dell"))));
    }

    [Theory]
    [InlineData("lenovo")]
    [InlineData("lenovo2021")]
    public void Lenovo_PackageChains_Fit(string name)
    {
        // nz8w827w (2026, DigiCert Trusted Root G4) and n32li04w (2021, DigiCert Assured ID Root CA), 2026-12-04.
        var chain = Chain(name);

        Assert.Null(ExpectedSigner.Lenovo.Mismatch(Signed(chain)));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(Signed(chain)));
        Assert.NotNull(ExpectedSigner.Lenovo.Mismatch(Signed(Chain("hp"))));
    }

    [Fact]
    public void Asus_PackageChain_Fits()
    {
        // Intel Bluetooth 24.70.0.4 from dlcdnets.asus.com, 2026-12-25.
        var asus = Chain("asus");

        Assert.Null(ExpectedSigner.Asus.Mismatch(Signed(asus)));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(Signed(asus)));
        Assert.NotNull(ExpectedSigner.Asus.Mismatch(Signed(Chain("hp"))));
    }

    [Fact]
    public void Intel_PackageChain_Fits_AlsoThroughTheCrossCertificate()
    {
        // Bluetooth 24.90.0 from downloadmirror.intel.com, 2026-12-25. Its root is the one AMD's certificate has.
        var intel = Chain("intel");

        Assert.Null(ExpectedSigner.Intel.Mismatch(Signed(intel)));
        Assert.Null(ExpectedSigner.Intel.Mismatch(Signed([intel[0], intel[1], Load("amd-crossroot"), Load("amd-oldroot")])));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Signed(intel)));
        Assert.NotNull(ExpectedSigner.Intel.Mismatch(Signed(Chain("amd"))));
    }

    [Fact]
    public void RightLeafUnderARootOnlyThisPcTrusts_IsRefused()
    {
        var chain = Chain("nvidia");

        Assert.Contains("Microsoft's list", ExpectedSigner.Nvidia.Mismatch(new SignatureCheck(0, chain) { Root = RootTrust.ThisPcOnly }), StringComparison.Ordinal);
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(new SignatureCheck(0, chain)));
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(new SignatureCheck(SignatureCheck.RevocationFailure, chain) { Root = RootTrust.MicrosoftsList }));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(RootTrust.MicrosoftsList, true)]
    [InlineData(RootTrust.Microsoft, true)]
    [InlineData(RootTrust.ThisPcOnly, false)]
    public void TimeStamp_FromAnAuthorityOnlyThisPcTrusts_IsRefused(RootTrust? stamp, bool fits) =>
        Assert.Equal(fits, ExpectedSigner.Nvidia.Mismatch(Signed(Chain("nvidia")) with { TimestampRoot = stamp }) is null);

    [Fact]
    public void Microsoft_ProgramUnderARootOfSomebodyElse_IsRefused() =>
        Assert.Contains("not Microsoft's", ExpectedSigner.Microsoft.Mismatch(new SignatureCheck(0, Chain("microsoft")) { Root = RootTrust.MicrosoftsList }), StringComparison.Ordinal);

    [Fact]
    public void MakerThatMovedToAnotherCertificateAuthority_StillFits()
    {
        // NVIDIA's certificate as if Sectigo had issued it.
        var nvidia = Chain("nvidia");
        var amd = Chain("amd");

        Assert.Null(ExpectedSigner.Nvidia.Mismatch(Signed([nvidia[0], amd[1], amd[2]])));
    }
}
