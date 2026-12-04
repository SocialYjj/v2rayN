namespace ServiceLib.Tests.Services;

public class DownloadServiceSpeedTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MeasureDownloadSpeedAsync_ShouldReportBytesBeforeCompletionOrDeadline(bool stallAfterPayload)
    {
        using var service = new DownloadService
        {
            Handler = new DownloadResponse(new SampleDownloadStream(stallAfterPayload)),
            DisposeHandler = true,
        };

        var speed = await service.MeasureDownloadSpeedAsync(
            "https://example.test/download", TimeSpan.FromSeconds(1), CancellationToken.None);

        await (speed > 0 && double.IsFinite(speed)).Should().BeTrue();
    }

    [Test]
    [Arguments(0, "application/octet-stream")]
    [Arguments(7, "text/plain")]
    [Arguments(65536, "text/html")]
    public async Task MeasureDownloadSpeedAsync_ShouldRejectInvalidSamples(int size, string mediaType)
    {
        using var service = new DownloadService
        {
            Handler = new DownloadResponse(new MemoryStream(new byte[size]), mediaType),
            DisposeHandler = true,
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => service.MeasureDownloadSpeedAsync(
            "https://example.test/download", TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    private sealed class DownloadResponse(Stream body, string mediaType = "application/octet-stream") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(body);
            content.Headers.ContentType = new(mediaType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class SampleDownloadStream(bool stallAfterPayload) : MemoryStream(new byte[64 * 1024])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            stallAfterPayload && Position == Length
                ? WaitForDeadlineAsync(cancellationToken)
                : base.ReadAsync(buffer, cancellationToken);

        private static async ValueTask<int> WaitForDeadlineAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
