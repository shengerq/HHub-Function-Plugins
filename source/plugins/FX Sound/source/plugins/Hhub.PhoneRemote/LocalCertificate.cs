using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Hhub.PhoneRemote;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class LocalCertificate
{
    public const string TrustFileName = "Hhub-Phone-Remote.cer";
    private sealed record Identity(string Host, byte[] Trust, byte[] ProtectedServer);

    public static X509Certificate2 Open(string folder, string host)
    {
        Directory.CreateDirectory(folder);
        string identityPath = Path.Combine(folder, "local-certificate.json");
        var identity = File.Exists(identityPath) ? JsonSerializer.Deserialize<Identity>(File.ReadAllBytes(identityPath)) : null;
        if (identity?.Host == host)
        {
            var existing = Load(identity);
            if (existing.NotAfter > DateTime.Now.AddDays(1))
            {
                WriteTrustFile(folder, identity.Trust);
                return existing;
            }
            existing.Dispose();
        }

        identity = Generate(host);
        File.WriteAllBytes(identityPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(identity));
        File.Move(identityPath + ".tmp", identityPath, true);
        WriteTrustFile(folder, identity.Trust);
        return Load(identity);
    }

    private static void WriteTrustFile(string folder, byte[] trust)
    {
        string file = Path.Combine(folder, TrustFileName);
        if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(trust))
            File.WriteAllBytes(file, trust);
    }

    private static X509Certificate2 Load(Identity identity)
    {
        byte[] pfx = ProtectedData.Unprotect(identity.ProtectedServer, null, DataProtectionScope.CurrentUser);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static Identity Generate(string host)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest($"CN=Hhub Phone Remote {Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}",
            rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        // The root key is used once to sign the server certificate and is never saved.
        using var root = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(366));

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=Hhub Phone Remote", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var address)) names.AddIpAddress(address);
        else names.AddDnsName(host);
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var issued = serverRequest.Create(root, now.AddMinutes(-5), now.AddDays(365), RandomNumberGenerator.GetBytes(16));
        using var server = issued.CopyWithPrivateKey(serverKey);
        byte[] pfx = server.Export(X509ContentType.Pkcs12);
        try { return new(host, root.RawData, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}
