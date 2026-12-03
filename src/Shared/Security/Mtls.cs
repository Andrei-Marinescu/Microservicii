using System.Security.Cryptography.X509Certificates;

namespace Shop.Shared.Security;

public sealed class MtlsOptions
{
    /// <summary>Certificatul autorității de certificare interne.</summary>
    public string CaCertPath { get; set; } = "/certs/ca.crt";

    /// <summary>Certificatul propriu al serviciului (PEM).</summary>
    public string CertPath { get; set; } = string.Empty;

    /// <summary>Cheia privată a certificatului propriu (PEM).</summary>
    public string KeyPath { get; set; } = string.Empty;

    /// <summary>Pe server: numele (CN) serviciilor care au voie să apeleze.</summary>
    public string[] AllowedClients { get; set; } = [];
}

/// <summary>
/// Funcții pentru TLS reciproc (mTLS): ambele părți prezintă certificate emise de autoritatea internă,
/// iar fiecare verifică lanțul de încredere al celeilalte.
/// </summary>
public static class Mtls
{
    public static X509Certificate2 LoadCertificate(string certPath, string keyPath)
    {
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        // Re-exportul în PKCS#12 dă o cheie privată utilizabilă de SslStream pe toate platformele.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    public static X509Certificate2 LoadCa(string caPath) => X509CertificateLoader.LoadCertificateFromFile(caPath);

    /// <summary>Verifică faptul că certificatul a fost emis de autoritatea internă și este valid.</summary>
    public static bool ValidateChain(X509Certificate2? certificate, X509Certificate2 trustedCa)
    {
        if (certificate is null)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate);
    }

    /// <summary>Verifică dacă serviciul care apelează (numele din certificat) are voie să apeleze.</summary>
    public static bool IsAllowedClient(X509Certificate2? certificate, IReadOnlyCollection<string> allowedClients)
    {
        if (certificate is null)
        {
            return false;
        }

        if (allowedClients.Count == 0)
        {
            return true;
        }

        var name = certificate.GetNameInfo(X509NameType.SimpleName, false);
        return allowedClients.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
