using ServiceLib.Services.Panel;

namespace ServiceLib.Tests.Services;

public class PanelLatencyProbeTests
{
    [Test]
    public async Task ReusesTheConnectionAndReportsTheFasterResponse()
    {
        using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeLimit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = ServeBothRequestsAsync();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/generate_204";
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 });

        var latency = await PanelLatencyProbe.MeasureAsync(client, endpoint, TimeSpan.FromSeconds(2), token);
        await serve;
        await (latency is > 0 and < 300).Should().BeTrue();

        async Task ServeBothRequestsAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            await ReadRequestAsync();
            await Task.Delay(350, token);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: keep-alive\r\n\r\n"u8.ToArray(), token);
            await Task.Delay(30, token);
            await stream.WriteAsync("ready"u8.ToArray(), token);
            await ReadRequestAsync();
            await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), token);

            async Task ReadRequestAsync()
            {
                await (await reader.ReadLineAsync(token)).Should().BeEqualTo("GET /generate_204 HTTP/1.1");
                while (await reader.ReadLineAsync(token) is { Length: > 0 })
                {
                }
            }
        }
    }

    [Test]
    public async Task KeepsTheFirstReadingWithoutBufferingAnOversizedResponse()
    {
        var endpoint = new Uri("https://latency.example.test/generate_204");
        using var handler = new ProbeHandler((request, _) =>
            request.RequestUri == endpoint
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new OversizedContent() })
                : throw new InvalidOperationException("Unexpected probe endpoint."));
        using var client = new HttpClient(handler);

        var latency = await PanelLatencyProbe.MeasureAsync(
            client, endpoint.AbsoluteUri, TimeSpan.FromSeconds(1), CancellationToken.None);

        await (latency > 0).Should().BeTrue();
        await handler.RequestCount.Should().BeEqualTo(1);
    }

    [Test]
    public async Task KeepsTheFirstSuccessfulReadingWhenTheSecondResponseFails()
    {
        var attempt = 0;
        using var handler = new ProbeHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(++attempt == 1 ? HttpStatusCode.NoContent : HttpStatusCode.BadGateway)));
        using var client = new HttpClient(handler);

        var latency = await PanelLatencyProbe.MeasureAsync(
            client, "https://latency.example.test", TimeSpan.FromSeconds(1), CancellationToken.None);

        await (latency > 0).Should().BeTrue();
        await handler.RequestCount.Should().BeEqualTo(2);
    }

    [Test]
    public async Task PropagatesCancellationDuringTheSecondRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var attempt = 0;
        using var handler = new ProbeHandler((_, token) =>
        {
            if (++attempt == 2)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        using var client = new HttpClient(handler);

        try
        {
            await PanelLatencyProbe.MeasureAsync(
                client, "https://latency.example.test", TimeSpan.FromSeconds(1), cancellation.Token);
            throw new InvalidOperationException("Did not propagate cancellation during the second request.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await handler.RequestCount.Should().BeEqualTo(2);
        }
    }

    [Test]
    public async Task UnreachableAndNonSuccessfulResponsesUseMinusOne()
    {
        using var rejected = new HttpClient(new ProbeHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));
        using var unreachable = new HttpClient(new ProbeHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Test connection unavailable."))));

        foreach (var client in new[] { rejected, unreachable })
        {
            var latency = await PanelLatencyProbe.MeasureAsync(
                client, "https://latency.example.test", TimeSpan.FromSeconds(1), CancellationToken.None);
            await latency.Should().BeEqualTo(-1);
        }
    }

    [Test]
    public async Task TimeoutReturnsMinusOneButCancellationDoesNotOverwriteTheReading()
    {
        using var client = new HttpClient(new ProbeHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var endpoint = "https://latency.example.test";

        var latency = await PanelLatencyProbe.MeasureAsync(
            client, endpoint, TimeSpan.FromMilliseconds(40), CancellationToken.None);
        await latency.Should().BeEqualTo(-1);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await PanelLatencyProbe.MeasureAsync(client, endpoint, TimeSpan.FromSeconds(1), canceled.Token);
            throw new InvalidOperationException("Did not propagate cancellation.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }
    }

    private sealed class ProbeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return response(request, cancellationToken);
        }
    }

    private sealed class OversizedContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("A large response must not be buffered for latency measurements.");

        protected override bool TryComputeLength(out long length)
        {
            length = 1024 * 1024;
            return true;
        }
    }
}
