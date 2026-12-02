using ServiceLib.Services.Panel;

namespace ServiceLib.Tests.Services;

public class PanelLatencyProbeTests
{
    [Test]
    public async Task UsesSingleConfiguredRequestWithoutBufferingTheBody()
    {
        var endpoint = new Uri("https://latency.example.test/generate_204");
        using var handler = new ProbeHandler((request, _) =>
            request.RequestUri == endpoint
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnreadableContent() })
                : throw new InvalidOperationException("Unexpected probe endpoint."));
        using var client = new HttpClient(handler);

        var latency = await PanelLatencyProbe.MeasureAsync(
            client, endpoint.AbsoluteUri, TimeSpan.FromSeconds(1), CancellationToken.None);

        await (latency > 0).Should().BeTrue();
        await handler.RequestCount.Should().BeEqualTo(1);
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

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Latency must not read the response body.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
