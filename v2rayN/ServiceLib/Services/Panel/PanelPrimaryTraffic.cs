using System.Text.Json;

namespace ServiceLib.Services.Panel;

internal sealed class PanelPrimaryTraffic
{
    private static readonly HttpClient MetricsClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
    })
    {
        Timeout = TimeSpan.FromMilliseconds(750),
        MaxResponseContentBufferSize = 8 * 1024 * 1024,
    };

    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _targetKey;
    private readonly Uri _metricsUrl;
    private readonly Func<JsonElement, (long Upload, long Download)> _readTotals;
    private readonly Task _sampling;
    private (long Upload, long Download) _last;

    private PanelPrimaryTraffic(string targetKey, Uri metricsUrl,
        Func<JsonElement, (long Upload, long Download)> readTotals)
    {
        _targetKey = targetKey;
        _metricsUrl = metricsUrl;
        _readTotals = readTotals;
        _sampling = SamplePeriodicallyAsync(_lifetime.Token);
    }

    public static PanelPrimaryTraffic? Start(ProfileItem node, ECoreType core)
    {
        if (!PanelTrafficLedger.Instance.IsInitialized || PanelTargetIdentity.FromManagedProfile(node) is not { } key)
        {
            return null;
        }
        var app = AppManager.Instance;
        return core switch
        {
            ECoreType.Xray => new(key, new Uri($"http://{Global.Loopback}:{app.StatePort}/debug/vars"), XrayTotals),
            ECoreType.sing_box => new(key, new Uri($"http://{Global.Loopback}:{app.StatePort2}/connections"), SingBoxTotals),
            _ => null,
        };
    }

    public async Task FinishAsync()
    {
        _lifetime.Cancel();
        await _sampling.ConfigureAwait(false);
        _lifetime.Dispose();
        // Sample the old process while its counters are still available.
        await SampleAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SamplePeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SampleAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task SampleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var metrics = await MetricsClient.GetByteArrayAsync(_metricsUrl, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(metrics);
            var next = _readTotals(document.RootElement);
            PanelTrafficLedger.Instance.Record(_targetKey,
                Math.Max(0, next.Upload - _last.Upload), Math.Max(0, next.Download - _last.Download));
            _last = next;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // A stopped or not-yet-ready core doesn’t supply a new counter sample.
        }
    }

    private static (long Upload, long Download) XrayTotals(JsonElement metrics)
    {
        if (!metrics.TryGetProperty("stats", out var stats) || !stats.TryGetProperty("outbound", out var outbounds))
        {
            return default;
        }
        long uploaded = 0;
        long downloaded = 0;
        foreach (var outbound in outbounds.EnumerateObject())
        {
            if (outbound.Name.StartsWith(Global.ProxyTag, StringComparison.Ordinal))
            {
                uploaded += Counter(outbound.Value, "uplink");
                downloaded += Counter(outbound.Value, "downlink");
            }
        }
        return (uploaded, downloaded);
    }

    private static (long Upload, long Download) SingBoxTotals(JsonElement snapshot) =>
        (Counter(snapshot, "uploadTotal"), Counter(snapshot, "downloadTotal"));

    private static long Counter(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var counter) && counter.TryGetInt64(out var number) ? number : 0;
}
