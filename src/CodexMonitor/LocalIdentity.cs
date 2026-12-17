using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CodexMonitor;

// A private, single-purpose issuer is created in memory and discarded after signing
// one loopback leaf. No roots are installed in Windows. Only the launched CLI sees the PEM.
internal sealed class LocalIdentity(X509Certificate2 certificate, string root, string accessKey) : IDisposable
{
    internal const string Header = "X-Codex-Monitor";
    internal const string KeyVariable = "CODEX_MONITOR_ACCESS";
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMonitor");
    private static string FileName => Path.Combine(Folder, "identity.bin");
    public X509Certificate2 Certificate { get; } = certificate;
    public string Root { get; } = root;
    public string AccessKey { get; } = accessKey;
    public void Dispose() => Certificate.Dispose();

    private sealed record Data(byte[] Pfx, string Root, string AccessKey);

    internal static LocalIdentity Read()
    {
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(FileName), null, DataProtectionScope.CurrentUser);
        try
        {
            var data = JsonSerializer.Deserialize<Data>(bytes) ?? throw new CryptographicException();
            // Windows Schannel needs a key container for the server handshake. Omitting
            // PersistKeySet lets Windows remove it when the certificate is disposed.
            var leaf = X509CertificateLoader.LoadPkcs12(data.Pfx, null, X509KeyStorageFlags.UserKeySet);
            return new(leaf, data.Root, data.AccessKey);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static LocalIdentity LoadOrCreate()
    {
        if (File.Exists(FileName))
        {
            try
            {
                var identity = Read();
                if (identity.Certificate.NotAfter > DateTime.Now.AddDays(7)) return identity;
                identity.Dispose();
            }
            catch (Exception e) when (e is CryptographicException or JsonException) { }
        }
        Directory.CreateDirectory(Folder);
        var now = DateTimeOffset.UtcNow;
        using var issuerKey = RSA.Create(2048);
        var cr = new CertificateRequest("CN=Codex Monitor Local Issuer", issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        cr.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        cr.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        cr.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(cr.PublicKey, false));
        using var issuer = cr.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = req.Create(issuer, now.AddHours(-6), now.AddDays(360), RandomNumberGenerator.GetBytes(16));
        using var leaf = cert.CopyWithPrivateKey(key);
        var data = new Data(leaf.Export(X509ContentType.Pfx), issuer.ExportCertificatePem(),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        try
        {
            File.WriteAllBytes(FileName + ".new", ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(FileName + ".new", FileName, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return Read();
    }

    public string TrustBundle()
    {
        string? current = Environment.GetEnvironmentVariable("CODEX_CA_CERTIFICATE") ?? Environment.GetEnvironmentVariable("SSL_CERT_FILE");
        string pem = Root + "\n";
        if (!string.IsNullOrWhiteSpace(current))
        {
            var existing = File.ReadAllText(current);
            if (existing.Contains("PRIVATE KEY", StringComparison.Ordinal)) throw new InvalidDataException();
            if (!existing.Contains(Root, StringComparison.Ordinal)) pem += existing;
            else return current;
        }
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pem)))[..16];
        string file = Path.Combine(Folder, $"local-{name}.pem");
        if (!File.Exists(file) || File.ReadAllText(file) != pem)
        {
            var temp = file + "." + Environment.ProcessId;
            File.WriteAllText(temp, pem, new UTF8Encoding(false));
            File.Move(temp, file, true);
        }
        return file;
    }
}
