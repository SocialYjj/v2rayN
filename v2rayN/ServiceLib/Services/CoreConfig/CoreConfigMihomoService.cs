using CliWrap;

namespace ServiceLib.Services.CoreConfig;

public static class CoreConfigMihomoService
{
    public static async Task<RetResult> GenerateClientConfig(CoreConfigContext context, int controllerPort)
    {
        try
        {
            var configuration = Build(context, controllerPort);
            var yaml = YamlUtils.ToYaml(configuration);
            var manager = CoreInfoManager.Instance;
            var executable = manager.GetCoreExecFile(manager.GetCoreInfo(ECoreType.mihomo), out var missing);
            if (string.IsNullOrEmpty(executable))
            {
                return new RetResult(false, missing);
            }

            // Validate before CoreManager stops the previous TUN. Do not put secrets in argv or log the YAML.
            if (!await AcceptsConfig(executable, yaml))
            {
                var tsubasa = configuration["proxies"]!.AsArray().Any(proxy => (string?)proxy?["type"] == "tsubasa");
                return new RetResult(false, tsubasa
                    ? "Mihomo 配置检查失败，请确认已安装支持 Tsubasa 的版本（如 Alpha），并检查节点参数和规则库。"
                    : "Mihomo 配置检查失败，请检查内核版本、节点参数和规则库。");
            }
            return new RetResult(true, ResUI.OperationSuccess, yaml);
        }
        catch (OperationCanceledException)
        {
            return new RetResult(false, "Mihomo 配置检查超时，请检查本地规则库。");
        }
        catch (InvalidDataException ex)
        {
            return new RetResult(false, ex.Message);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{nameof(CoreConfigMihomoService)}: {ex.GetType().Name}");
            return new RetResult(false, ResUI.FailedGenDefaultConfiguration);
        }
    }

    internal static async Task<bool> AcceptsConfig(string executable, string yaml)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var check = await Cli.Wrap(executable)
            .WithArguments(["-t", "-d", Utils.GetBinPath(""), "-f", "-"])
            .WithStandardInputPipe(PipeSource.FromString(yaml))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(timeout.Token);
        return check.ExitCode == 0;
    }

    public static JsonObject Build(CoreConfigContext context, int controllerPort)
    {
        var config = context.AppConfig;
        var inbound = config.Inbound.First();
        var tun = config.TunModeItem;
        var ipv6 = context.IsTunEnabled ? tun.EnableIPv6Address : config.ClashUIItem.EnableIPv6;
        var profile = LocalProxy(context, inbound.LocalPort);
        profile["external-controller"] = $"{Global.Loopback}:{controllerPort}";
        profile["allow-lan"] = inbound.AllowLANConn && !inbound.NewPort4LAN;
        profile["ipv6"] = ipv6;
        profile["log-level"] = config.CoreBasicItem.Loglevel switch { "none" => "silent", null or "" => "warning", var level => level };
        profile["geodata-mode"] = true;
        profile["find-process-mode"] = "strict";
        if (inbound.SniffingEnabled)
        {
            var protocols = new JsonObject();
            foreach (var protocol in inbound.DestOverride ?? [])
            {
                if (protocol is "http" or "tls" or "quic")
                {
                    protocols[protocol.ToUpperInvariant()] = new JsonObject { ["ports"] = new JsonArray("1-65535") };
                }
            }
            if (protocols.Count > 0)
            {
                profile["sniffer"] = new JsonObject
                {
                    ["enable"] = true, ["sniff"] = protocols, ["override-destination"] = !inbound.RouteOnly,
                };
            }
        }
        if (context.IsTunEnabled)
        {
            profile["tun"] = TunInbound(tun);
        }
        MihomoRouting.Apply(context, profile);
        return profile;
    }

    public static JsonObject BuildProbe(CoreConfigContext context, int port)
    {
        var profile = LocalProxy(context, port);
        profile["rules"] = new JsonArray($"MATCH,{Global.ProxyTag}");
        return profile;
    }

    private static JsonObject LocalProxy(CoreConfigContext context, int port)
    {
        if (!context.CustomOutboundContent.TryGetValue(context.Node.IndexId, out var text)
            || JsonNode.Parse(text) is not JsonObject outbound
            || outbound["proxies"] is not JsonArray proxies || outbound["proxy-groups"] is not JsonArray
            || proxies.Count(node => (string?)node?["name"] == Global.ProxyTag) != 1)
        {
            throw new InvalidDataException("未找到有效的 Mihomo 主节点，请重新同步聚合面板。");
        }
        return new JsonObject
        {
            ["mode"] = "rule", ["mixed-port"] = port, ["allow-lan"] = false, ["ipv6"] = true,
            ["proxies"] = proxies.DeepClone(), ["proxy-groups"] = outbound["proxy-groups"]!.DeepClone(),
        };
    }

    private static JsonObject TunInbound(TunModeItem tun)
    {
        var inbound = new JsonObject
        {
            ["enable"] = true,
            ["stack"] = tun.Stack.NullIfEmpty() ?? Global.TunStacks.First(),
            ["mtu"] = tun.Mtu > 0 ? tun.Mtu : Global.TunMtus.First(),
            ["auto-route"] = tun.AutoRoute,
            ["auto-detect-interface"] = true,
            ["strict-route"] = tun.StrictRoute,
            ["dns-hijack"] = tun.DnsMode == "disabled" ? new JsonArray() : new JsonArray("any:53", "tcp://any:53"),
            ["route-exclude-address"] = new JsonArray((tun.RouteExcludeAddress ?? []).Select(x => JsonValue.Create(x)).ToArray()),
        };
        if (tun.DnsMode is "disabled" or "native" or "hijack")
        {
            inbound["dns-mode"] = tun.DnsMode;
        }
        if (tun.EnableIPv6Address)
        {
            inbound["inet6-address"] = new JsonArray(tun.IPv6Address.NullIfEmpty() ?? Global.TunIPv6Address.First());
        }
        return inbound;
    }
}
