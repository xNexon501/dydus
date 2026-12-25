using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dydus.Windows.Trust;

/// <summary>
/// Who must have signed a package for a source. WinVerifyTrust only says "some trusted CA vouches for this signer";
/// this pins the signer: exact common name and organization of the leaf, a required extended key usage on the leaf,
/// and the chain's root by thumbprint.
/// </summary>
/// <param name="CommonName">Leaf CN, compared exactly.</param>
/// <param name="Organization">Leaf O, compared exactly.</param>
/// <param name="RequiredEku">OID that must be in the leaf's extended key usage.</param>
/// <param name="RootThumbprints">SHA-1 thumbprints (hex) of the roots the chain may end in.</param>
public sealed record ExpectedSigner(string CommonName, string Organization, string RequiredEku, IReadOnlySet<string> RootThumbprints)
{
    /// <summary>
    /// Microsoft's WHQL signature on driver packages from the Microsoft Update Catalog and Windows Update. Seen live on
    /// the Intel DAL 1.46 package (2026-11-29): leaf "Microsoft Windows Hardware Compatibility Publisher" with EKU
    /// 1.3.6.1.4.1.311.10.3.5 (Windows Hardware Driver Verification), issued by "Microsoft Windows Third Party
    /// Component CA 2012", root "Microsoft Root Certificate Authority 2010". Another root is added only after seeing
    /// it on a real package.
    /// </summary>
    public static ExpectedSigner MicrosoftWhql { get; } = new(
        "Microsoft Windows Hardware Compatibility Publisher",
        "Microsoft Corporation",
        "1.3.6.1.4.1.311.10.3.5",
        new HashSet<string>(["3B1EFD3A66EA28B16697394703A72CA340A05BD5"], StringComparer.OrdinalIgnoreCase));

    /// <summary>Extended key usage "Code Signing" (RFC 5280), on every vendor installer's leaf certificate.</summary>
    public const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";

    /// <summary>
    /// NVIDIA's standalone driver installers. Seen on 621.40 desktop (us.download.nvidia.com, 2026-11-30): leaf
    /// "NVIDIA Corporation" (O "NVIDIA Corporation", valid to 2028-07), issued by "DigiCert Trusted G4 Code Signing RSA4096
    /// SHA384 2021 CA1", root "DigiCert Trusted Root G4". WHY two roots: on the dev PC WinVerifyTrust built the chain
    /// through DigiCert's cross-certificate for Trusted Root G4 and ended in the older "DigiCert Assured ID Root CA";
    /// which of the two Windows picks depends on the certificates the machine has seen, so both are accepted.
    /// </summary>
    public static ExpectedSigner Nvidia { get; } = new(
        "NVIDIA Corporation",
        "NVIDIA Corporation",
        CodeSigningEku,
        new HashSet<string>(
            [
                "DDFB16CD4931C973A2037D3FC83A4D7D775D05E4", // DigiCert Trusted Root G4
                "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// AMD Software (Adrenalin) installers. Seen on 26.11.2 "-a.exe" (drivers.amd.com, 2026-11-30): leaf "Advanced
    /// Micro Devices" (O "Advanced Micro Devices", valid to 2027-04), issued by "Sectigo Public Code Signing CA R36",
    /// root "Sectigo Public Code Signing Root R46". WHY the second root: the issuer's certificate points to a file of Sectigo's
    /// that also holds the R46 root cross-signed by "USERTrust RSA Certification Authority" (seen 2026-12-22), and which of the
    /// two Windows picks depends on the certificates the machine has seen. WHY not the third one in that file, "AAA Certificate
    /// Services": it is no longer in Microsoft's root program (list of 2026-11-07), so Windows does not trust a chain that ends
    /// there. When AMD's next certificate chains to another root, this check refuses the package until that root is seen and
    /// added here.
    /// </summary>
    public static ExpectedSigner Amd { get; } = new(
        "Advanced Micro Devices",
        "Advanced Micro Devices",
        CodeSigningEku,
        new HashSet<string>(
            [
                "CCBBF9E1485AF63CE47ABF8E9E648C2504FC319D", // Sectigo Public Code Signing Root R46
                "2B8F1B57330DBBA2D07A6C51F70EE90DDAB9AD8E", // USERTrust RSA Certification Authority
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Microsoft's own programs. Seen on the Visual C++ runtime 14.38.33135 in the installer of AMD Software (2026-12-23): leaf
    /// "Microsoft Corporation", issued by "Microsoft Code Signing PCA 2011", root "Microsoft Root Certificate Authority 2011".
    /// </summary>
    public static ExpectedSigner Microsoft { get; } = new(
        "Microsoft Corporation",
        "Microsoft Corporation",
        CodeSigningEku,
        new HashSet<string>(["8F43288AD272F3103B6FB1428485EA3014C0BCFE"], StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Dell's catalogs and its current Dell Update Packages. Seen on CatalogIndexPC.cab, the XPS 13 9340 catalog and two
    /// 2026 packages (downloads.dell.com, 2026-12-02): leaf "Dell Technologies Inc." (OU "DUP Client Creation
    /// Service"), issued by "DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA1", root "DigiCert Trusted Root G4".
    /// WHY the second root: the same DigiCert chain as NVIDIA's, which Windows may build through the cross-certificate
    /// to "DigiCert Assured ID Root CA".
    /// </summary>
    public static ExpectedSigner Dell { get; } = new(
        "Dell Technologies Inc.",
        "Dell Technologies Inc.",
        CodeSigningEku,
        new HashSet<string>(
            [
                "DDFB16CD4931C973A2037D3FC83A4D7D775D05E4", // DigiCert Trusted Root G4
                "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Older Dell Update Packages, still listed in Dell's catalogs. Seen on the Goodix fingerprint driver HRXRJ (2023):
    /// leaf "Dell Inc" (OU "DUP Client Creation Service", expired 2024-09, the signature is timestamped), issued by
    /// "Entrust Code Signing CA - OVCS2" under "Entrust Code Signing Root Certification Authority - CSBR1", root
    /// "Entrust Root Certification Authority - G2". Never used for the catalogs.
    /// </summary>
    public static ExpectedSigner DellLegacy { get; } = new(
        "Dell Inc",
        "Dell Inc",
        CodeSigningEku,
        new HashSet<string>(["8CF427FD790C3AD166068DE81E57EFBB932272D4"], StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// HP's reference files and SoftPaqs. Seen on platformList.cab and the EliteBook 840 G8 reference (hpia.hpcloud.hp.com)
    /// and SoftPaq sp144427 (ftp.hp.com), 2026-12-01: leaf "HP Inc." (the SoftPaq's with OU "HP Cybersecurity"), issued
    /// by "DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA1", root "DigiCert Trusted Root G4". WHY the second
    /// root: the same DigiCert chain as Dell's, which Windows may build through the cross-certificate to "DigiCert
    /// Assured ID Root CA".
    /// </summary>
    public static ExpectedSigner Hp { get; } = new(
        "HP Inc.",
        "HP Inc.",
        CodeSigningEku,
        new HashSet<string>(
            [
                "DDFB16CD4931C973A2037D3FC83A4D7D775D05E4", // DigiCert Trusted Root G4
                "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Lenovo's driver packages (download.lenovo.com/pccbbs). Seen 2026-12-04 on nz8w827w and n3gg209p (2026): leaf
    /// "Lenovo" (O "Lenovo", OU "G10"), issued by "DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA1", root
    /// "DigiCert Trusted Root G4"; and on n32li04w (2021, still in the catalogs): the same leaf name, issued by
    /// "DigiCert SHA2 Assured ID Code Signing CA", root "DigiCert Assured ID Root CA". Both roots are accepted (the
    /// second is also where Windows may build the G4 chain through DigiCert's cross-certificate).
    /// </summary>
    public static ExpectedSigner Lenovo { get; } = new(
        "Lenovo",
        "Lenovo",
        CodeSigningEku,
        new HashSet<string>(
            [
                "DDFB16CD4931C973A2037D3FC83A4D7D775D05E4", // DigiCert Trusted Root G4
                "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// ASUS' driver packages (dlcdnets.asus.com). Seen 2026-12-25 on packages of 2022 and 2026: leaf "ASUSTeK COMPUTER INC."
    /// (valid to 2027-04), issued by "DigiCert Trusted G4 Code Signing RSA4096 SHA384 2021 CA1", root "DigiCert Trusted Root G4". WHY
    /// the second root: the same DigiCert chain as Dell's, which Windows may build through the cross-certificate to "DigiCert
    /// Assured ID Root CA".
    /// </summary>
    public static ExpectedSigner Asus { get; } = new(
        "ASUSTeK COMPUTER INC.",
        "ASUSTeK COMPUTER INC.",
        CodeSigningEku,
        new HashSet<string>(
            [
                "DDFB16CD4931C973A2037D3FC83A4D7D775D05E4", // DigiCert Trusted Root G4
                "0563B8630D62D75ABBC8AB1E4BDFB5A899B24D43", // DigiCert Assured ID Root CA
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Intel's Wi-Fi and Bluetooth packages (downloadmirror.intel.com). Seen 2026-12-25 on 24.90.0: leaf "Intel
    /// Corporation" (valid to 2027-05), issued by "Sectigo Public Code Signing CA EV R36", root "Sectigo Public Code Signing
    /// Root R46". WHY the second root: Sectigo's own cross-certificate, as for AMD.
    /// </summary>
    public static ExpectedSigner Intel { get; } = new(
        "Intel Corporation",
        "Intel Corporation",
        CodeSigningEku,
        new HashSet<string>(
            [
                "CCBBF9E1485AF63CE47ABF8E9E648C2504FC319D", // Sectigo Public Code Signing Root R46
                "2B8F1B57330DBBA2D07A6C51F70EE90DDAB9AD8E", // USERTrust RSA Certification Authority
            ],
            StringComparer.OrdinalIgnoreCase));

    /// <summary>Null when <paramref name="chain"/> fits any of <paramref name="signers"/>; otherwise why not (the first signer's reason).</summary>
    public static string? MismatchAll(IReadOnlyList<ExpectedSigner> signers, IReadOnlyList<X509Certificate2> chain)
    {
        ArgumentNullException.ThrowIfNull(signers);
        string? first = null;
        foreach (var signer in signers)
        {
            if (signer.Mismatch(chain) is not { } why)
            {
                return null;
            }

            first ??= why;
        }

        return first ?? "no signer expected";
    }

    /// <summary>Null when <paramref name="chain"/> (leaf first, root last) fits; otherwise why not.</summary>
    public string? Mismatch(IReadOnlyList<X509Certificate2> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count < 2)
        {
            return "no certificate chain";
        }

        var leaf = chain[0];
        string? cn = Attribute(leaf.SubjectName, "2.5.4.3");
        string? org = Attribute(leaf.SubjectName, "2.5.4.10");
        if (cn != CommonName || org != Organization)
        {
            return $"signed by '{leaf.Subject}', expected CN={CommonName}, O={Organization}";
        }

        bool hasEku = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<Oid>())
            .Any(o => o.Value == RequiredEku);
        if (!hasEku)
        {
            return $"signer certificate lacks the usage {RequiredEku}";
        }

        var root = chain[^1];
        if (root.SubjectName.RawData.AsSpan().SequenceEqual(root.IssuerName.RawData) is false || !RootThumbprints.Contains(root.Thumbprint))
        {
            return $"chain ends in '{root.Subject}' ({root.Thumbprint}), not in an expected root";
        }

        return null;
    }

    /// <summary>The single value of an attribute in a distinguished name, or null when absent or repeated.</summary>
    private static string? Attribute(X500DistinguishedName name, string oid)
    {
        var values = name.EnumerateRelativeDistinguishedNames()
            .Where(r => !r.HasMultipleElements && r.GetSingleElementType().Value == oid)
            .Select(r => r.GetSingleElementValue())
            .ToList();
        return values.Count == 1 ? values[0] : null;
    }
}
