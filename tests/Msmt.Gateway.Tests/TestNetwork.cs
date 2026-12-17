using System.Net;
using System.Net.Sockets;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public static class TestNetwork
{
    /// <summary>Returns a TCP port that was free a moment ago.</summary>
    public static int FreePort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>Options for <paramref name="node"/> listening on <paramref name="port"/>, with <paramref name="peer"/> at <paramref name="peerPort"/>.</summary>
    public static GatewayOptions NodeOptions(string node, int port, string peer, int peerPort, TransportMode mode, int rekeyLimit = 1)
    {
        TestCerts certs = TestCerts.Instance;
        return new GatewayOptions
        {
            NodeName = node,
            Mode = mode,
            RekeyLimit = rekeyLimit,
            ListenPort = port,
            RequireFullyQualifiedHostname = false,
            Certificate = new CertificateOptions { CertPem = certs.PathOf(node + ".pem"), KeyPem = certs.PathOf(node + ".key"), CaPem = certs.PathOf("ca.pem") },
            Database = "unused",
            Peers = { [peer] = new PeerOptions { Host = "127.0.0.1", Port = peerPort, ServerName = "localhost", ExpectedSubject = "CN=" + peer } },
            Timeouts = new TimeoutOptions { Handshake = TimeSpan.FromSeconds(5), Stall = TimeSpan.FromSeconds(5), Response = TimeSpan.FromSeconds(3) },
        };
    }
}
