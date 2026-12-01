using OpenStreamMS.Services.Sunshine;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SunshineTlsIdentityTests
{
    [Fact]
    public void PinRejectsOtherCertificatesAndExpiredCertificates()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Sunshine", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var other = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
        string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        Assert.True(SunshineTlsIdentity.Matches(cert, pin, now.UtcDateTime));
        Assert.False(SunshineTlsIdentity.Matches(other, pin, now.UtcDateTime));
        Assert.False(SunshineTlsIdentity.Matches(null, pin, now.UtcDateTime));
        Assert.False(SunshineTlsIdentity.Matches(cert, pin, now.AddDays(2).UtcDateTime));
        using var handler = SunshineTlsIdentity.CreateHandler(pin, 47990);
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        using var right = new HttpRequestMessage(HttpMethod.Get, "https://127.0.0.1:47990/api/pin");
        using var wrong = new HttpRequestMessage(HttpMethod.Get, "https://127.0.0.1:47991/api/pin");
        var validate = handler.ServerCertificateCustomValidationCallback!;
        Assert.True(validate(right, cert, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(validate(wrong, cert, null, System.Net.Security.SslPolicyErrors.None));
    }

    [Fact]
    public void ExistingIdentityIsRetainedAndPartialIdentityRejected()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var pin = SunshineTlsIdentity.Prepare(dir);
            Assert.Equal(pin, SunshineTlsIdentity.Prepare(dir));
            File.Delete(Path.Combine(dir, "credentials", "cakey.pem"));
            Assert.Throws<InvalidOperationException>(() => SunshineTlsIdentity.Prepare(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
