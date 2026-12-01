using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace ServiceLib.Services.Panel;

public sealed class PanelSocksListener : IAsyncDisposable
{
    private const byte Version = 5;
    private const byte Connect = 1;
    private const byte UdpAssociate = 3;

    private readonly int _corePort;
    private readonly Action<long, long> _recordBytes;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<TcpClient, Task> _sessions = new();
    private readonly Task _accepting;

    public PanelSocksListener(int listenPort, int corePort, Action<long, long> recordBytes)
    {
        _corePort = corePort;
        _recordBytes = recordBytes;
        _listener = new(IPAddress.Loopback, listenPort) { ExclusiveAddressUse = true };
        try
        {
            _listener.Start();
        }
        catch
        {
            _listener.Stop();
            _lifetime.Dispose();
            throw;
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptAsync(_lifetime.Token);
    }

    public int Port { get; }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _accepting.ConfigureAwait(false);
        await Task.WhenAll(_sessions.Values.ToArray()).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                var session = ForwardAsync(client, cancellationToken);
                _sessions.TryAdd(client, session);
                _ = ForgetSessionAsync(client, session);
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested
            && error is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task ForgetSessionAsync(TcpClient client, Task session)
    {
        try
        {
            await session.ConfigureAwait(false);
        }
        finally
        {
            _sessions.TryRemove(client, out _);
        }
    }

    private async Task ForwardAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var core = new TcpClient(AddressFamily.InterNetwork))
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            try
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                var clientStream = client.GetStream();
                var greeting = new byte[2];
                await clientStream.ReadExactlyAsync(greeting, handshake.Token).ConfigureAwait(false);
                if (greeting[0] != Version || greeting[1] == 0)
                {
                    return;
                }
                var methods = new byte[greeting[1]];
                await clientStream.ReadExactlyAsync(methods, handshake.Token).ConfigureAwait(false);
                await core.ConnectAsync(IPAddress.Loopback, _corePort, handshake.Token).ConfigureAwait(false);
                client.NoDelay = core.NoDelay = true;
                var coreStream = core.GetStream();
                await coreStream.WriteAsync(greeting, handshake.Token).ConfigureAwait(false);
                await coreStream.WriteAsync(methods, handshake.Token).ConfigureAwait(false);
                var selected = new byte[2];
                await coreStream.ReadExactlyAsync(selected, handshake.Token).ConfigureAwait(false);
                await clientStream.WriteAsync(selected, handshake.Token).ConfigureAwait(false);
                if (selected is not [Version, 0])
                {
                    return;
                }
                var request = await ReadAddressMessageAsync(clientStream, handshake.Token).ConfigureAwait(false);
                if (request[1] == UdpAssociate)
                {
                    var clientPort = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(request.Length - 2));
                    await ForwardUdpAsync(clientStream, coreStream, clientPort, handshake, cancellationToken).ConfigureAwait(false);
                    return;
                }
                await coreStream.WriteAsync(request, handshake.Token).ConfigureAwait(false);
                var reply = await ReadAddressMessageAsync(coreStream, handshake.Token).ConfigureAwait(false);
                await clientStream.WriteAsync(reply, handshake.Token).ConfigureAwait(false);
                if (request[1] == Connect && reply[1] == 0)
                {
                    handshake.CancelAfter(Timeout.InfiniteTimeSpan);
                    await ForwardTcpAsync(client, core, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException or InvalidDataException) { }
        }
    }

    private async Task ForwardTcpAsync(TcpClient client, TcpClient core, CancellationToken cancellationToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clientStream = client.GetStream();
        var coreStream = core.GetStream();
        await Task.WhenAll(
            CopyStreamAsync(clientStream, coreStream, core.Client, bytes => _recordBytes(bytes, 0)),
            CopyStreamAsync(coreStream, clientStream, client.Client, bytes => _recordBytes(0, bytes))).ConfigureAwait(false);

        async Task CopyStreamAsync(NetworkStream source, NetworkStream destination, Socket destinationSocket, Action<int> count)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int size;
                while ((size = await source.ReadAsync(buffer.AsMemory(), session.Token).ConfigureAwait(false)) != 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, size), session.Token).ConfigureAwait(false);
                    count(size);
                }
                destinationSocket.Shutdown(SocketShutdown.Send);
            }
            catch
            {
                await session.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private async Task ForwardUdpAsync(NetworkStream clientStream, NetworkStream coreStream, int clientPort,
        CancellationTokenSource handshake, CancellationToken cancellationToken)
    {
        using var frontend = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var backend = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        // The core sees this relay’s UDP socket as the client of the association.
        await coreStream.WriteAsync(LoopbackMessage(UdpAssociate, (IPEndPoint)backend.Client.LocalEndPoint!),
            handshake.Token).ConfigureAwait(false);
        var reply = await ReadAddressMessageAsync(coreStream, handshake.Token).ConfigureAwait(false);
        if (reply[1] != 0)
        {
            await clientStream.WriteAsync(reply, handshake.Token).ConfigureAwait(false);
            return;
        }
        var relayPort = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(reply.Length - 2));
        backend.Connect(IPAddress.Loopback, relayPort);
        await clientStream.WriteAsync(LoopbackMessage(0, (IPEndPoint)frontend.Client.LocalEndPoint!),
            handshake.Token).ConfigureAwait(false);
        handshake.CancelAfter(Timeout.InfiniteTimeSpan);

        using var association = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = association.Token;
        var relays = new[]
        {
            ForwardDatagramsAsync(),
            clientStream.ReadAsync(new byte[1].AsMemory(), token).AsTask(),
            coreStream.ReadAsync(new byte[1].AsMemory(), token).AsTask(),
        };
        await Task.WhenAny(relays).ConfigureAwait(false);
        await association.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(relays).ConfigureAwait(false);

        async Task ForwardDatagramsAsync()
        {
            UdpReceiveResult first;
            int size;
            do
            {
                first = await frontend.ReceiveAsync(token).ConfigureAwait(false);
                size = DatagramPayloadLength(first.Buffer);
            } while (size < 0 || (clientPort != 0 && first.RemoteEndPoint.Port != clientPort));
            frontend.Connect(first.RemoteEndPoint);
            await backend.SendAsync(first.Buffer.AsMemory(), token).ConfigureAwait(false);
            _recordBytes(size, 0);
            await Task.WhenAll(
                CopyDatagramsAsync(frontend, backend, bytes => _recordBytes(bytes, 0)),
                CopyDatagramsAsync(backend, frontend, bytes => _recordBytes(0, bytes))).ConfigureAwait(false);
        }

        async Task CopyDatagramsAsync(UdpClient source, UdpClient destination, Action<int> count)
        {
            try
            {
                while (true)
                {
                    var packet = await source.ReceiveAsync(token).ConfigureAwait(false);
                    var size = DatagramPayloadLength(packet.Buffer);
                    if (size >= 0)
                    {
                        await destination.SendAsync(packet.Buffer.AsMemory(), token).ConfigureAwait(false);
                        count(size);
                    }
                }
            }
            finally
            {
                await association.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> ReadAddressMessageAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var message = new byte[262];
        await stream.ReadExactlyAsync(message.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        if (message[0] != Version || message[2] != 0)
        {
            throw new InvalidDataException("无效的 SOCKS5 消息。");
        }
        var offset = 4;
        if (message[3] == 3)
        {
            await stream.ReadExactlyAsync(message.AsMemory(offset++, 1), cancellationToken).ConfigureAwait(false);
        }
        var addressSize = message[3] switch
        {
            1 => 4,
            3 => message[4],
            4 => 16,
            _ => throw new InvalidDataException("无效的 SOCKS5 地址类型。"),
        };
        await stream.ReadExactlyAsync(message.AsMemory(offset, addressSize + 2), cancellationToken).ConfigureAwait(false);
        return message[..(offset + addressSize + 2)];
    }

    private static byte[] LoopbackMessage(byte command, IPEndPoint endpoint)
    {
        byte[] message = [Version, command, 0, 1, 127, 0, 0, 1, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), (ushort)endpoint.Port);
        return message;
    }

    private static int DatagramPayloadLength(byte[] packet)
    {
        if (packet.Length < 7 || packet[0] != 0 || packet[1] != 0)
        {
            return -1;
        }
        var header = packet[3] switch
        {
            1 => 10,
            3 => 7 + packet[4],
            4 => 22,
            _ => int.MaxValue,
        };
        return header <= packet.Length ? packet.Length - header : -1;
    }
}
