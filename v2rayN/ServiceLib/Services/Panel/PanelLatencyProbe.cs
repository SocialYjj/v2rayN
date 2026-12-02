namespace ServiceLib.Services.Panel;

public static class PanelLatencyProbe
{
    public static async Task<int> MeasureAsync(
        HttpClient client, string address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode ? Math.Max(1, (int)timer.ElapsedMilliseconds) : -1;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return -1;
        }
        catch (HttpRequestException)
        {
            return -1;
        }
    }
}
