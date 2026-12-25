using System.Security.Cryptography.X509Certificates;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// The vendor signer pins against the real certificate chains of the installers (public certificates only, read from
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

    [Theory]
    [InlineData("nvidia")]
    [InlineData("amd")]
    public void RealInstallerChain_FitsItsVendor(string vendor)
    {
        var chain = Chain(vendor);
        var signer = vendor == "nvidia" ? ExpectedSigner.Nvidia : ExpectedSigner.Amd;

        Assert.Null(signer.Mismatch(chain));
    }

    [Fact]
    public void Nvidia_ChainThroughTheCrossCertificate_Fits()
    {
        // The chain WinVerifyTrust built for the 621.40 installer on the dev PC (2026-11-30).
        var chain = Chain("nvidia");
        X509Certificate2[] crossSigned = [chain[0], chain[1], Load("nvidia-crossroot"), Load("nvidia-oldroot")];

        Assert.Null(ExpectedSigner.Nvidia.Mismatch(crossSigned));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(crossSigned));
    }

    [Fact]
    public void Amd_ChainThroughTheCrossCertificate_Fits_ButOnlyToTheRootWindowsStillTrusts()
    {
        // Sectigo's file with the R46 root, which AMD's issuer certificate points to, holds two cross-certificates (2026-12-22).
        var chain = Chain("amd");
        X509Certificate2[] userTrust = [chain[0], chain[1], Load("amd-crossroot"), Load("amd-oldroot")];
        X509Certificate2[] aaa = [chain[0], chain[1], Load("amd-aaacrossroot"), Load("amd-aaaroot")];

        Assert.Null(ExpectedSigner.Amd.Mismatch(userTrust));
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(userTrust));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(aaa));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(userTrust[..3]));
    }

    [Fact]
    public void Microsoft_OwnProgramsChain_Fits_AndIsNotTheOneOfDrivers()
    {
        var chain = Chain("microsoft");

        Assert.Null(ExpectedSigner.Microsoft.Mismatch(chain));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(chain));
        Assert.NotNull(ExpectedSigner.Microsoft.Mismatch(Chain("amd")));
    }

    [Fact]
    public void EachVendorRefusesTheOthersInstaller()
    {
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(Chain("amd")));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(Chain("nvidia")));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Chain("nvidia")));
    }

    [Fact]
    public void Dell_CatalogChain_Fits()
    {
        // XPS 13 9340 platform catalog, 2026-12-02.
        var dell = Chain("dell");

        Assert.Null(ExpectedSigner.Dell.Mismatch(dell));
        Assert.NotNull(ExpectedSigner.DellLegacy.Mismatch(dell));
        Assert.NotNull(ExpectedSigner.Nvidia.Mismatch(dell));
    }

    [Fact]
    public void Dell_OlderPackageChain_FitsOnlyTheLegacySigner()
    {
        // Goodix fingerprint driver HRXRJ (2023): Dell Inc under Entrust, four certificates.
        X509Certificate2[] legacy = [Load("dellinc-leaf"), Load("dellinc-ca"), Load("dellinc-crossca"), Load("dellinc-root")];

        Assert.Null(ExpectedSigner.DellLegacy.Mismatch(legacy));
        Assert.NotNull(ExpectedSigner.Dell.Mismatch(legacy));
        Assert.Null(ExpectedSigner.MismatchAll([ExpectedSigner.Dell, ExpectedSigner.DellLegacy], legacy));
        Assert.NotNull(ExpectedSigner.MismatchAll([ExpectedSigner.Dell], legacy));
    }

    [Fact]
    public void Hp_CatalogAndSoftPaqChains_Fit()
    {
        // platformList.cab and SoftPaq sp144427, 2026-12-01: the same CA, the SoftPaq leaf adds OU "HP Cybersecurity".
        var catalog = Chain("hp");
        X509Certificate2[] softPaq = [Load("hpsoftpaq-leaf"), catalog[1], catalog[2]];

        Assert.Null(ExpectedSigner.Hp.Mismatch(catalog));
        Assert.Null(ExpectedSigner.Hp.Mismatch(softPaq));
        Assert.NotNull(ExpectedSigner.Dell.Mismatch(catalog));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(Chain("dell")));
    }

    [Theory]
    [InlineData("lenovo")]
    [InlineData("lenovo2021")]
    public void Lenovo_PackageChains_Fit(string name)
    {
        // nz8w827w (2026, DigiCert Trusted Root G4) and n32li04w (2021, DigiCert Assured ID Root CA), 2026-12-04.
        var chain = Chain(name);

        Assert.Null(ExpectedSigner.Lenovo.Mismatch(chain));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(chain));
        Assert.NotNull(ExpectedSigner.Lenovo.Mismatch(Chain("hp")));
    }

    [Fact]
    public void Asus_PackageChain_Fits()
    {
        // Intel Bluetooth 24.70.0.4 from dlcdnets.asus.com, 2026-12-25.
        var asus = Chain("asus");

        Assert.Null(ExpectedSigner.Asus.Mismatch(asus));
        Assert.NotNull(ExpectedSigner.Hp.Mismatch(asus));
        Assert.NotNull(ExpectedSigner.Asus.Mismatch(Chain("hp")));
    }

    [Fact]
    public void Intel_PackageChain_Fits_AlsoThroughTheCrossCertificate()
    {
        // Bluetooth 24.90.0 from downloadmirror.intel.com, 2026-12-25. Its root is the one AMD's certificate has.
        var intel = Chain("intel");

        Assert.Null(ExpectedSigner.Intel.Mismatch(intel));
        Assert.Null(ExpectedSigner.Intel.Mismatch([intel[0], intel[1], Load("amd-crossroot"), Load("amd-oldroot")]));
        Assert.NotNull(ExpectedSigner.Amd.Mismatch(intel));
        Assert.NotNull(ExpectedSigner.Intel.Mismatch(Chain("amd")));
    }

    [Fact]
    public void RightLeafUnderAnotherRoot_IsRefused()
    {
        var nvidia = Chain("nvidia");
        var amd = Chain("amd");

        Assert.Contains("expected root", ExpectedSigner.Nvidia.Mismatch([nvidia[0], nvidia[1], amd[2]]), StringComparison.Ordinal);
    }
}
