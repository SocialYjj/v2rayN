using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace v2rayN.Panel;

internal sealed record PanelMihomoGroup(string Name, string Type, string? Now, string? Fixed)
{
    public string Strategy => Type switch
    {
        "Selector" => "select",
        "URLTest" => "url-test",
        "Fallback" => "fallback",
        "LoadBalance" => "load-balance",
        _ => Type,
    };
}

internal sealed class PanelMihomoSelections(int controllerPort)
{
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(1),
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    private readonly string _endpoint = $"127.0.0.1:{controllerPort}";
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public IReadOnlyList<string> GroupNames { get; private set; } = [];

    public string ConfigureController(string configuration)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(configuration));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        GroupNames = ((YamlSequenceNode)root.Children[new YamlScalarNode("proxy-groups")]).Children
            .Cast<YamlMappingNode>().Select(group => ((YamlScalarNode)group.Children[new YamlScalarNode("name")]).Value!).ToArray();
        root.Add(new YamlScalarNode("external-controller"), new YamlScalarNode(_endpoint) { Style = ScalarStyle.DoubleQuoted });
        root.Add(new YamlScalarNode("secret"), new YamlScalarNode(_secret) { Style = ScalarStyle.DoubleQuoted });
        using var writer = new StringWriter();
        yaml.Save(writer, false);
        return writer.ToString();
    }

    public async Task<Dictionary<string, PanelMihomoGroup>> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var request = AuthorizedRequest(HttpMethod.Get, "group");
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }
            var reply = await response.Content.ReadFromJsonAsync<MihomoGroups>(cancellationToken: timeout.Token).ConfigureAwait(false);
            if (reply?.Proxies is not { Count: > 0 } proxies)
            {
                return [];
            }

            var groups = new Dictionary<string, PanelMihomoGroup>(StringComparer.Ordinal);
            foreach (var group in proxies)
            {
                if (group?.Name is { Length: > 0 } name)
                {
                    groups.TryAdd(name, group);
                }
            }

            return groups;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            return [];
        }
    }

    public async Task SelectMemberAsync(string groupName, string member, CancellationToken cancellationToken)
    {
        using var request = AuthorizedRequest(HttpMethod.Put, $"proxies/{Uri.EscapeDataString(groupName)}");
        request.Content = JsonContent.Create(new { name = member });
        await ChangeSelectionAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreAutomaticAsync(string groupName, CancellationToken cancellationToken)
    {
        using var request = AuthorizedRequest(HttpMethod.Delete, $"proxies/{Uri.EscapeDataString(groupName)}");
        await ChangeSelectionAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage AuthorizedRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"http://{_endpoint}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        return request;
    }

    private static async Task ChangeSelectionAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var reply = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
            {
                throw new InvalidDataException($"Mihomo 未接受节点选择（HTTP {(int)reply.StatusCode}），请刷新后重试。");
            }
        }
        catch (HttpRequestException error)
        {
            throw new InvalidDataException("无法连接正在运行的 Mihomo 内核。", error);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException("Mihomo 响应超时，请查看当前节点后重试。", error);
        }
    }

    public static string? ResolveSelection(IReadOnlyDictionary<string, PanelMihomoGroup> groups, PanelMihomoGroup group)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { group.Name };
        while (true)
        {
            if (group.Type == "LoadBalance")
            {
                return "按连接分配";
            }
            if (group.Now is not { Length: > 0 } member || !visited.Add(member))
            {
                return null;
            }
            if (!groups.TryGetValue(member, out var nestedGroup))
            {
                return member;
            }
            group = nestedGroup;
        }
    }

    private sealed record MihomoGroups(List<PanelMihomoGroup> Proxies);
}
