using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServiceLib.Helper;
using ServiceLib.Services;

namespace v2rayN.Panel;

internal static class PanelExitIpQuery
{
    private const string GeoIpUrl = "https://api.ip.sb/geoip";
    private const string ExitIpUrl = "https://api64.ipify.org?format=json";

    public static async Task<IpInfoResult?> QueryAsync(int proxyPort, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(ConfigTextHandler.Config.SpeedTestItem.IPAPIUrl))
        {
            using var download = new DownloadService
            {
                Handler = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort),
                DisposeHandler = true,
            };
            return await ConnectionHandler.GetIPInfo(download, cancellationToken).ConfigureAwait(false);
        }

        var proxyHandler = HttpClientHelper.CreateProxySocketsHttpHandler(proxyPort);
        proxyHandler.AllowAutoRedirect = false;
        proxyHandler.ConnectTimeout = TimeSpan.FromSeconds(4);
        using var client = new HttpClient(proxyHandler)
        {
            Timeout = TimeSpan.FromSeconds(6),
            MaxResponseContentBufferSize = 64 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("clash-sub-merger-client/1.0");
        return await QueryPublicProviderAsync(client, GeoIpUrl, cancellationToken).ConfigureAwait(false)
            ?? await QueryPublicProviderAsync(client, ExitIpUrl, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IpInfoResult?> QueryPublicProviderAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var reply = await response.Content.ReadFromJsonAsync<PublicIpReply>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return IPAddress.TryParse(reply?.Address, out var address)
                ? new IpInfoResult(reply!.CountryCode ?? string.Empty, address.ToString())
                : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            return null;
        }
    }

    private sealed record PublicIpReply(
        [property: JsonPropertyName("ip")] string? Address,
        [property: JsonPropertyName("country_code")] string? CountryCode);
}
