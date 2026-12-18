using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Msmt.Gateway.Certificates;

/// <summary>
/// Generates a demo certificate authority and per-node RSA certificates as PEM files. For local demos and tests only:
/// private keys are written unencrypted.
/// </summary>
public static class DevCertificateGenerator
{
    private const int KeySizeBits = 3072; // Msmt.Core accepts RSA keys only, of at least 2048 bits.

    /// <summary>
    /// Writes <c>ca.pem</c>/<c>ca.key</c>, <c>&lt;node&gt;.pem</c>/<c>&lt;node&gt;.key</c> and a fresh CRL
    /// <c>ca.crl.pem</c> (valid one year; CRLs are read at startup) into <paramref name="directory"/>. Existing certificates are kept
    /// unless <paramref name="force"/> is set or the CA itself had to be created.
    /// </summary>
    /// <param name="revoke">Node names whose certificates the CRL lists as revoked.</param>
    public static void Generate(string directory, IEnumerable<string> nodeNames, bool force, IEnumerable<string>? revoke = null)
    {
        Directory.CreateDirectory(directory);
        string caCertPath = Path.Combine(directory, "ca.pem");
        string caKeyPath = Path.Combine(directory, "ca.key");

        bool newAuthority = force || !File.Exists(caCertPath) || !File.Exists(caKeyPath);
        using X509Certificate2 authority = newAuthority
            ? CreateAuthority(caCertPath, caKeyPath)
            : X509Certificate2.CreateFromPemFile(caCertPath, caKeyPath);

        foreach (string node in nodeNames)
        {
            string certPath = Path.Combine(directory, node + ".pem");
            string keyPath = Path.Combine(directory, node + ".key");
            if (newAuthority || !File.Exists(certPath) || !File.Exists(keyPath))
            {
                CreateLeaf(authority, node, certPath, keyPath);
            }
        }

        WriteCrl(authority, directory, revoke ?? []);
    }

    private static void WriteCrl(X509Certificate2 authority, string directory, IEnumerable<string> revokedNodes)
    {
        CertificateRevocationListBuilder builder = new();
        foreach (string node in revokedNodes)
        {
            using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(directory, node + ".pem"));
            builder.AddEntry(certificate, DateTimeOffset.UtcNow, X509RevocationReason.KeyCompromise);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        byte[] crl = builder.Build(authority, now.ToUnixTimeSeconds(), now.AddDays(365), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, now.AddMinutes(-5));
        File.WriteAllText(Path.Combine(directory, "ca.crl.pem"), PemEncoding.WriteString("X509 CRL", crl) + "\n");
    }

    private static X509Certificate2 CreateAuthority(string certPath, string keyPath)
    {
        using RSA key = RSA.Create(KeySizeBits);
        CertificateRequest request = new("CN=MSMT Demo CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        X509Certificate2 authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
        File.WriteAllText(certPath, authority.ExportCertificatePem());
        WritePrivateKey(keyPath, key.ExportPkcs8PrivateKeyPem());
        return authority;
    }

    private static void CreateLeaf(X509Certificate2 authority, string node, string certPath, string keyPath)
    {
        using RSA key = RSA.Create(KeySizeBits);
        CertificateRequest request = new($"CN={node}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false)); // serverAuth + clientAuth: MSMT is peer-to-peer
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));

        SubjectAlternativeNameBuilder san = new();
        san.AddDnsName(node); // how peers address each other on a container network
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // keep the serial positive
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(1);
        using X509Certificate2 leaf = request.Create(authority, DateTimeOffset.UtcNow.AddMinutes(-5), notAfter < authority.NotAfter ? notAfter : authority.NotAfter, serial);

        File.WriteAllText(certPath, leaf.ExportCertificatePem());
        WritePrivateKey(keyPath, key.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>Writes a private key readable by the owner only (mode 0600 on Unix; on Windows the directory's ACL applies).</summary>
    private static void WritePrivateKey(string path, string pem)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, pem);
            return;
        }

        File.Delete(path); // the create mode only applies to a newly created file
        using FileStream stream = new(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        using StreamWriter writer = new(stream);
        writer.Write(pem);
    }
}
