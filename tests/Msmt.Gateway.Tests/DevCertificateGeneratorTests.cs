using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Msmt.Core;
using Msmt.Gateway.Certificates;

namespace Msmt.Gateway.Tests;

public class DevCertificateGeneratorTests
{
    [Fact]
    public void Generate_ProducesCertsTheLibraryAccepts()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));

        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);

        var credentials = MsmtCredentials.FromPemFiles(Path.Combine(dir, "node-a.pem"), Path.Combine(dir, "node-a.key"), Path.Combine(dir, "ca.pem"));
        Assert.Equal("CN=node-a", credentials.Identity.Subject);
        Assert.Equal(3072, credentials.Identity.GetRSAPublicKey()!.KeySize);
        Assert.Contains(credentials.TrustedAuthorities.Cast<X509Certificate2>(), c => c.Subject == "CN=MSMT Demo CA");

        var san = credentials.Identity.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains("localhost", san.EnumerateDnsNames());
        Assert.Contains(System.Net.IPAddress.Loopback, san.EnumerateIPAddresses());
    }

    [Fact]
    public void Generate_PrivateKeysAreOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix file modes only; on Windows the files inherit the directory's ACL.
        }

        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));
        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "node-a.key")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "ca.key")));
    }

    [Fact]
    public void Generate_AddsNodeNameSanAndEmptyCrl()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));

        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);

        using X509Certificate2 nodeA = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, "node-a.pem"));
        Assert.Contains("node-a", nodeA.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames());
        CertificateRevocationListBuilder crl = CertificateRevocationListBuilder.LoadPem(File.ReadAllText(Path.Combine(dir, "ca.crl.pem")), out _);
        Assert.False(crl.RemoveEntry(nodeA.SerialNumberBytes.Span));
    }

    [Fact]
    public void Generate_CrlLastsAYear()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));

        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);

        // CRLs are loaded at startup, so a short-lived demo CRL would break a long-running demo.
        using Process openssl = Process.Start(new ProcessStartInfo("openssl", ["crl", "-in", Path.Combine(dir, "ca.crl.pem"), "-noout", "-nextupdate", "-dateopt", "iso_8601"]) { RedirectStandardOutput = true })!;
        string nextUpdate = openssl.StandardOutput.ReadToEnd().Trim().Split('=')[1];
        Assert.True(DateTimeOffset.Parse(nextUpdate, CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow.AddDays(360), nextUpdate);
    }

    [Fact]
    public void Generate_Revoke_ListsNodeInCrl()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));

        DevCertificateGenerator.Generate(dir, ["node-a", "node-b"], force: false, revoke: ["node-a"]);

        using X509Certificate2 nodeA = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, "node-a.pem"));
        using X509Certificate2 nodeB = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(dir, "node-b.pem"));
        CertificateRevocationListBuilder crl = CertificateRevocationListBuilder.LoadPem(File.ReadAllText(Path.Combine(dir, "ca.crl.pem")), out _);
        Assert.True(crl.RemoveEntry(nodeA.SerialNumberBytes.Span));
        Assert.False(crl.RemoveEntry(nodeB.SerialNumberBytes.Span));
    }

    [Fact]
    public void Generate_WithoutForce_KeepsExistingFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "gen-" + Guid.NewGuid().ToString("N"));
        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);
        string before = File.ReadAllText(Path.Combine(dir, "node-a.pem"));

        DevCertificateGenerator.Generate(dir, ["node-a"], force: false);

        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "node-a.pem")));
    }
}
