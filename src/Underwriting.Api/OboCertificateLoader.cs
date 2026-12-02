using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;

namespace Underwriting.Api;

public static class OboCertificateLoader
{
    public static async Task<X509Certificate2> LoadAsync(
        PocSettings settings,
        TokenCredential credential,
        bool allowLocalCertificate,
        CancellationToken cancellationToken = default)
    {
        settings.Validate();

        X509Certificate2 certificate;
        if (settings.UsesKeyVaultCertificate)
        {
            var secretClient = new SecretClient(new Uri(settings.CertificateVaultUri), credential);
            var response = await secretClient.GetSecretAsync(
                settings.CertificateSecretName,
                settings.CertificateSecretVersion,
                cancellationToken);
            var secret = response.Value;
            if (!string.Equals(
                    secret.Properties.ContentType,
                    "application/x-pkcs12",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The Key Vault certificate secret is not a PKCS#12 certificate.");

            byte[] pkcs12;
            try
            {
                pkcs12 = Convert.FromBase64String(secret.Value);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("The Key Vault certificate secret is not valid base64 PKCS#12 data.");
            }

            try
            {
                certificate = X509CertificateLoader.LoadPkcs12(
                    pkcs12, null, X509KeyStorageFlags.EphemeralKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }
        else
        {
            if (!allowLocalCertificate)
                throw new InvalidOperationException("A Key Vault certificate is required outside Development.");

            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            var certificates = store.Certificates.Find(
                X509FindType.FindByThumbprint, settings.CertificateThumbprint, false);
            certificate = certificates.Count == 1
                ? new X509Certificate2(certificates[0])
                : throw new InvalidOperationException(
                    "The configured local certificate is unavailable or ambiguous.");
        }

        var now = DateTime.UtcNow;
        if (!certificate.HasPrivateKey ||
            certificate.NotBefore.ToUniversalTime() > now ||
            certificate.NotAfter.ToUniversalTime() <= now)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                "The configured OBO certificate private key is unavailable, not yet valid, or expired.");
        }

        return certificate;
    }
}
