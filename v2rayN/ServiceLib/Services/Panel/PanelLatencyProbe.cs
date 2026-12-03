namespace ServiceLib.Services.Panel;

public static class PanelLatencyProbe
{
    private const int WarmupBodyLimit = 64 * 1024;

    public static async Task<int> MeasureAsync(
        HttpClient client, string address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var bestLatency = -1;
        var timer = Stopwatch.StartNew();
        try
        {
            using (var warmup = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false))
            {
                if (!warmup.IsSuccessStatusCode)
                {
                    return -1;
                }
                bestLatency = Math.Max(1, (int)timer.ElapsedMilliseconds);
                if (warmup.Headers.ConnectionClose == true)
                {
                    return bestLatency;
                }

                // Finish a small response so the next request can reuse the connection without timing the body.
                await warmup.Content.LoadIntoBufferAsync(WarmupBodyLimit, deadline.Token).ConfigureAwait(false);
            }

            timer.Restart();
            using var repeated = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (repeated.IsSuccessStatusCode)
            {
                bestLatency = Math.Min(bestLatency, Math.Max(1, (int)timer.ElapsedMilliseconds));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (HttpRequestException) { }

        cancellationToken.ThrowIfCancellationRequested();
        return bestLatency;
    }
}
