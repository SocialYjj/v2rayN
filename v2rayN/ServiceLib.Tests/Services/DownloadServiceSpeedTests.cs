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
    public async Task MeasureDownloadSpeedAsync_ShouldReturnZeroForAnEmptyBody()
    {
        using var service = new DownloadService
        {
            Handler = new DownloadResponse(new MemoryStream()),
            DisposeHandler = true,
        };

        var speed = await service.MeasureDownloadSpeedAsync(
            "https://example.test/download", TimeSpan.FromSeconds(1), CancellationToken.None);

        await speed.Should().BeEqualTo(0d);
    }

    private sealed class DownloadResponse(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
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
