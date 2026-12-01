using OpenStreamMS.Core.Helpers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenStreamMS.Services.Sunshine;

/// <summary>Identidad TLS de la instancia, obtenida del disco antes de lanzar Sunshine.</summary>
internal static class SunshineTlsIdentity
{
    // Run under the intended session user, never read a user-controlled private key as SYSTEM.
    internal static string Prepare(string configDir)
    {
        var directory = Path.Combine(configDir, "credentials");
        Directory.CreateDirectory(directory);
        var certPath = Path.Combine(directory, "cacert.pem");
        var keyPath = Path.Combine(directory, "cakey.pem");
        bool hasCert = File.Exists(certPath), hasKey = File.Exists(keyPath);
        if (hasCert != hasKey)
            throw new InvalidOperationException("Incomplete Sunshine TLS identity; restore the certificate and key together.");
        if (!hasCert)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=Sunshine", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
            SecureFile.WriteAllText(keyPath, key.ExportRSAPrivateKeyPem());
            SecureFile.WriteAllText(certPath, generated.ExportCertificatePem());
        }

        // CreateFromPemFile also checks that the certificate and private key match.
        using var cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        if (!IsCurrent(cert, DateTime.UtcNow))
            throw new InvalidOperationException("Sunshine TLS certificate is not currently valid.");
        return cert.GetCertHashString(HashAlgorithmName.SHA256);
    }

    internal static bool IsCurrent(X509Certificate2 cert, DateTime utcNow) =>
        utcNow >= cert.NotBefore.ToUniversalTime() && utcNow <= cert.NotAfter.ToUniversalTime();

    internal static bool Matches(X509Certificate2? cert, string pin, DateTime utcNow) =>
        cert is not null && IsCurrent(cert, utcNow) &&
        string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase);

    internal static HttpClientHandler CreateHandler(string pin, int port) => new()
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
            request.RequestUri is { Scheme: "https", Host: "127.0.0.1" } uri && uri.Port == port &&
            Matches(cert, pin, DateTime.UtcNow),
    };
}
