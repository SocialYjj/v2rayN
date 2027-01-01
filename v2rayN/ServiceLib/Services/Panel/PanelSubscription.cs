using System.Net.Http;
using System.Net.Http.Headers;
using System.Web;

namespace ServiceLib.Services.Panel;

public sealed class PanelSnapshot
{
    public required int SchemaVersion { get; init; }
    public required string Name { get; init; }
    public string? SubjectId { get; init; }
    public required List<PanelTarget> Targets { get; init; }
    public required PanelMihomo Mihomo { get; init; }
}

public sealed class PanelTarget
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public string? Protocol { get; init; }
    public string? Source { get; init; }
    public string? Server { get; init; }
    public int? RemotePort { get; init; }
    public string? Transport { get; init; }
    public string? Tls { get; init; }
    public int? LatencyMs { get; init; }
    public double? SpeedMbPerSecond { get; init; }
    public string? ExitIp { get; init; }
    public string? IpLocation { get; init; }
    public string? Strategy { get; init; }
    public int? SuggestedPort { get; init; }
    public string? Mihomo { get; init; }
    public Dictionary<string, JsonObject> Native { get; init; } = [];

    public ECoreType? PrimaryCore()
    {
        if (Kind == "node")
        {
            foreach (var core in PanelPortConfiguration.Cores)
            {
                if (Supports(core))
                {
                    return core;
                }
            }
        }
        return null;
    }

    public bool Supports(ECoreType core) => core switch
    {
        ECoreType.Xray => Native.ContainsKey("xray"),
        ECoreType.sing_box => Native.ContainsKey("sing-box"),
        ECoreType.mihomo => !string.IsNullOrEmpty(Mihomo),
        _ => false,
    };
}

public sealed class PanelMihomo
{
    public required List<JsonObject> Proxies { get; init; }

    [JsonPropertyName("proxy-groups")]
    public required List<JsonObject> ProxyGroups { get; init; }
}

public sealed record PanelPortBinding(int Port, string TargetId, ECoreType Core);

public sealed class PanelSubscription
{
    private static readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    public static JsonSerializerOptions JsonFormat { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public Uri Endpoint { get; }
    private readonly string _token;

    private PanelSubscription(Uri endpoint, string token)
    {
        Endpoint = endpoint;
        _token = token;
    }

    public static PanelSubscription FromLink(string link)
    {
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length > 0)
        {
            throw new InvalidDataException("请输入聚合面板的 HTTPS 订阅链接。");
        }

        var tokens = HttpUtility.ParseQueryString(uri.Query).GetValues("token");
        var path = uri.AbsolutePath.TrimEnd('/');
        var suffix = "/api/client/subscription";
        var sub = Regex.Match(path, @"/sub(?:/[^/]+)?$");
        if (tokens is not { Length: 1 } || string.IsNullOrWhiteSpace(tokens[0])
            || tokens[0].Any(char.IsWhiteSpace)
            || !(path.EndsWith(suffix, StringComparison.Ordinal) || sub.Success))
        {
            throw new InvalidDataException("订阅链接须包含面板路径和一个有效 Token。");
        }

        var endpoint = new UriBuilder(uri)
        {
            Path = sub.Success ? path[..sub.Index] + suffix : path,
            Query = "",
            Fragment = "",
        };
        return new PanelSubscription(endpoint.Uri, tokens[0]);
    }

    public bool Matches(PanelSubscription other) => Endpoint == other.Endpoint && _token == other._token;

    public bool SharesWorkspace(PanelSubscription other, PanelSnapshot current, PanelSnapshot received) =>
        Endpoint == other.Endpoint
        && (current.SubjectId is { Length: > 0 } existing && received.SubjectId is { Length: > 0 } incoming
            ? string.Equals(existing, incoming, StringComparison.Ordinal)
            : _token == other._token);

    public async Task<PanelSnapshot> DownloadAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidDataException(response.StatusCode == HttpStatusCode.NotFound
                    ? "面板没有提供客户端订阅接口，请确认面板版本。"
                    : $"面板请求失败（HTTP {(int)response.StatusCode}）。");
            }
            await response.Content.LoadIntoBufferAsync(20 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var snapshot = await JsonSerializer.DeserializeAsync<PanelSnapshot>(stream, JsonFormat, timeout.Token)
                .ConfigureAwait(false);
            if (snapshot is not { SchemaVersion: 1, Mihomo.Proxies: not null, Mihomo.ProxyGroups: not null }
                || snapshot.Targets is null
                || snapshot.Targets.Any(target => target is null || string.IsNullOrEmpty(target.Id)
                    || string.IsNullOrEmpty(target.Name) || target.Native is null)
                || snapshot.Targets.Select(target => target.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Targets.Count)
            {
                throw new InvalidDataException("面板返回了不支持的客户端订阅数据。");
            }
            return snapshot;
        }
        catch (HttpRequestException)
        {
            throw new InvalidDataException("无法读取面板订阅，请检查网络或响应大小。");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("面板返回的客户端订阅不是有效的 JSON。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException("面板订阅请求超时。");
        }
    }
}
