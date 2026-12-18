namespace Msmt.Core.Tests.Integration;

/// <summary>TLS handshake rules of the OpenSSL engine: trust, names, SNI, key types, revocation, cipher suites and rekeying.</summary>
public sealed class MsmtTlsHandshakeTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Handshake_TrustedPeers_ExposeIdentities()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "127.0.0.1");

        outcome.AssertSucceeded();
        Assert.Equal("CN=msmt-server", outcome.ServerIdentity!.Subject);
        Assert.Equal("CN=msmt-client", outcome.ClientIdentity!.Subject);
    }

    [Fact]
    public async Task Handshake_UntrustedCa_Fails()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();
        (_, X509Certificate2Collection otherAuthorities) = TestMsmtCertificates.CreateExpiredServer();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, otherAuthorities), "127.0.0.1");

        Assert.Contains("certificate verify failed", outcome.ClientError?.Message);
        Assert.NotNull(outcome.ServerError);
    }

    [Fact]
    public async Task Handshake_ExpiredPeer_ReportsReason()
    {
        (_, X509Certificate2 client, X509Certificate2Collection clientAuthorities) = TestMsmtCertificates.Create();
        (X509Certificate2 expired, X509Certificate2Collection expiredAuthorities) = TestMsmtCertificates.CreateExpiredServer();

        using Outcome outcome = await Handshake(Credentials(expired, clientAuthorities), Credentials(client, expiredAuthorities), "msmt-expired-server");

        Assert.IsType<IOException>(outcome.ClientError);
        Assert.Contains("certificate has expired", outcome.ClientError!.Message);
    }

    [Fact]
    public async Task Handshake_WrongServerName_Fails()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "other.example");

        Assert.Contains("hostname mismatch", outcome.ClientError?.Message);
    }

    [Fact]
    public async Task Handshake_IntermediateInTrustedAuthorities_Succeeds()
    {
        (X509Certificate2 server, _, X509Certificate2Collection serverAuthorities) = TestMsmtCertificates.Create();
        (X509Certificate2 leaf, X509Certificate2 intermediate, X509Certificate2Collection rootOnly) = TestMsmtCertificates.CreateWithIntermediateAuthority();

        using Outcome outcome = await Handshake(Credentials(server, [.. rootOnly, intermediate]), Credentials(leaf, serverAuthorities), "127.0.0.1");

        outcome.AssertSucceeded();
        Assert.Equal("CN=msmt-leaf-via-intermediate", outcome.ClientIdentity!.Subject);
    }

    [Fact]
    public async Task Handshake_EcdsaIdentity_IsNotSupported()
    {
        (X509Certificate2 server, _, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(TestMsmtCertificates.CreateEcdsaOnly(), trusted), "127.0.0.1");

        Assert.IsType<NotSupportedException>(outcome.ClientError);
    }

    [NonFipsOnlyFact]
    public async Task Handshake_Rsa1024Peer_Fails()
    {
        (_, X509Certificate2 client, X509Certificate2Collection clientAuthorities) = TestMsmtCertificates.Create();
        (X509Certificate2 weak, X509Certificate2Collection weakAuthorities) = TestMsmtCertificates.CreateWeakKeyServer();

        using Outcome outcome = await Handshake(Credentials(weak, clientAuthorities), Credentials(client, weakAuthorities), "msmt-weak-key-server");

        Assert.False(outcome.Succeeded);
    }

    [Fact]
    public async Task Handshake_IpSniWithRequireFqdn_FailsOnServer()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "127.0.0.1", requireFqdn: true);

        Assert.Contains("not an acceptable host name", outcome.ServerError?.Message);
        Assert.NotNull(outcome.ClientError);
    }

    [Fact]
    public async Task Handshake_EmptyServerName_IsRejectedBeforeConnecting()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        // Without a server name there would be no SNI and no host-name check of the server's certificate.
        // (The server's own rejection of a ClientHello without SNI is covered by the native tests.)
        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "");

        Assert.IsType<ArgumentException>(outcome.ClientError);
    }

    [Fact]
    public async Task Crl_NotRevoked_Succeeds()
    {
        (X509Certificate2 authority, X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.CreateWithAuthority();
        byte[] crl = TestMsmtCertificates.CreateCrl(authority, DateTimeOffset.UtcNow.AddDays(1));

        using Outcome outcome = await Handshake(Credentials(server, trusted, crl), Credentials(client, trusted, crl), "127.0.0.1");

        outcome.AssertSucceeded();
    }

    [Fact]
    public async Task Crl_PeerRevoked_FailsWithReason()
    {
        (X509Certificate2 authority, X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.CreateWithAuthority();
        byte[] crl = TestMsmtCertificates.CreateCrl(authority, DateTimeOffset.UtcNow.AddDays(1), client);

        using Outcome outcome = await Handshake(Credentials(server, trusted, crl), Credentials(client, trusted), "127.0.0.1");

        Assert.Contains("certificate revoked", outcome.ServerError?.Message);
    }

    [Fact]
    public async Task Crl_ConfiguredButMissingForIssuer_Fails()
    {
        (_, X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.CreateWithAuthority();
        (X509Certificate2 otherAuthority, _, _, _) = TestMsmtCertificates.CreateWithAuthority();
        byte[] otherCrl = TestMsmtCertificates.CreateCrl(otherAuthority, DateTimeOffset.UtcNow.AddDays(1));

        using Outcome outcome = await Handshake(Credentials(server, trusted, otherCrl), Credentials(client, trusted), "127.0.0.1");

        Assert.Contains("unable to get certificate CRL", outcome.ServerError?.Message);
    }

    [Fact]
    public async Task Crl_Expired_Fails()
    {
        (X509Certificate2 authority, X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.CreateWithAuthority();
        byte[] expiredCrl = TestMsmtCertificates.CreateCrl(authority, DateTimeOffset.UtcNow.AddHours(-1));

        using Outcome outcome = await Handshake(Credentials(server, trusted, expiredCrl), Credentials(client, trusted), "127.0.0.1");

        Assert.Contains("CRL has expired", outcome.ServerError?.Message);
    }

    [Fact]
    public void Credentials_CrlFiles_AreLoaded()
    {
        (X509Certificate2 authority, X509Certificate2 server, _, X509Certificate2Collection trusted) = TestMsmtCertificates.CreateWithAuthority();
        string path = Path.GetTempFileName();
        File.WriteAllBytes(path, TestMsmtCertificates.CreateCrl(authority, DateTimeOffset.UtcNow.AddDays(1)));

        MsmtCredentials credentials = Credentials(server, trusted).WithCrlFiles(path);

        Assert.Single(credentials.CertificateRevocationLists);
    }

    [FipsOnlyFact]
    public async Task Cipher_InFips_IsAes256Gcm()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "127.0.0.1");

        Assert.True(MsmtFips.IsEnabled);
        Assert.Equal("TLS_AES_256_GCM_SHA384", outcome.Client.NegotiatedCipherSuite);
    }

    [NonFipsOnlyFact]
    public async Task Cipher_WithoutFips_IsChaCha20First()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();

        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "127.0.0.1");

        Assert.False(MsmtFips.IsEnabled);
        Assert.Equal("TLS_CHACHA20_POLY1305_SHA256", outcome.Client.NegotiatedCipherSuite);
    }

    [Fact]
    public async Task Rekey_ServerCountsKeyUpdates()
    {
        (X509Certificate2 server, X509Certificate2 client, X509Certificate2Collection trusted) = TestMsmtCertificates.Create();
        using Outcome outcome = await Handshake(Credentials(server, trusted), Credentials(client, trusted), "127.0.0.1");
        outcome.AssertSucceeded();

        await outcome.Client.Write(new byte[] { 0 }, CancellationToken.None);
        Assert.Equal(new byte[] { 0 }, await TestTls.ReadExactly(outcome.Server, 1).WaitAsync(WaitLimit));

        for (int message = 1; message <= 4; message++)
        {
            outcome.Client.Rekey();
            await outcome.Client.Write(new[] { (byte)message }, CancellationToken.None);
            Assert.Equal(new[] { (byte)message }, await TestTls.ReadExactly(outcome.Server, 1).WaitAsync(WaitLimit));

            // The server answers the requested update while it is only reading, not with its next write.
            DateTime deadline = DateTime.UtcNow + WaitLimit;
            while (outcome.Client.KeyUpdatesReceived < message && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(message, outcome.Client.KeyUpdatesReceived);
        }

        Assert.Equal(4, outcome.Server.KeyUpdatesReceived);

        await outcome.Server.Write("back"u8.ToArray(), CancellationToken.None);
        Assert.Equal("back"u8.ToArray(), await TestTls.ReadExactly(outcome.Client, 4).WaitAsync(WaitLimit));
    }

    private static MsmtCredentials Credentials(X509Certificate2 identity, X509Certificate2Collection trusted, params byte[][] crls) =>
        new() { Identity = identity, TrustedAuthorities = trusted, CertificateRevocationLists = crls };

    private static async Task<Outcome> Handshake(MsmtCredentials server, MsmtCredentials client, string serverName, bool requireFqdn = false)
    {
        (Socket clientSocket, Socket serverSocket) = await TestTls.ConnectSockets();
        MsmtTlsChannel clientChannel = new(clientSocket, null);
        MsmtTlsChannel serverChannel = new(serverSocket, null);

        Task<MsmtIdentity> serverHandshake = serverChannel.AcceptAsServer(server, requireFqdn, CancellationToken.None);
        Task<MsmtIdentity> clientHandshake = clientChannel.ConnectAsClient(client, serverName, CancellationToken.None);
        (MsmtIdentity? serverIdentity, Exception? clientError) = await Settle(clientHandshake);
        (MsmtIdentity? clientIdentity, Exception? serverError) = await Settle(serverHandshake);
        return new Outcome(clientChannel, serverChannel, serverIdentity, clientIdentity, clientError, serverError);
    }

    private static async Task<(MsmtIdentity? Identity, Exception? Error)> Settle(Task<MsmtIdentity> handshake)
    {
        try
        {
            return (await handshake.WaitAsync(WaitLimit), null);
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            return (null, exception);
        }
    }

    /// <param name="ServerIdentity">The server's identity as verified by the client.</param>
    /// <param name="ClientIdentity">The client's identity as verified by the server.</param>
    private sealed record Outcome(MsmtTlsChannel Client, MsmtTlsChannel Server, MsmtIdentity? ServerIdentity, MsmtIdentity? ClientIdentity, Exception? ClientError, Exception? ServerError) : IDisposable
    {
        public bool Succeeded => ClientError is null && ServerError is null;

        public void AssertSucceeded() => Assert.True(Succeeded, $"client: {ClientError?.Message}; server: {ServerError?.Message}");

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
