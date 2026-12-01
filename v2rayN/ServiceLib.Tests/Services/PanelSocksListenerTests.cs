using System.Buffers.Binary;
using ServiceLib.Services.Panel;
using ServiceLib.UdpTest;

namespace ServiceLib.Tests.Services;

public class PanelSocksListenerTests
{
    [Test]
    public async Task CountsTcpPayloadAndPreservesDomainAndHalfClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var timeLimit = timeout.Token;
        using var core = new TcpListener(IPAddress.Loopback, 0);
        core.Start();
        var upstream = new byte[] { 14, 21, 37 };
        var downstream = new byte[] { 3, 8, 16, 24 };
        // The core receives the domain name instead of a locally resolved IP.
        byte[] domainRequest = [5, 1, 0, 3, 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0, 80];
        var echo = EchoTcpAsync();
        long uploaded = 0;
        long downloaded = 0;
        await using (var listener = new PanelSocksListener(0, Port(core), Count))
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, listener.Port, timeLimit);
            using var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, timeLimit);
            await (await ReadAsync(stream, 2, timeLimit)).Should().BeEquivalentTo(new byte[] { 5, 0 });
            await stream.WriteAsync(domainRequest, timeLimit);
            await (await ReadAsync(stream, 10, timeLimit))[1].Should().BeEqualTo((byte)0);
            await stream.WriteAsync(upstream, timeLimit);
            client.Client.Shutdown(SocketShutdown.Send);
            await (await ReadAsync(stream, downstream.Length, timeLimit)).Should().BeEquivalentTo(downstream);
            await echo;
        }
        await uploaded.Should().BeEqualTo(upstream.LongLength);
        await downloaded.Should().BeEqualTo(downstream.LongLength);

        void Count(long up, long down)
        {
            Interlocked.Add(ref uploaded, up);
            Interlocked.Add(ref downloaded, down);
        }

        async Task EchoTcpAsync()
        {
            using var peer = await core.AcceptTcpClientAsync(timeLimit);
            using var stream = peer.GetStream();
            await AcceptSocksAsync(stream, timeLimit);
            await (await ReadAsync(stream, domainRequest.Length, timeLimit)).Should().BeEquivalentTo(domainRequest);
            await stream.WriteAsync(LoopbackReply(Port(core)), timeLimit);
            await (await ReadAsync(stream, upstream.Length, timeLimit)).Should().BeEquivalentTo(upstream);
            await (await stream.ReadAsync(new byte[1].AsMemory(), timeLimit)).Should().BeEqualTo(0);
            await stream.WriteAsync(downstream, timeLimit);
        }
    }

    [Test]
    public async Task CountsUdpPayloadWithoutSocksHeaders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var timeLimit = timeout.Token;
        using var core = new TcpListener(IPAddress.Loopback, 0);
        core.Start();
        using var relaySocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var upstream = new byte[] { 7, 8, 9 };
        var downstream = new byte[] { 19, 27 };
        var echo = EchoUdpAsync();
        long uploaded = 0;
        long downloaded = 0;
        await using (var listener = new PanelSocksListener(0, Port(core), (up, down) =>
        {
            Interlocked.Add(ref uploaded, up);
            Interlocked.Add(ref downloaded, down);
        }))
        {
            using var client = new Socks5UdpChannel("127.0.0.1", listener.Port);
            await (await client.EstablishUdpAssociationAsync(timeLimit)).Should().BeTrue();
            await client.SendAsync(new IPEndPoint(IPAddress.Loopback, 42001), upstream, timeLimit);
            var reply = await client.ReceiveAsync(timeLimit);
            await reply.Data.Should().BeEquivalentTo(downstream);
            client.Dispose();
            await echo;
        }
        await uploaded.Should().BeEqualTo(upstream.LongLength);
        await downloaded.Should().BeEqualTo(downstream.LongLength);

        async Task EchoUdpAsync()
        {
            using var peer = await core.AcceptTcpClientAsync(timeLimit);
            using var stream = peer.GetStream();
            await AcceptSocksAsync(stream, timeLimit);
            var association = await ReadAsync(stream, 10, timeLimit);
            await association[1].Should().BeEqualTo((byte)3);
            await stream.WriteAsync(LoopbackReply(((IPEndPoint)relaySocket.Client.LocalEndPoint!).Port), timeLimit);
            var packet = await relaySocket.ReceiveAsync(timeLimit);
            await packet.Buffer[10..].Should().BeEquivalentTo(upstream);
            await BinaryPrimitives.ReadUInt16BigEndian(association.AsSpan(8)).Should().BeEqualTo((ushort)packet.RemoteEndPoint.Port);
            byte[] response = [.. packet.Buffer[..10], .. downstream];
            await relaySocket.SendAsync(response.AsMemory(), packet.RemoteEndPoint, timeLimit);
            var remaining = await stream.ReadAsync(new byte[1].AsMemory(), timeLimit);
            await remaining.Should().BeEqualTo(0);
        }
    }

    private static async Task AcceptSocksAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await (await ReadAsync(stream, 3, cancellationToken)).Should().BeEquivalentTo(new byte[] { 5, 1, 0 });
        await stream.WriteAsync(new byte[] { 5, 0 }, cancellationToken);
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int size, CancellationToken cancellationToken)
    {
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return bytes;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static byte[] LoopbackReply(int port)
    {
        byte[] reply = [5, 0, 0, 1, 127, 0, 0, 1, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)port);
        return reply;
    }
}
