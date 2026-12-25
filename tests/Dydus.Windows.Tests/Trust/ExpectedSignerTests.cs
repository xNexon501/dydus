using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

public sealed class ExpectedSignerTests : IDisposable
{
    private const string WhqlEku = "1.3.6.1.4.1.311.10.3.5";
    private const string Whql = "CN=Microsoft Windows Hardware Compatibility Publisher, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";

    private readonly X509Certificate2 _root = SelfSigned("CN=Test Root");

    public void Dispose() => _root.Dispose();

    private static SignatureCheck Signed(params X509Certificate2[] chain) => new(0, chain) { Root = RootTrust.Microsoft };

    private static X509Certificate2 SelfSigned(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private X509Certificate2 Leaf(string subject, params string[] ekus)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (ekus.Length > 0)
        {
            var oids = new OidCollection();
            foreach (string eku in ekus)
            {
                oids.Add(new Oid(eku));
            }

            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, false));
        }

        return request.Create(_root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMonths(1), [1, 2, 3, 4]);
    }

    [Fact]
    public void WhqlSignerUnderMicrosoftsRoot_Fits()
    {
        using var leaf = Leaf(Whql, WhqlEku);

        Assert.Null(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf, _root)));
    }

    [Theory]
    [InlineData("CN=Microsoft Windows Hardware Compatibility Publisher Evil, O=Microsoft Corporation, C=US")]
    [InlineData("CN=Microsoft Windows Hardware Compatibility Publisher, O=Evil Corp, C=US")]
    [InlineData("CN=Microsoft Windows Hardware Compatibility Publisher, O=Evil Corp, O=Microsoft Corporation, C=US")]
    [InlineData("CN=Intel Corporation, O=Intel Corporation, C=US")]
    public void OtherSubject_DoesNotFit(string subject)
    {
        using var leaf = Leaf(subject, WhqlEku);

        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf, _root)));
    }

    [Fact]
    public void LeafWithoutWhqlUsage_DoesNotFit()
    {
        using var leaf = Leaf(Whql, ExpectedSigner.CodeSigningEku);

        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf, _root)));
    }

    [Theory]
    [InlineData(RootTrust.ThisPcOnly)]
    [InlineData(RootTrust.MicrosoftsList)]
    public void RootThatIsNotMicrosofts_DoesNotFit(RootTrust root)
    {
        using var leaf = Leaf(Whql, WhqlEku);

        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf, _root) with { Root = root }));
    }

    [Fact]
    public void ChainNotEndingInASelfSignedRoot_DoesNotFit()
    {
        using var leaf = Leaf(Whql, WhqlEku);

        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf, leaf)));
        Assert.NotNull(ExpectedSigner.MicrosoftWhql.Mismatch(Signed(leaf)));
    }

    [Theory]
    [InlineData("CN=Advanced Micro Devices, O=Advanced Micro Devices, C=US", true)]
    [InlineData("CN=\"Advanced Micro Devices, Inc.\", O=\"Advanced Micro Devices, Inc.\", C=US", true)]
    [InlineData("CN=Advanced Micro Devices, O=Advanced Micro Devices, C=PL", false)]
    [InlineData("CN=Advanced Micro Devices, O=Advanced Micro Devices", false)]
    [InlineData("CN=Advanced Micro Devices Ltd, O=Advanced Micro Devices Ltd, C=US", false)]
    [InlineData("CN=advanced micro devices, O=advanced micro devices, C=US", false)]
    public void Maker_IsNamedWithItsCountry(string subject, bool fits)
    {
        using var leaf = Leaf(subject, ExpectedSigner.CodeSigningEku);

        Assert.Equal(fits, ExpectedSigner.Amd.Mismatch(Signed(leaf, _root) with { Root = RootTrust.MicrosoftsList }) is null);
    }
}
