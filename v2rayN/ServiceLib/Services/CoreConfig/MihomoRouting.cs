namespace ServiceLib.Services.CoreConfig;

internal static class MihomoRouting
{
    public static void Apply(CoreConfigContext context, JsonObject profile)
    {
        var routing = context.RoutingItem;
        var entries = string.IsNullOrWhiteSpace(routing?.RuleSet) ? []
            : JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet) ?? throw new InvalidDataException("路由规则无法解析。");
        var final = Outbound(RoutingRuleUtils.GetFinalOutboundTag(routing));
        var dns = context.SimpleDnsItem;
        var direct = Servers(dns.DirectDNS ?? Global.DomainDirectDNSAddress.First());
        var remote = Servers(dns.RemoteDNS ?? Global.DomainRemoteDNSAddress.First())
            .Select(server => $"{server}#{Global.ProxyTag}").ToArray();
        var policy = new JsonObject();
        var rules = new JsonArray();
        if (context.IsTunEnabled)
        {
            // Independent fixed-port cores must not be routed back through the primary tunnel.
            var manager = CoreInfoManager.Instance;
            foreach (var core in context.ProtectCoreTypeList)
            {
                var path = manager.GetCoreExecFile(manager.GetCoreInfo(core), out _);
                if (!string.IsNullOrEmpty(path))
                {
                    rules.Add(JsonValue.Create($"{ProcessRule(path)},DIRECT"));
                }
            }
        }
        foreach (var (index, rule) in entries.Index())
        {
            if (!rule.Enabled)
            {
                continue;
            }
            try
            {
                var target = Outbound(rule.OutboundTag);
                if (rule.RuleType != ERuleType.DNS)
                {
                    AddRoutes(rules, rule, target);
                }
                if (rule.RuleType != ERuleType.Routing)
                {
                    foreach (var domain in Values(rule.Domain))
                    {
                        var key = DnsMatch(domain);
                        if (key == null)
                        {
                            if (rule.RuleType == ERuleType.DNS)
                            {
                                throw new InvalidDataException("不支持此 DNS 域名匹配方式。");
                            }
                            continue;
                        }
                        if (!policy.ContainsKey(key))
                        {
                            policy[key] = target switch
                            {
                                "DIRECT" => Strings(direct),
                                "REJECT" => new JsonArray("rcode://name_error"),
                                _ => Strings(remote),
                            };
                        }
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"第 {index + 1} 条规则不能转换为 Mihomo 规则：{ex.Message}", ex);
            }
        }

        rules.Add(JsonValue.Create($"MATCH,{final}"));
        profile["rules"] = rules;
        var resolver = new JsonObject
        {
            ["enable"] = true,
            ["ipv6"] = (bool)profile["ipv6"]! && dns.BlockAAAAQuery != true,
            ["enhanced-mode"] = dns.FakeIP == true ? "fake-ip" : "redir-host",
            ["use-hosts"] = true,
            ["use-system-hosts"] = dns.UseSystemHosts == true,
            ["default-nameserver"] = Strings(Servers(dns.BootstrapDNS ?? Global.DomainPureIPDNSAddress.First())),
            ["proxy-server-nameserver"] = Strings(direct),
            ["direct-nameserver"] = Strings(direct),
            ["nameserver"] = Strings(final == "DIRECT" ? direct : remote),
            ["nameserver-policy"] = policy,
        };
        if (dns.FakeIP == true)
        {
            if (!string.IsNullOrWhiteSpace(dns.FakeIPRange))
            {
                resolver["fake-ip-range"] = dns.FakeIPRange;
            }
            if (dns.FakeIPv6 == true && !string.IsNullOrWhiteSpace(dns.FakeIPv6Range))
            {
                resolver["fake-ip-range6"] = dns.FakeIPv6Range;
            }
        }
        else if (context.IsTunEnabled && !string.IsNullOrEmpty(context.AppConfig.TunModeItem.IPv4Address))
        {
            // Mihomo derives the TUN IPv4 /30 from this prefix even in redir-host mode.
            resolver["fake-ip-range"] = context.AppConfig.TunModeItem.IPv4Address;
        }
        var hosts = new JsonObject();
        if (dns.AddCommonHosts == true)
        {
            foreach (var (host, addresses) in Global.PredefinedHosts)
            {
                hosts[host] = Strings(addresses);
            }
        }
        foreach (var (host, addresses) in Utils.ParseHostsToDictionary(dns.Hosts))
        {
            hosts[host.RemovePrefix("full:")] = Strings(addresses);
        }
        profile["hosts"] = hosts;
        profile["dns"] = resolver;
    }

    private static string[] Servers(string addresses)
    {
        var servers = addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (servers.Length == 0 || servers.Any(value => value.Contains('#')))
        {
            throw new InvalidDataException("请检查简易 DNS 地址，Mihomo 出站由路由配置决定。");
        }
        return servers.Select(value => value == "localhost" ? "system" : value).ToArray();
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => JsonValue.Create(value)).ToArray());

    private static string Outbound(string? tag) => tag switch
    {
        Global.DirectTag => "DIRECT",
        Global.BlockTag => "REJECT",
        Global.ProxyTag or null or "" => Global.ProxyTag,
        _ => throw new InvalidDataException("仅支持代理、直连或阻断，不能自动改写指定节点。"),
    };

    private static IEnumerable<string> Values(List<string>? items) =>
        (items ?? []).Select(item => item.Trim()).Where(item => item.Length != 0 && !item.StartsWith('#'));

    private static string? DnsMatch(string domain)
    {
        if (domain.StartsWith(Global.GeoSitePrefix))
        {
            return domain;
        }
        if (domain.StartsWith("domain:"))
        {
            return "+." + domain[7..];
        }
        return domain.StartsWith("full:") ? domain[5..] : null;
    }

    private static void AddRoutes(JsonArray rules, RulesItem rule, string target)
    {
        if (rule.Protocol is { Count: > 0 } || rule.InboundTag is { Count: > 0 })
        {
            throw new InvalidDataException("协议嗅探条件或入站标签不能等价转换。");
        }
        if (RoutingRuleUtils.IsCatchAllRule(rule))
        {
            rules.Add(JsonValue.Create($"MATCH,{target}"));
            return;
        }

        var conditions = new List<string>();
        var network = rule.Network?.Trim().ToLowerInvariant();
        if (network is "tcp" or "udp")
        {
            conditions.Add("NETWORK," + network.ToUpperInvariant());
        }
        else if (network is not (null or "" or "tcp,udp" or "udp,tcp"))
        {
            throw new InvalidDataException("网络类型无效。");
        }
        if (!string.IsNullOrWhiteSpace(rule.Port))
        {
            var ports = rule.Port.Split(',', StringSplitOptions.TrimEntries);
            if (ports.Any(port => !Regex.IsMatch(port, @"\A[0-9]{1,5}(-[0-9]{1,5})?\z")))
            {
                throw new InvalidDataException("端口范围无效。");
            }
            conditions.Add("DST-PORT," + string.Join('/', ports));
        }

        // As with the sing-box generator, domain, IP and process selectors are alternatives.
        // Network and port constraints apply to every alternative, never as standalone fallbacks.
        var selectors = Values(rule.Domain).Select(DomainRule)
            .Concat(Values(rule.Ip).Select(IpRule))
            .Concat(Values(rule.Process).Select(ProcessRule));
        foreach (var selector in selectors)
        {
            var parts = conditions.Append(selector).ToArray();
            rules.Add(JsonValue.Create(Compose(parts, target)));
        }
        if (rule.Domain is not { Count: > 0 } && rule.Ip is not { Count: > 0 } && rule.Process is not { Count: > 0 }
            && conditions.Count > 0)
        {
            rules.Add(JsonValue.Create(Compose(conditions, target)));
        }
    }

    private static string Compose(IReadOnlyList<string> parts, string target)
    {
        if (parts.Count > 1)
        {
            return $"AND,(({string.Join("),(", parts)})),{target}";
        }
        var noResolve = parts[0].StartsWith("IP-CIDR") || parts[0] == "GEOIP,private";
        return $"{parts[0]},{target}" + (noResolve ? ",no-resolve" : "");
    }

    private static string MatchValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny([',', '\r', '\n']) >= 0 || value.Contains(Global.RoutingRuleComma))
        {
            throw new InvalidDataException("条件为空或包含不支持的分隔符。");
        }
        return value;
    }

    private static string DomainRule(string domain)
    {
        var colon = domain.IndexOf(':');
        if (colon < 0)
        {
            return $"DOMAIN-KEYWORD,{MatchValue(domain)}";
        }
        var kind = domain[..colon] switch
        {
            "geosite" => "GEOSITE",
            "domain" => "DOMAIN-SUFFIX",
            "full" => "DOMAIN",
            "keyword" => "DOMAIN-KEYWORD",
            "regexp" => "DOMAIN-REGEX",
            _ => throw new InvalidDataException("不支持此域名匹配方式。"),
        };
        return $"{kind},{MatchValue(domain[(colon + 1)..])}";
    }

    private static string IpRule(string value)
    {
        if (value.StartsWith(Global.GeoIPPrefix))
        {
            return $"GEOIP,{MatchValue(value[Global.GeoIPPrefix.Length..])}";
        }
        if (IPAddress.TryParse(value, out var address))
        {
            value = $"{address}/{(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}";
        }
        if (!System.Net.IPNetwork.TryParse(value, out var network))
        {
            throw new InvalidDataException("IP 或 CIDR 无效。");
        }
        var kind = network.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? "IP-CIDR" : "IP-CIDR6";
        return $"{kind},{network}";
    }

    private static string ProcessRule(string value)
    {
        var process = MatchValue(value);
        if (process is "self/" or "xray/")
        {
            throw new InvalidDataException("请使用实际的进程名或完整路径。");
        }
        if (process.Contains('/') || process.Contains('\\'))
        {
            return "PROCESS-PATH," + (Utils.IsWindows() ? process.Replace('/', '\\') : process);
        }
        return $"PROCESS-NAME,{Utils.GetExeName(process)}";
    }
}
