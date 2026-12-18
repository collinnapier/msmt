namespace Msmt.Core.Tests;

/// <summary>Helpers shared by the TLS channel tests.</summary>
internal static class TestTls
{
    /// <summary>Connects a pair of loopback sockets.</summary>
    public static async Task<(Socket Client, Socket Server)> ConnectSockets()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task<Socket> accepting = listener.AcceptSocketAsync();
        Socket client = new(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        return (client, await accepting);
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes, failing if the stream ends first.</summary>
    public static async Task<byte[]> ReadExactly(MsmtTlsChannel channel, int count)
    {
        byte[] buffer = new byte[count];
        for (int read = 0; read < count;)
        {
            int chunk = await channel.Read(buffer.AsMemory(read), CancellationToken.None);
            Assert.NotEqual(0, chunk);
            read += chunk;
        }

        return buffer;
    }
}
