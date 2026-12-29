using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dydus.Windows.Trust;

/// <summary>
/// Who must have signed a package for a source. WinVerifyTrust only says "somebody this PC trusts vouches for this signer"; this says
/// who the signer is: name, organization and country of the leaf, a required extended key usage on it, and who vouches for the root.
/// WHY no certificate is named here, neither the leaf nor its issuer or root: makers change them every few years, and Microsoft
/// advises against it (KB5125813, 2026-08). A program that names one refuses every new driver from the day of the change on.
/// </summary>
/// <param name="CommonName">Leaf CN.</param>
/// <param name="Organization">Leaf O.</param>
/// <param name="Country">
/// Leaf C. WHY: a company of the same name in another country can get a certificate with that name too.
/// </param>
/// <param name="RequiredEku">OID that must be in the leaf's extended key usage.</param>
/// <param name="Root">Who has to vouch for the root of the chain.</param>
public sealed record ExpectedSigner(string CommonName, string Organization, string Country, string RequiredEku, RootTrust Root)
{
    /// <summary>
    /// Microsoft's WHQL signature on driver packages. Seen live on the Intel DAL 1.46 package (2026-11-29): leaf "Microsoft Windows
    /// Hardware Compatibility Publisher" with EKU 1.3.6.1.4.1.311.10.3.5 (Windows Hardware Driver Verification), issued by
    /// "Microsoft Windows Third Party Component CA 2012", root "Microsoft Root Certificate Authority 2010".
    /// </summary>
    public static ExpectedSigner MicrosoftWhql { get; } = new(
        "Microsoft Windows Hardware Compatibility Publisher",
        "Microsoft Corporation",
        "US",
        "1.3.6.1.4.1.311.10.3.5",
        RootTrust.Microsoft);

    /// <summary>Extended key usage "Code Signing" (RFC 5280), on every vendor installer's leaf certificate.</summary>
    public const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";

    /// <summary>NVIDIA's standalone driver installers. Seen on 621.40 desktop (us.download.nvidia.com, 2026-11-30), under DigiCert.</summary>
    public static ExpectedSigner Nvidia { get; } = Company("NVIDIA Corporation");

    /// <summary>
    /// AMD Software (Adrenalin) installers. Seen on 26.11.2 "-a.exe" (drivers.amd.com, 2026-11-30), under Sectigo. WHY two names:
    /// certificates of AMD come with and without the "Inc.".
    /// </summary>
    public static ExpectedSigner Amd { get; } = Company("Advanced Micro Devices") with { OtherName = "Advanced Micro Devices, Inc." };

    /// <summary>
    /// Microsoft's own programs. Seen on the Visual C++ runtime 14.38.33135 in the installer of AMD Software (2026-12-23), root
    /// "Microsoft Root Certificate Authority 2011".
    /// </summary>
    public static ExpectedSigner Microsoft { get; } = Company("Microsoft Corporation") with { Root = RootTrust.Microsoft };

    /// <summary>
    /// Whoever may have signed a cabinet of the Microsoft Update Catalog. WHY two: until about 2018 Microsoft signed the cabinet with
    /// its own name and only the driver's catalog inside with the one for drivers (17 packages of 2010 to 2025 looked at on
    /// 2026-12-29, 7 of them so). Only for the cabinet, the wrapping: the driver in it needs <see cref="MicrosoftWhql"/> either way.
    /// </summary>
    public static IReadOnlyList<ExpectedSigner> CatalogCabinet { get; } = [MicrosoftWhql, Microsoft];

    /// <summary>
    /// Dell's catalogs and its current Dell Update Packages. Seen on CatalogIndexPC.cab, the XPS 13 9340 catalog and two 2026 packages
    /// (downloads.dell.com, 2026-12-02), under DigiCert.
    /// </summary>
    public static ExpectedSigner Dell { get; } = Company("Dell Technologies Inc.");

    /// <summary>
    /// Older Dell Update Packages, still listed in Dell's catalogs. Seen on the Goodix fingerprint driver HRXRJ (2023), under Entrust
    /// (expired 2024-09, the signature is timestamped). Never used for the catalogs.
    /// </summary>
    public static ExpectedSigner DellLegacy { get; } = Company("Dell Inc");

    /// <summary>
    /// HP's reference files and SoftPaqs. Seen on platformList.cab, the EliteBook 840 G8 reference (hpia.hpcloud.hp.com) and SoftPaq
    /// sp144427 (ftp.hp.com), 2026-12-01, under DigiCert.
    /// </summary>
    public static ExpectedSigner Hp { get; } = Company("HP Inc.");

    /// <summary>
    /// Lenovo's driver packages (download.lenovo.com/pccbbs). Seen 2026-12-04 on nz8w827w and n3gg209p (2026) and n32li04w (2021, still
    /// in the catalogs), under DigiCert.
    /// </summary>
    public static ExpectedSigner Lenovo { get; } = Company("Lenovo");

    /// <summary>ASUS' driver packages (dlcdnets.asus.com). Seen 2026-12-25 on packages of 2022 and 2026, under DigiCert.</summary>
    public static ExpectedSigner Asus { get; } = Company("ASUSTeK COMPUTER INC.") with { Country = "TW" };

    /// <summary>Intel's packages (downloadmirror.intel.com). Seen 2026-12-25 on Bluetooth 24.90.0, under Sectigo.</summary>
    public static ExpectedSigner Intel { get; } = Company("Intel Corporation");

    /// <summary>The same company's name in another spelling its certificates have, or null.</summary>
    public string? OtherName { get; init; }

    private static ExpectedSigner Company(string name) => new(name, name, "US", CodeSigningEku, RootTrust.MicrosoftsList);

    /// <summary>Null when <paramref name="check"/> fits any of <paramref name="signers"/>; otherwise why not (the first signer's reason).</summary>
    public static string? MismatchAll(IReadOnlyList<ExpectedSigner> signers, SignatureCheck check)
    {
        ArgumentNullException.ThrowIfNull(signers);
        string? first = null;
        foreach (var signer in signers)
        {
            if (signer.Mismatch(check) is not { } why)
            {
                return null;
            }

            first ??= why;
        }

        return first ?? "no signer expected";
    }

    /// <summary>Null when the signer of <paramref name="check"/> (its chain leaf first, root last) fits; otherwise why not.</summary>
    public string? Mismatch(SignatureCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var chain = check.Chain;
        if (!check.IsTrusted || chain.Count < 2)
        {
            return "no certificate chain";
        }

        var leaf = chain[0];
        string? cn = Attribute(leaf.SubjectName, "2.5.4.3");
        string? org = Attribute(leaf.SubjectName, "2.5.4.10");
        if (!IsName(cn, CommonName) || !IsName(org, Organization) || Attribute(leaf.SubjectName, "2.5.4.6") != Country)
        {
            return $"signed by '{leaf.Subject}', expected CN={CommonName}, O={Organization}, C={Country}";
        }

        bool hasEku = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<Oid>())
            .Any(o => o.Value == RequiredEku);
        if (!hasEku)
        {
            return $"signer certificate lacks the usage {RequiredEku}";
        }

        var root = chain[^1];
        if (root.SubjectName.RawData.AsSpan().SequenceEqual(root.IssuerName.RawData) is false || check.Root < Root)
        {
            return $"chain ends in '{root.Subject}' ({root.Thumbprint}), {(Root == RootTrust.Microsoft ? "which is not Microsoft's" : "which is not on Microsoft's list of certificate authorities")}";
        }

        // WHY: a signature with a time stamp outlives its certificate, so who can make up the time can use a certificate that was
        // stolen and has expired since (two of NVIDIA's, 2022). Windows accepts a time stamp from an authority the user added.
        return check.TimestampRoot is RootTrust.ThisPcOnly ? "the time stamp of its signature is from an authority only this PC trusts" : null;
    }

    private bool IsName(string? name, string expected) => name is not null && (name == expected || name == OtherName);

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
