using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dydus.Windows.Trust;

namespace Dydus.Windows.Tests.Trust;

public sealed class SignatureCheckTests
{
    [Theory]
    [InlineData(unchecked((int)0x800B010E))] // CERT_E_REVOCATION_FAILURE
    [InlineData(unchecked((int)0x80092013))] // CRYPT_E_REVOCATION_OFFLINE
    [InlineData(unchecked((int)0x80092012))] // CRYPT_E_NO_REVOCATION_CHECK
    public void IsRevocationUnavailable_CantCheck_IsTrue(int status) =>
        Assert.True(SignatureCheck.IsRevocationUnavailable(status));

    [Theory]
    [InlineData(0)]
    [InlineData(unchecked((int)0x80092010))] // CRYPT_E_REVOKED: known to be revoked, never retried
    [InlineData(unchecked((int)0x800B0100))] // TRUST_E_NOSIGNATURE
    [InlineData(unchecked((int)0x80096010))] // TRUST_E_BAD_DIGEST
    [InlineData(unchecked((int)0x800B0109))] // CERT_E_UNTRUSTEDROOT
    public void IsRevocationUnavailable_OtherStatus_IsFalse(int status) =>
        Assert.False(SignatureCheck.IsRevocationUnavailable(status));

    [Fact]
    public void Describe_RevocationNotChecked_SaysSo()
    {
        using var cert = SelfSigned();

        var check = new SignatureCheck(0, [cert], RevocationChecked: false);

        Assert.True(check.IsTrusted);
        Assert.Contains("revocation not checked", check.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_Checked_NamesOnlyTheSigner()
    {
        using var cert = SelfSigned();

        string text = new SignatureCheck(0, [cert]).Describe();

        Assert.Equal("signed by CN=Test Signer", text);
    }

    [Fact]
    public void Describe_NotTrusted_GivesTheStatus() =>
        Assert.Equal("not trusted (0x800B010E)", new SignatureCheck(SignatureCheck.RevocationFailure, []).Describe());

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test Signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
