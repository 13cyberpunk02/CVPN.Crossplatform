using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CVPN.Models;
using CVPN.Models.Enums;

namespace CVPN.Services;

/// <summary>
/// Собирает config.json под sing-box 1.12+.
///
/// Что важно знать про эту версию:
///  • geosite/geoip удалены - вместо них удалённые rule-set в формате .srs;
///  • спецвыходы block/dns устарели - вместо них действия правил reject/hijack-dns;
///  • legacy-поля inbound (sniff, domain_strategy) заменены действием sniff в маршрутах;
///  • DNS-серверы описываются новым форматом с полями type/server.
/// </summary>
public static class ConfigBuilder
{
    /// <summary>Тег селектора. На него смотрят все правила маршрутизации.</summary>
    public const string ProxyTag = "proxy";

    /// <summary>Автовыбор быстрейшего сервера (urltest).</summary>
    public const string AutoTag = "auto";

    public const string DirectTag = "direct";

    /// <summary>Локальный SOCKS ByeDPI (ciadpi), в который заворачиваются выбранные правила.</summary>
    public const string ByeDpiTag = "byedpi";

    /// <summary>
    /// Имена, которые всегда живут в этой же машине или в этой же локальной сети.
    /// Их нельзя отдавать прокси: удалённый сервер не знает ни «localhost», ни
    /// «nas.lan» и в лучшем случае не откроет ничего, в худшем - откроет чужое.
    /// </summary>
    public static readonly string[] LocalSuffixes = ["localhost", "local", "lan", "home.arpa"];

    /// <summary>Адреса петли: трафик к собственной машине не должен покидать её никогда.</summary>
    public static readonly string[] LoopbackCidrs = ["127.0.0.0/8", "::1/128"];

    /// <summary>IPv6-адрес TUN из официального примера sing-box (ULA, в интернет не маршрутизируется).</summary>
    public const string TunIpv6Address = "fdfe:dcba:9876::1/126";

    /// <summary>ByeDPI участвует в конфиге, только если включён и указан файл.</summary>
    public static bool ByeDpiActive(AppSettings s) =>
        s.ByeDpiEnabled && !string.IsNullOrWhiteSpace(s.ByeDpiPath);

    private const string GeositeBase = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set";
    private const string GeoipBase = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set";

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Все серверы попадают в конфиг сразу, а выбор делает селектор с тегом proxy.
    /// Благодаря этому переключение сервера идёт через Clash API за миллисекунды,
    /// без перезапуска ядра и обрыва туннеля.
    /// </summary>
    public static string Build(
        IReadOnlyList<ServerProfile> profiles,
        ServerProfile active,
        RoutingProfile routing,
        AppSettings settings)
    {
        var servers = profiles.Count > 0 ? profiles : [active];
        var tags = BuildTags(servers);

        var activeTag = tags.TryGetValue(active, out var t) ? t : tags.Values.First();

        var rulesList = routing.Rules.Where(r => r.Enabled).ToList();
        var ruleSets = new JsonArray();
        var seenSets = new HashSet<string>(StringComparer.Ordinal);

        var dns = BuildDns(rulesList, settings, ruleSets, seenSets);
        var route = BuildRoute(rulesList, routing, settings, ruleSets, seenSets);

        var outbounds = new JsonArray();
        var endpoints = new JsonArray();

        foreach (var server in servers)
        {
            // Tailscale в sing-box - эндпоинт, а не outbound, но по тегу его можно
            // ставить в селектор и urltest наравне с обычными серверами
            if (server.IsTailscale)
            {
                endpoints.AddNode(BuildTailscale(server, tags[server]));
                continue;
            }

            var outbound = BuildOutbound(server);
            outbound["tag"] = tags[server];
            outbounds.AddNode(outbound);
        }

        // Устройства tailnet доступны всегда, какой бы сервер ни был выбран: их адреса
        // и имена *.ts.net идут в Tailscale, а не в общий селектор. Если узлов
        // несколько - через выбранный, иначе через первый
        var tailnet = active.IsTailscale ? active : servers.FirstOrDefault(s => s.IsTailscale);
        if (tailnet is not null) RouteTailnet(route, dns, tags[tailnet]);

        var members = new JsonArray();
        var hasAuto = servers.Count > 1;

        if (hasAuto)
        {
            members.AddNode(AutoTag);

            outbounds.AddNode(new JsonObject
            {
                ["type"] = "urltest",
                ["tag"] = AutoTag,
                ["outbounds"] = new JsonArray(servers.Select(x => (JsonNode)tags[x]!).ToArray()),
                ["url"] = "https://cp.cloudflare.com/generate_204",
                ["interval"] = "3m",
                ["tolerance"] = 50
            });
        }

        foreach (var server in servers) members.AddNode(tags[server]);

        outbounds.AddNode(new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = ProxyTag,
            ["outbounds"] = members,
            ["default"] = settings.AutoSelectFastest && hasAuto ? AutoTag : activeTag,
            ["interrupt_exist_connections"] = false
        });

        outbounds.AddNode(new JsonObject { ["type"] = "direct", ["tag"] = DirectTag });

        if (ByeDpiActive(settings))
        {
            outbounds.AddNode(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = ByeDpiTag,
                ["server"] = ByeDpiArguments.LoopbackAddress,
                ["server_port"] = settings.ByeDpiPort,
                ["version"] = "5"
            });
        }

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["level"] = settings.LogLevel,
                ["timestamp"] = true
            },
            ["dns"] = dns,
            ["inbounds"] = BuildInbounds(settings),
            ["outbounds"] = outbounds,
            ["route"] = route,
            ["experimental"] = new JsonObject
            {
                ["cache_file"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["path"] = AppPaths.CacheFile
                },
                ["clash_api"] = new JsonObject
                {
                    ["external_controller"] = $"127.0.0.1:{settings.ClashApiPort}"
                }
            }
        };

        if (endpoints.Count > 0) root["endpoints"] = endpoints;

        if (OperatingSystem.IsAndroid()) AdaptForAndroid(root, AndroidSystemDns);

        return root.ToJsonString(Pretty);
    }

    // ===================== Tailscale =====================

    /// <summary>Адреса узлов tailnet: CGNAT-диапазон и ULA-префикс Tailscale.</summary>
    public static readonly string[] TailnetCidrs = ["100.64.0.0/10", "fd7a:115c:a1e0::/48"];

    /// <summary>Имена MagicDNS. У Headscale домен свой - тогда устройства доступны по адресам.</summary>
    public const string TailnetDomain = "ts.net";

    public const string TailnetDnsTag = "dns-tailnet";

    /// <summary>
    /// Каталог состояния узла: ключи и вход. Свой на каждый профиль - иначе два
    /// профиля делили бы одно устройство. Имя - StateId, а не имя профиля:
    /// переименование не должно означать новый вход.
    /// </summary>
    public static string TailscaleStateDir(ServerProfile p) =>
        Path.Combine(AppPaths.TailscaleDir, string.IsNullOrWhiteSpace(p.StateId) ? SafeName(p.Name) : p.StateId);

    private static JsonObject BuildTailscale(ServerProfile p, string tag)
    {
        var state = TailscaleStateDir(p);

        var endpoint = new JsonObject
        {
            ["type"] = "tailscale",
            ["tag"] = tag,
            ["state_directory"] = state,
            // Иначе ядро создаст папку Taildrop в своём рабочем каталоге
            ["taildrop_directory"] = Path.Combine(state, "taildrop"),
            ["accept_routes"] = p.AcceptRoutes,
            ["domain_resolver"] = DomainResolver()
        };

        if (!string.IsNullOrWhiteSpace(p.AuthKey)) endpoint["auth_key"] = p.AuthKey.Trim();
        if (!string.IsNullOrWhiteSpace(p.ControlUrl)) endpoint["control_url"] = p.ControlUrl.Trim();
        if (!string.IsNullOrWhiteSpace(p.ExitNode)) endpoint["exit_node"] = p.ExitNode.Trim();
        if (!string.IsNullOrWhiteSpace(p.DeviceName)) endpoint["hostname"] = p.DeviceName.Trim();

        return endpoint;
    }

    private static void RouteTailnet(JsonObject route, JsonObject dns, string tag)
    {
        // Сразу после перехвата DNS: до «частные адреса - напрямую», куда мог бы
        // попасть CGNAT-диапазон, и до правил пользователя
        if (route["rules"] is JsonArray rules)
        {
            var at = Math.Min(2, rules.Count);
            rules.Insert(at, new JsonObject
            {
                ["domain_suffix"] = new JsonArray(TailnetDomain),
                ["outbound"] = tag
            });
            rules.Insert(at, new JsonObject
            {
                ["ip_cidr"] = new JsonArray(TailnetCidrs.Select(x => (JsonNode)x).ToArray()),
                ["outbound"] = tag
            });
        }

        // MagicDNS спрашиваем у самого узла; остальные имена он не знает - только *.ts.net
        if (dns["servers"] is JsonArray servers)
        {
            servers.AddNode(new JsonObject
            {
                ["type"] = "tailscale",
                ["tag"] = TailnetDnsTag,
                ["endpoint"] = tag
            });
        }

        if (dns["rules"] is JsonArray dnsRules)
        {
            dnsRules.Insert(0, new JsonObject
            {
                ["domain_suffix"] = new JsonArray(TailnetDomain),
                ["server"] = TailnetDnsTag
            });
        }
    }

    /// <summary>Имя каталога из произвольного имени профиля: без разделителей и запрещённых символов.</summary>
    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray()).Trim('-', '.');
        return safe.Length > 0 ? safe : "tailscale";
    }

    /// <summary>
    /// DNS-сервер сети, к которой подключён телефон. Задаёт голова Android перед
    /// сборкой конфига (из LinkProperties активной сети); пусто - запасной 1.1.1.1.
    /// </summary>
    public static string AndroidSystemDns { get; set; } = "";

    /// <summary>
    /// Конфиг для Android. TUN там держит VpnService, а ядро - обычный процесс
    /// приложения без прав и без платформенного интерфейса libbox, поэтому:
    ///   - входа tun нет: трафик приходит из tun2socks на mixed-порт;
    ///   - auto_detect_interface выключен: netlink приложениям закрыт, а петли
    ///     и так нет - приложение исключено из собственного VPN;
    ///   - поиска процессов нет: чужие процессы Android приложению не показывает;
    ///   - локальный резолвер - UDP на DNS сети: у Go-сборки нет /etc/resolv.conf.
    /// Отдельный проход по готовому JSON - чтобы проверять тестами на любой ОС.
    /// </summary>
    internal static void AdaptForAndroid(JsonObject root, string systemDns)
    {
        if (root["inbounds"] is JsonArray inbounds)
        {
            foreach (var tun in inbounds.OfType<JsonObject>()
                         .Where(i => i["type"]?.GetValue<string>() == "tun").ToList())
                inbounds.Remove(tun);
        }

        if (root["route"] is JsonObject route)
        {
            route.Remove("auto_detect_interface");
            route.Remove("find_process");

            if (route["rules"] is JsonArray rules)
            {
                foreach (var rule in rules.OfType<JsonObject>().Where(r => r.ContainsKey("process_name")).ToList())
                    rules.Remove(rule);
            }
        }

        if (root["dns"]?["servers"] is JsonArray servers)
        {
            foreach (var server in servers.OfType<JsonObject>()
                         .Where(s => s["type"]?.GetValue<string>() == "local"))
            {
                server["type"] = "udp";
                server["server"] = string.IsNullOrWhiteSpace(systemDns) ? "1.1.1.1" : systemDns;
            }
        }
    }

    public static string Write(
        IReadOnlyList<ServerProfile> profiles,
        ServerProfile active,
        RoutingProfile routing,
        AppSettings settings)
    {
        AppPaths.EnsureCreated();
        File.WriteAllText(AppPaths.GeneratedConfig, Build(profiles, active, routing, settings));
        return AppPaths.GeneratedConfig;
    }

    /// <summary>
    /// Тег outbound'а строится из названия профиля. Ядру нужны уникальные теги,
    /// поэтому совпадения получают числовой суффикс.
    /// </summary>
    public static Dictionary<ServerProfile, string> BuildTags(IReadOnlyList<ServerProfile> profiles)
    {
        var result = new Dictionary<ServerProfile, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProxyTag, AutoTag, DirectTag, ByeDpiTag };

        foreach (var profile in profiles)
        {
            var basis = Sanitize(profile.Name.Length > 0 ? profile.Name : profile.Host);
            var tag = basis;

            for (var n = 2; !used.Add(tag); n++) tag = $"{basis}-{n}";

            result[profile] = tag;
        }

        return result;
    }

    private static string Sanitize(string value)
    {
        var safe = new string(value
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray()).Trim('-');

        while (safe.Contains("--", StringComparison.Ordinal))
            safe = safe.Replace("--", "-", StringComparison.Ordinal);

        return safe.Length > 0 ? safe : "server";
    }

    /// <summary>
    /// Адрес самого прокси-сервера обязан резолвиться мимо туннеля, иначе получается
    /// замкнутый круг. В 1.12+ это делается полем domain_resolver на outbound'е -
    /// DNS-правило с outbound:"any" устарело и удалено в 1.13.
    /// </summary>
    private static JsonObject DomainResolver() => new()
    {
        ["server"] = "dns-local",
        ["strategy"] = "prefer_ipv4"
    };

    private static JsonObject BuildOutbound(ServerProfile p)
    {
        var outbound = BuildProtocolOutbound(p);
        outbound["domain_resolver"] = DomainResolver();
        return outbound;
    }

    private static JsonObject BuildProtocolOutbound(ServerProfile p) => p.Protocol switch
    {
        ProtocolKind.VlessReality => Vless(p, reality: true),
        ProtocolKind.VlessWs => Vless(p, reality: false),
        ProtocolKind.VlessXhttp => VlessXhttp(p),
        ProtocolKind.AnyTls => AnyTls(p),
        ProtocolKind.Naive => Naive(p),
        _ => throw new NotSupportedException(Localization.Loc.T("Config_UnsupportedProtocol", p.Protocol))
    };

    private static JsonObject Vless(ServerProfile p, bool reality)
    {
        var tls = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = string.IsNullOrWhiteSpace(p.Sni) ? p.Host : p.Sni,
            ["utls"] = Utls(TlsFingerprint.ForVless(p.Fingerprint))
        };

        if (reality)
        {
            tls["reality"] = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = p.PublicKey,
                ["short_id"] = p.ShortId
            };
        }

        var outbound = new JsonObject
        {
            ["type"] = "vless",
            ["server"] = p.Host,
            ["server_port"] = p.Port,
            ["uuid"] = p.Uuid,
            ["tls"] = tls
        };

        if (reality && !string.IsNullOrWhiteSpace(p.Flow))
            outbound["flow"] = p.Flow;

        if (!reality)
        {
            outbound["transport"] = new JsonObject
            {
                ["type"] = "ws",
                ["path"] = string.IsNullOrWhiteSpace(p.Path) ? "/" : p.Path,
                ["headers"] = new JsonObject
                {
                    ["Host"] = string.IsNullOrWhiteSpace(p.Sni) ? p.Host : p.Sni
                }
            };
        }

        return outbound;
    }

    /// <summary>
    /// VLESS поверх XHTTP. Транспорта нет в официальном sing-box: его добавляют
    /// форки ядра. Если ядро без него, проверка конфигурации скажет об этом
    /// до запуска - отдельно ничего ловить не нужно.
    ///
    /// Reality включается по наличию публичного ключа: XHTTP работает
    /// и поверх reality, и поверх обычного TLS.
    /// </summary>
    private static JsonObject VlessXhttp(ServerProfile p)
    {
        var tls = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = string.IsNullOrWhiteSpace(p.Sni) ? p.Host : p.Sni,
            ["utls"] = Utls(TlsFingerprint.ForVless(p.Fingerprint))
        };

        if (!string.IsNullOrWhiteSpace(p.PublicKey))
        {
            tls["reality"] = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = p.PublicKey,
                ["short_id"] = p.ShortId
            };
        }

        var transport = new JsonObject
        {
            ["type"] = "xhttp",
            ["path"] = string.IsNullOrWhiteSpace(p.Path) ? "/" : p.Path,
            ["mode"] = string.IsNullOrWhiteSpace(p.Mode) ? "auto" : p.Mode
        };

        if (!string.IsNullOrWhiteSpace(p.HttpHost)) transport["host"] = p.HttpHost;

        return new JsonObject
        {
            ["type"] = "vless",
            ["server"] = p.Host,
            ["server_port"] = p.Port,
            ["uuid"] = p.Uuid,
            ["tls"] = tls,
            ["transport"] = transport
        };
    }

    private static JsonObject Utls(string fingerprint) => new()
    {
        ["enabled"] = true,
        ["fingerprint"] = fingerprint
    };

    /// <summary>
    /// AnyTLS получает uTLS только по явному выбору: раньше его не было вовсе,
    /// и включать молча - значит менять поведение рабочих профилей.
    /// </summary>
    private static JsonObject AnyTls(ServerProfile p)
    {
        var outbound = AnyTlsBase(p);

        if (TlsFingerprint.Normalize(p.Fingerprint) is { Length: > 0 } fp)
            outbound["tls"]!["utls"] = Utls(fp);

        return outbound;
    }

    private static JsonObject AnyTlsBase(ServerProfile p) => new()
    {
        ["type"] = "anytls",
        ["server"] = p.Host,
        ["server_port"] = p.Port,
        ["password"] = p.Password,
        ["idle_session_check_interval"] = "30s",
        ["idle_session_timeout"] = "30s",
        ["min_idle_session"] = 4,
        ["tls"] = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = string.IsNullOrWhiteSpace(p.Sni) ? p.Host : p.Sni
        }
    };

    /// <summary>
    /// Naive идёт через Cronet (сетевой стек Chromium). На Windows рядом с sing-box.exe
    /// обязан лежать libcronet.dll, иначе ядро не запустится. TLS-опции здесь урезаны:
    /// insecure, alpn, utls и reality Cronet не принимает.
    /// </summary>
    private static JsonObject Naive(ServerProfile p) => new()
    {
        ["type"] = "naive",
        ["server"] = p.Host,
        ["server_port"] = p.Port,
        ["username"] = p.Username,
        ["password"] = p.Password,
        ["tls"] = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = string.IsNullOrWhiteSpace(p.Sni) ? p.Host : p.Sni
        }
    };

    private static JsonArray BuildInbounds(AppSettings s)
    {
        var inbounds = new JsonArray(
            new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = "mixed-in",
                ["listen"] = "127.0.0.1",
                ["listen_port"] = s.MixedPort
            }
        );

        if (s.TunEnabled)
        {
            inbounds.Insert(0, new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["address"] = s.TunIpv6
                    ? new JsonArray("172.19.0.1/30", TunIpv6Address)
                    : new JsonArray("172.19.0.1/30"),
                ["mtu"] = 9000,
                ["auto_route"] = true,
                ["strict_route"] = s.StrictRoute,
                ["stack"] = "mixed"
            });
        }

        return inbounds;
    }


    private static JsonObject BuildRoute(
        List<RouteRule> rules, RoutingProfile routing, AppSettings settings,
        JsonArray ruleSets, HashSet<string> seen)
    {
        var byeDpi = ByeDpiActive(settings);

        var routeRules = new JsonArray(
            new JsonObject { ["action"] = "sniff" },
            new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" }
        );

        if (byeDpi)
        {
            routeRules.AddNode(new JsonObject
            {
                ["process_name"] = new JsonArray(Path.GetFileName(settings.ByeDpiPath)),
                ["outbound"] = DirectTag
            });
        }

        routeRules.AddNode(new JsonObject
        {
            ["ip_cidr"] = new JsonArray(LoopbackCidrs.Select(x => (JsonNode)x).ToArray()),
            ["outbound"] = DirectTag
        });

        routeRules.AddNode(new JsonObject
        {
            ["domain_suffix"] = new JsonArray(LocalSuffixes.Select(x => (JsonNode)x).ToArray()),
            ["outbound"] = DirectTag
        });

        routeRules.AddNode(new JsonObject { ["ip_is_private"] = true, ["outbound"] = DirectTag });

        if (settings is { TunEnabled: true, TunIpv6: true })
        {
            routeRules.AddNode(new JsonObject { ["ip_version"] = 6, ["action"] = "reject" });
        }

        foreach (var rule in rules)
        {
            var node = ToRouteRule(rule, ruleSets, seen, byeDpi);
            if (node is null) continue;

            if (byeDpi && settings.ByeDpiBlockQuic && rule.Action == RouteAction.ByeDpi)
                routeRules.AddNode(QuicTwin(node));

            routeRules.AddNode(node);
        }

        var route = new JsonObject
        {
            ["rules"] = routeRules,
            ["rule_set"] = ruleSets,
            ["final"] = routing.ProxyByDefault ? ProxyTag : DirectTag,
            ["auto_detect_interface"] = true,
            ["default_domain_resolver"] = "dns-local"
        };

        if (byeDpi) route["find_process"] = true;

        ApplyKillSwitchMark(route, settings, OperatingSystem.IsLinux());

        return route;
    }

    /// <summary>
    /// Kill switch на Linux пропускает только помеченный трафик ядра (см. NftKillSwitch).
    /// На Windows правило брандмауэра стоит на программу, метка там не нужна.
    /// Платформа передаётся параметром - чтобы проверять это тестом на любой ОС.
    /// </summary>
    internal static void ApplyKillSwitchMark(JsonObject route, AppSettings settings, bool linux)
    {
        if (linux && settings.KillSwitch) route["default_mark"] = NftKillSwitch.Mark;
    }

    private static JsonObject? ToRouteRule(
        RouteRule rule, JsonArray ruleSets, HashSet<string> seen, bool byeDpiActive)
    {
        var value = rule.Value.Trim();
        if (value.Length == 0) return null;

        var node = new JsonObject();

        switch (rule.Match)
        {
            case MatchKind.Geosite:
            {
                var tag = $"geosite-{value}";
                AddRemoteRuleSet(ruleSets, seen, tag, $"{GeositeBase}/{tag}.srs");
                node["rule_set"] = new JsonArray(tag);
                break;
            }
            case MatchKind.Geoip:
            {
                var tag = $"geoip-{value.ToLowerInvariant()}";
                AddRemoteRuleSet(ruleSets, seen, tag, $"{GeoipBase}/{tag}.srs");
                node["rule_set"] = new JsonArray(tag);
                break;
            }
            case MatchKind.Domain:
                node["domain"] = new JsonArray(value);
                break;
            case MatchKind.DomainSuffix:
                node["domain_suffix"] = new JsonArray(value);
                break;
            case MatchKind.DomainKeyword:
                node["domain_keyword"] = new JsonArray(value);
                break;
            case MatchKind.Process:
                node["process_name"] = new JsonArray(value);
                break;

            case MatchKind.RuleSetRemote:
            {
                var tag = SetTag(value);
                AddRemoteRuleSet(ruleSets, seen, tag, value);
                node["rule_set"] = new JsonArray(tag);
                break;
            }

            case MatchKind.RuleSetLocal:
            {
                var tag = SetTag(value);
                AddLocalRuleSet(ruleSets, seen, tag, value);
                node["rule_set"] = new JsonArray(tag);
                break;
            }
            default:
                return null;
        }

        if (rule.Action == RouteAction.Block)
            node["action"] = "reject";
        else
            node["outbound"] = OutboundFor(rule.Action, byeDpiActive);

        return node;
    }

    private static JsonObject QuicTwin(JsonObject original)
    {
        var twin = (JsonObject)original.DeepClone();

        twin.Remove("outbound");
        twin["network"] = "udp";
        twin["port"] = new JsonArray(443);
        twin["action"] = "reject";

        return twin;
    }

    /// <summary>
    /// «Через ByeDPI» при выключенном ByeDPI превращается в обычный прокси: лучше,
    /// чтобы сайт открывался через туннель, чем правило ссылалось на несуществующий
    /// выход, и ядро отказалось запускаться.
    /// </summary>
    private static string OutboundFor(RouteAction action, bool byeDpiActive) => action switch
    {
        RouteAction.Direct => DirectTag,
        RouteAction.ByeDpi when byeDpiActive => ByeDpiTag,
        _ => ProxyTag
    };

    /// <summary>
    /// Тег набора выводится из имени файла: ядро требует уникальный идентификатор,
    /// а полный URL или путь для этого не годятся.
    /// </summary>
    private static string SetTag(string source)
    {
        var name = source.Split('/', '\\').LastOrDefault() ?? source;

        if (name.EndsWith(".srs", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray())
            .Trim('-');

        return safe.Length > 0 ? safe : $"set-{Math.Abs(source.GetHashCode()):x}";
    }

    private static void AddLocalRuleSet(JsonArray sets, HashSet<string> seen, string tag, string path)
    {
        if (!seen.Add(tag)) return;

        sets.AddNode(new JsonObject
        {
            ["type"] = "local",
            ["tag"] = tag,
            ["format"] = "binary",
            ["path"] = path
        });
    }

    private static void AddRemoteRuleSet(JsonArray sets, HashSet<string> seen, string tag, string url)
    {
        if (!seen.Add(tag)) return;

        sets.AddNode(new JsonObject
        {
            ["type"] = "remote",
            ["tag"] = tag,
            ["format"] = "binary",
            ["url"] = url,
            ["download_detour"] = ProxyTag,
            ["update_interval"] = "7d"
        });
    }


    /// <summary>
    /// Домены, которые ходят напрямую, и резолвиться должны локально.
    /// Иначе запрос уходит через туннель, сайт с геобалансировкой отдаёт адрес
    /// ближайшего к выходной ноде узла - и «прямое» соединение приезжает
    /// на зарубежный сервер. Заодно это утечка: провайдер прокси иначе
    /// видит все DNS-запросы, включая к прямым сайтам.
    /// </summary>
    private static JsonObject BuildDns(
        List<RouteRule> rules, AppSettings s, JsonArray ruleSets, HashSet<string> seen)
    {
        var dnsRules = new JsonArray(
            new JsonObject
            {
                ["domain_suffix"] = new JsonArray(LocalSuffixes.Select(x => (JsonNode)x).ToArray()),
                ["server"] = "dns-local"
            }
        );

        if (s is { TunEnabled: true, TunIpv6: true })
        {
            dnsRules.AddNode(new JsonObject
            {
                ["query_type"] = new JsonArray("AAAA"),
                ["action"] = "predefined",
                ["rcode"] = "NOERROR"
            });
        }

        foreach (var rule in rules.Where(r => r.Action == RouteAction.Direct))
        {
            var node = ToDnsRule(rule, ruleSets, seen);
            if (node is not null) dnsRules.AddNode(node);
        }

        return new JsonObject
        {
            ["servers"] = new JsonArray(
                RemoteDnsServer(s),
                new JsonObject
                {
                    ["tag"] = "dns-local",
                    ["type"] = "local"
                }
            ),
            ["rules"] = dnsRules,
            ["final"] = "dns-remote",
            ["strategy"] = "prefer_ipv4",
            ["independent_cache"] = true
        };
    }

    /// <summary>
    /// Транспорт удалённого резолвера выводится из схемы адреса. По умолчанию DoH:
    /// он идёт по 443 порту и проходит везде, тогда как DoT (853) через прокси
    /// часто висит до таймаута - провайдеры и сами прокси-серверы его режут.
    ///
    ///   https://1.1.1.1/dns-query  - DoH, значение по умолчанию
    ///   tls://1.1.1.1              - DoT
    ///   quic://1.1.1.1             - DoQ
    ///   udp://1.1.1.1              - обычный DNS, шифрования нет
    /// </summary>
    private static JsonObject RemoteDnsServer(AppSettings s)
    {
        var raw = s.RemoteDns.Trim();
        var type = "https";
        var host = raw;
        var path = "/dns-query";
        var port = 0;

        if (raw.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            host = uri.Host;

            type = uri.Scheme.ToLowerInvariant() switch
            {
                "tls" or "dot" => "tls",
                "quic" or "doq" => "quic",
                "h3" => "h3",
                "udp" or "dns" => "udp",
                "tcp" => "tcp",
                _ => "https"
            };

            if (uri.AbsolutePath.Length > 1) path = uri.AbsolutePath;
            if (!uri.IsDefaultPort) port = uri.Port;
        }

        var node = new JsonObject
        {
            ["tag"] = "dns-remote",
            ["type"] = type,
            ["server"] = host,
            ["detour"] = ProxyTag
        };

        if (type is "https" or "h3") node["path"] = path;
        if (port > 0) node["server_port"] = port;

        return node;
    }

    /// <summary>
    /// В DNS-правило можно перенести только доменные условия: на момент запроса
    /// адрес ещё неизвестен, поэтому geoip и process_name здесь бессмысленны.
    /// </summary>
    /// <summary>
    /// В DNS-правило переносятся только те условия, которые заведомо доступны
    /// на старте ядра.
    ///
    /// Удалённые наборы (geosite и rule_set по ссылке) сюда не попадают: на момент
    /// инициализации DNS-правил файл ещё не скачан, и ядро падает с «rule-set not
    /// found». Маршруты это переживают - они начинают совпадать после загрузки, -
    /// а DNS-правила требуют набор сразу.
    ///
    /// Локальные наборы переносятся: файл лежит на диске и доступен всегда.
    /// </summary>
    private static JsonObject? ToDnsRule(RouteRule rule, JsonArray ruleSets, HashSet<string> seen)
    {
        var value = rule.Value.Trim();
        if (value.Length == 0) return null;

        var node = new JsonObject();

        switch (rule.Match)
        {
            case MatchKind.Domain:
                node["domain"] = new JsonArray(value);
                break;
            case MatchKind.DomainSuffix:
                node["domain_suffix"] = new JsonArray(value);
                break;
            case MatchKind.DomainKeyword:
                node["domain_keyword"] = new JsonArray(value);
                break;
            case MatchKind.RuleSetLocal:
            {
                var tag = SetTag(value);
                AddLocalRuleSet(ruleSets, seen, tag, value);
                node["rule_set"] = new JsonArray(tag);
                break;
            }
            default:
                return null;
        }

        node["server"] = "dns-local";
        return node;
    }

    /// <summary>
    /// Добавить узел в массив. У JsonArray есть и Add&lt;T&gt;(T), и Add(JsonNode?), и для
    /// JsonObject или строки C# выбирает обобщённый - он работает через рефлексию и
    /// при обрезке сборки может сломаться. Здесь всегда необобщённый: строки и числа
    /// становятся JsonValue через неявное приведение, без рефлексии.
    /// </summary>
    private static void AddNode(this JsonArray array, JsonNode? node) => array.Add(node);
}