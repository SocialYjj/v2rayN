using System.Text.Json.Nodes;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal sealed record PanelNodePreview(PanelTarget Target, ProfileItem? Profile, JsonObject Configuration)
{
    public static PanelNodePreview Create(PanelSnapshot snapshot, PanelTarget target)
    {
        var mihomo = target.Mihomo is { } proxyName
            ? snapshot.Mihomo.Proxies.FirstOrDefault(proxy => (string?)proxy["name"] == proxyName)
            : null;
        var xray = target.Native.GetValueOrDefault("xray");
        var singBox = target.Native.GetValueOrDefault("sing-box");
        var originals = new JsonObject();
        foreach (var (name, outbound) in target.Native)
        {
            originals[name] = outbound.DeepClone();
        }
        if (mihomo is not null)
        {
            originals["mihomo"] = mihomo.DeepClone();
        }

        var configType = target.Protocol?.ToLowerInvariant() switch
        {
            "vmess" => EConfigType.VMess,
            "vless" => EConfigType.VLESS,
            "ss" or "shadowsocks" => EConfigType.Shadowsocks,
            "socks" or "socks5" or "socks4" or "socks4a" => EConfigType.SOCKS,
            "http" or "https" => EConfigType.HTTP,
            "trojan" => EConfigType.Trojan,
            "hysteria2" or "hy2" => EConfigType.Hysteria2,
            "tuic" => EConfigType.TUIC,
            "anytls" => EConfigType.Anytls,
            "naive" => EConfigType.Naive,
            "wireguard" => EConfigType.WireGuard,
            "masque" => EConfigType.MASQUE,
            _ => (EConfigType?)null,
        };
        if (configType is null || originals.Count == 0)
        {
            return new(target, null, originals);
        }

        // A detached profile keeps the stock window's existing-node initialization.
        var profile = new ProfileItem
        {
            IndexId = target.Id,
            ConfigType = configType.Value,
            CoreType = PanelPrimaryProfile.CoreFor(target) ?? ECoreType.mihomo,
            Remarks = target.Name,
            Address = target.Server ?? string.Empty,
            Port = target.RemotePort ?? 0,
        };
        if (mihomo is not null)
        {
            ReadMihomo(profile, mihomo, target.Tls);
        }
        else if (xray is not null)
        {
            ReadXray(profile, xray);
        }
        else if (singBox is not null)
        {
            ReadSingBox(profile, singBox, target.Transport);
        }
        return new(target, profile, originals);
    }

    private static void ReadMihomo(ProfileItem profile, JsonObject proxy, string? tlsLabel)
    {
        var reality = proxy["reality-opts"] as JsonObject;
        var ech = proxy["ech-opts"] as JsonObject;
        var ws = proxy["ws-opts"] as JsonObject;
        var network = Text(proxy["network"]);
        if (network == "ws" && IsTrue(ws?["v2ray-http-upgrade"]))
        {
            network = "httpupgrade";
        }
        var transport = proxy[$"{network}-opts"] as JsonObject ?? (network == "httpupgrade" ? ws : null);

        profile.Address = Text(proxy["server"]) ?? profile.Address;
        profile.Port = Integer(proxy["port"]) ?? profile.Port;
        profile.Network = NetworkForForm(network);
        profile.Password = Text(profile.ConfigType is EConfigType.VLESS or EConfigType.VMess ? proxy["uuid"] : proxy["password"]) ?? "";
        profile.Username = Text(profile.ConfigType == EConfigType.TUIC ? proxy["uuid"] : proxy["username"]) ?? "";
        profile.MuxEnabled = IsTrue(ObjectField(proxy, "smux", "enabled"));
        var usesTls = tlsLabel is not null || IsTrue(proxy["tls"]);
        profile.StreamSecurity = reality is { Count: > 0 } ? Global.StreamSecurityReality : usesTls ? Global.StreamSecurity : "";
        profile.Sni = Text(proxy["servername"] ?? proxy["sni"]);
        profile.AllowInsecure = IsTrue(proxy["skip-cert-verify"]) ? Global.StringTrue : "";
        profile.Fingerprint = Text(proxy["client-fingerprint"]);
        profile.CertSha = Text(proxy["fingerprint"]);
        profile.Alpn = Text(proxy["alpn"]) ?? "";
        profile.EchConfigList = Text(ech?["config"] ?? proxy["ech-config"]);
        profile.PublicKey = Text(reality?["public-key"] ?? reality?["publicKey"]);
        profile.ShortId = Text(reality?["short-id"] ?? reality?["shortId"]);
        profile.SpiderX = Text(reality?["spider-x"] ?? reality?["spiderX"]);
        profile.SetProtocolExtra(new ProtocolExtraItem
        {
            Flow = Text(proxy["flow"]),
            VlessEncryption = Text(proxy["encryption"]),
            AlterId = Text(proxy["alterId"]),
            VmessSecurity = Text(proxy["cipher"]),
            SsMethod = Text(proxy["cipher"]),
            Uot = IsTrue(proxy["udp-over-tcp"]),
            CongestionControl = Text(proxy["congestion-controller"]),
            Ports = Text(proxy["ports"] ?? proxy["mport"]),
            HopInterval = Text(proxy["hop-interval"]),
            SalamanderPass = Text(proxy["obfs-password"]),
            HttpHeaders = proxy["headers"]?.ToJsonString(),
            WgPublicKey = Text(proxy["public-key"]),
            WgPresharedKey = Text(proxy["pre-shared-key"]),
            WgInterfaceAddress = Text(proxy["ip"]),
            WgReserved = Text(proxy["reserved"]),
            WgMtu = Integer(proxy["mtu"]),
            WgDns = Text(proxy["dns"]),
        });
        profile.SetTransportExtra(new TransportExtraItem
        {
            RawHeaderType = Text(proxy["header-type"]),
            Host = Text(transport?["host"] ?? HeaderHost(transport) ?? proxy["host"]),
            Path = Text(transport?["path"] ?? proxy["path"]),
            XhttpMode = Text(transport?["mode"] ?? proxy["xhttp-mode"]),
            XhttpExtra = transport?["extra"]?.ToJsonString(),
            GrpcServiceName = Text(transport?["grpc-service-name"]),
            GrpcAuthority = Text(transport?["grpc-authority"]),
            GrpcMode = Text(transport?["grpc-mode"]),
        });
    }

    private static void ReadXray(ProfileItem profile, JsonObject outbound)
    {
        var settings = outbound["settings"] as JsonObject;
        var server = FirstObject(settings?["vnext"]) ?? FirstObject(settings?["servers"]) ?? settings;
        var account = FirstObject(server?["users"]);
        var stream = outbound["streamSettings"] as JsonObject;
        var security = Text(stream?["security"]);
        var tls = stream?[security == "reality" ? "realitySettings" : "tlsSettings"] as JsonObject;
        var network = Text(stream?["network"]);
        var transport = stream?[$"{network}Settings"] as JsonObject;

        profile.Address = Text(server?["address"]) ?? profile.Address;
        profile.Port = Integer(server?["port"]) ?? profile.Port;
        profile.Username = Text(account?["user"]) ?? "";
        profile.Password = Text(account?["id"] ?? account?["pass"] ?? server?["password"]) ?? "";
        profile.Network = NetworkForForm(network);
        profile.MuxEnabled = IsTrue(ObjectField(outbound, "mux", "enabled"));
        profile.StreamSecurity = security is "tls" or "reality" ? security : "";
        profile.Sni = Text(tls?["serverName"]);
        profile.PublicKey = Text(tls?["publicKey"] ?? tls?["password"]);
        profile.ShortId = Text(tls?["shortId"]);
        profile.SpiderX = Text(tls?["spiderX"]);
        profile.Fingerprint = Text(tls?["fingerprint"]);
        profile.AllowInsecure = IsTrue(tls?["allowInsecure"]) ? Global.StringTrue : "";
        profile.Alpn = Text(tls?["alpn"]) ?? "";
        profile.EchConfigList = Text(tls?["echConfigList"]);
        profile.Finalmask = stream?["finalmask"]?.ToJsonString();
        profile.SetProtocolExtra(new ProtocolExtraItem
        {
            Flow = Text(account?["flow"]),
            VlessEncryption = Text(account?["encryption"]),
            AlterId = Text(account?["alterId"]),
            VmessSecurity = Text(account?["security"]),
            SsMethod = Text(server?["method"]),
        });
        profile.SetTransportExtra(new TransportExtraItem
        {
            RawHeaderType = Text(ObjectField(transport, "header", "type")),
            Host = Text(transport?["host"] ?? HeaderHost(transport)),
            Path = Text(transport?["path"]),
            XhttpMode = Text(transport?["mode"]),
            XhttpExtra = transport?["extra"]?.ToJsonString(),
            GrpcServiceName = Text(transport?["serviceName"]),
            GrpcAuthority = Text(transport?["authority"]),
            GrpcMode = IsTrue(transport?["multiMode"]) ? Global.GrpcMultiMode : null,
        });
    }

    private static void ReadSingBox(ProfileItem profile, JsonObject outbound, string? transportLabel)
    {
        var tls = outbound["tls"] as JsonObject;
        var reality = tls?["reality"] as JsonObject;
        var transport = outbound["transport"] as JsonObject;
        profile.Address = Text(outbound["server"]) ?? profile.Address;
        profile.Port = Integer(outbound["server_port"]) ?? profile.Port;
        profile.Password = Text(profile.ConfigType is EConfigType.VLESS or EConfigType.VMess ? outbound["uuid"] : outbound["password"]) ?? "";
        profile.Username = Text(profile.ConfigType == EConfigType.TUIC ? outbound["uuid"] : outbound["username"]) ?? "";
        profile.Network = NetworkForForm(Text(transport?["type"]));
        profile.StreamSecurity = IsTrue(reality?["enabled"]) ? Global.StreamSecurityReality : IsTrue(tls?["enabled"]) ? Global.StreamSecurity : "";
        profile.Sni = Text(tls?["server_name"]);
        profile.AllowInsecure = IsTrue(tls?["insecure"]) ? Global.StringTrue : "";
        profile.Alpn = Text(tls?["alpn"]) ?? "";
        profile.Fingerprint = Text(ObjectField(tls, "utls", "fingerprint"));
        profile.PublicKey = Text(reality?["public_key"]);
        profile.ShortId = Text(reality?["short_id"]);
        profile.EchConfigList = Text(ObjectField(tls, "ech", "config"));
        profile.SetProtocolExtra(new ProtocolExtraItem
        {
            NaiveQuic = IsTrue(outbound["quic"]) || transportLabel == "H3",
            InsecureConcurrency = Integer(outbound["insecure_concurrency"]),
            CongestionControl = Text(outbound["congestion_control"]),
            Flow = Text(outbound["flow"]),
            AlterId = Text(outbound["alter_id"]),
            VmessSecurity = Text(outbound["security"]),
            SsMethod = Text(outbound["method"]),
            Ports = Text(outbound["server_ports"]),
            HopInterval = Text(outbound["hop_interval"]),
            SalamanderPass = Text(ObjectField(outbound, "obfs", "password")),
            MasquePath = Text(outbound["path"]),
            MasqueHeaders = outbound["headers"]?.ToJsonString(),
        });
        profile.SetTransportExtra(new TransportExtraItem
        {
            Host = Text(transport?["host"] ?? HeaderHost(transport)),
            Path = Text(transport?["path"]),
            GrpcServiceName = Text(transport?["service_name"]),
        });
    }

    private static string NetworkForForm(string? network) => network is null or "" or "tcp" ? Global.DefaultNetwork : network;
    private static JsonObject? FirstObject(JsonNode? node) => node is JsonArray { Count: > 0 } array ? array[0] as JsonObject : null;
    private static JsonNode? ObjectField(JsonObject? parent, string objectName, string key) => (parent?[objectName] as JsonObject)?[key];
    private static JsonNode? HeaderHost(JsonObject? transport) => ObjectField(transport, "headers", "Host") ?? ObjectField(transport, "headers", "host");
    private static int? Integer(JsonNode? value) => int.TryParse(Text(value), out var number) ? number : null;
    private static bool IsTrue(JsonNode? value) => bool.TryParse(Text(value), out var enabled) && enabled;
    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue value => value.ToString(),
        JsonArray values => string.Join(",", values.OfType<JsonValue>().Select(value => value.ToString())),
        _ => null,
    };
}
