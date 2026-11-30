using System.Text.Json.Nodes;
using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Services;
using CVPN.Tunnel;
using CVPN.ViewModels;

namespace CVPN.Tests;

/// <summary>Профиль Tailscale: конфиг ядра, возможности ядра, редактор и вход.</summary>
// ConfigBuilder берёт пути из статического AppPaths - последовательно с теми, кто его меняет
[Collection("SecretState")]
public class TailscaleTests
{
    private static ServerProfile Home() => new()
    {
        Name = "Home exit",
        Protocol = ProtocolKind.Tailscale,
        AuthKey = "tskey-auth-kTEST-0123456789abcdef",
        ExitNode = "home-server",
        ControlUrl = "https://headscale.example.net",
        AcceptRoutes = true,
        DeviceName = "cvpn-laptop",
        StateId = "a1b2c3"
    };

    private static JsonObject Build(IReadOnlyList<ServerProfile> profiles, ServerProfile active) =>
        JsonNode.Parse(ConfigBuilder.Build(profiles, active, new RoutingProfile { Name = "set", ProxyByDefault = true },
            new AppSettings { TunEnabled = true }))!.AsObject();

    private static IEnumerable<JsonObject> Items(JsonNode? array) => array?.AsArray().OfType<JsonObject>() ?? [];

    // ===================== конфиг =====================

    [Fact]
    public void Tailscale_is_an_endpoint_that_the_selector_can_pick()
    {
        var vless = TestData.Reality("Amsterdam");
        var home = Home();

        var config = Build([vless, home], vless);
        var tags = ConfigBuilder.BuildTags([vless, home]);

        var endpoint = Assert.Single(Items(config["endpoints"]));
        Assert.Equal("tailscale", endpoint["type"]!.GetValue<string>());
        Assert.Equal(tags[home], endpoint["tag"]!.GetValue<string>());
        Assert.DoesNotContain(Items(config["outbounds"]), o => o["tag"]!.GetValue<string>() == tags[home]);

        var selector = Items(config["outbounds"]).Single(o => o["tag"]!.GetValue<string>() == ConfigBuilder.ProxyTag);
        Assert.Contains(tags[home], selector["outbounds"]!.AsArray().Select(n => n!.GetValue<string>()));
        var auto = Items(config["outbounds"]).Single(o => o["tag"]!.GetValue<string>() == ConfigBuilder.AutoTag);
        Assert.Contains(tags[home], auto["outbounds"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Endpoint_carries_the_profile_settings_and_its_own_state_directory()
    {
        var home = Home();
        var endpoint = Assert.Single(Items(Build([home], home)["endpoints"]));

        var state = Path.Combine(AppPaths.TailscaleDir, "a1b2c3");
        Assert.Equal(state, endpoint["state_directory"]!.GetValue<string>());
        Assert.Equal(Path.Combine(state, "taildrop"), endpoint["taildrop_directory"]!.GetValue<string>());
        Assert.Equal("tskey-auth-kTEST-0123456789abcdef", endpoint["auth_key"]!.GetValue<string>());
        Assert.Equal("home-server", endpoint["exit_node"]!.GetValue<string>());
        Assert.Equal("https://headscale.example.net", endpoint["control_url"]!.GetValue<string>());
        Assert.Equal("cvpn-laptop", endpoint["hostname"]!.GetValue<string>());
        Assert.True(endpoint["accept_routes"]!.GetValue<bool>());
    }

    [Fact]
    public void Empty_fields_are_left_to_sing_box_defaults()
    {
        // Без ключа ядро даст ссылку для входа, без control_url - серверы Tailscale
        var bare = new ServerProfile { Name = "Tailnet", Protocol = ProtocolKind.Tailscale };
        var endpoint = Assert.Single(Items(Build([bare], bare)["endpoints"]));

        Assert.False(endpoint.ContainsKey("auth_key"));
        Assert.False(endpoint.ContainsKey("control_url"));
        Assert.False(endpoint.ContainsKey("exit_node"));
        Assert.False(endpoint.ContainsKey("hostname"));
    }

    [Fact]
    public void Two_nodes_never_share_a_state_directory()
    {
        var a = new ServerProfile { Name = "A", Protocol = ProtocolKind.Tailscale };
        var b = new ServerProfile { Name = "B", Protocol = ProtocolKind.Tailscale };

        var dirs = Items(Build([a, b], a)["endpoints"]).Select(e => e["state_directory"]!.GetValue<string>()).ToList();

        Assert.Equal(2, dirs.Distinct().Count());
    }

    [Fact]
    public void Tailnet_is_reachable_whatever_server_is_selected()
    {
        // Выбран VLESS, но адреса и имена tailnet всё равно идут в Tailscale - и раньше,
        // чем «частные адреса напрямую»: CGNAT-диапазон туда мог бы попасть
        var vless = TestData.Reality("Amsterdam");
        var home = Home();
        var config = Build([vless, home], vless);
        var tag = ConfigBuilder.BuildTags([vless, home])[home];

        var rules = Items(config["route"]!["rules"]).ToList();
        var cidr = rules.FindIndex(r => r["ip_cidr"]?.AsArray().Any(n => n!.GetValue<string>() == "100.64.0.0/10") == true);
        var names = rules.FindIndex(r => r["domain_suffix"]?.AsArray().Any(n => n!.GetValue<string>() == "ts.net") == true);
        var privateIps = rules.FindIndex(r => r.ContainsKey("ip_is_private"));

        Assert.True(cidr >= 0 && names >= 0);
        Assert.Equal(tag, rules[cidr]["outbound"]!.GetValue<string>());
        Assert.Equal(tag, rules[names]["outbound"]!.GetValue<string>());
        Assert.True(cidr < privateIps && names < privateIps);

        var dnsServer = Items(config["dns"]!["servers"]).Single(s => s["type"]!.GetValue<string>() == "tailscale");
        Assert.Equal(tag, dnsServer["endpoint"]!.GetValue<string>());
        var dnsRule = Items(config["dns"]!["rules"]).First();
        Assert.Equal(ConfigBuilder.TailnetDnsTag, dnsRule["server"]!.GetValue<string>());
    }

    [Fact]
    public void Without_Tailscale_profiles_the_config_is_unchanged()
    {
        var vless = TestData.Reality("Amsterdam");
        var config = Build([vless], vless);

        Assert.False(config.ContainsKey("endpoints"));
        Assert.DoesNotContain("ts.net", config.ToJsonString());
        Assert.DoesNotContain("100.64.0.0/10", config.ToJsonString());
    }

    [Fact]
    public void Android_adaptation_keeps_Tailscale_working()
    {
        // На Android конфиг дополнительно правится: без TUN, без поиска процессов,
        // свой DNS сети. Эндпоинт и DNS-сервер Tailscale это трогать не должно
        var vless = TestData.Reality("Amsterdam");
        var home = Home();
        var config = Build([vless, home], vless);

        ConfigBuilder.AdaptForAndroid(config, "192.168.1.1");

        var endpoint = Assert.Single(Items(config["endpoints"]));
        Assert.Equal("tailscale", endpoint["type"]!.GetValue<string>());
        Assert.Contains(Items(config["dns"]!["servers"]), s => s["type"]!.GetValue<string>() == "tailscale");
        Assert.Contains(Items(config["route"]!["rules"]),
            r => r["ip_cidr"]?.AsArray().Any(n => n!.GetValue<string>() == "100.64.0.0/10") == true);
    }

    // ===================== возможности ядра =====================

    [Fact]
    public void Core_tags_are_read_from_sing_box_version()
    {
        // Вывод официальной сборки 1.14.6 для Windows
        const string output = """
                              sing-box version 1.14.6

                              Environment: go1.26.11 windows/amd64
                              Tags: with_gvisor,with_quic,with_utls,with_clash_api,with_tailscale,badlinkname
                              Revision: a713aee3058f97f3facc98e85244a3e73c82dca1
                              CGO: disabled
                              """;

        var info = CoreInfo.Parse(output);

        Assert.Equal("sing-box version 1.14.6", info.Version);
        Assert.Contains("with_tailscale", info.Tags);
        Assert.True(info.Supports(ProtocolKind.Tailscale));
    }

    [Fact]
    public void Core_without_tailscale_hides_the_protocol_but_not_the_others()
    {
        // Урезанное ядро для Android
        var info = CoreInfo.Parse("sing-box version 1.14.6\nTags: with_utls,with_clash_api,with_quic\n");

        Assert.False(info.Supports(ProtocolKind.Tailscale));
        Assert.True(info.Supports(ProtocolKind.VlessReality));
    }

    [Fact]
    public void Unknown_core_does_not_hide_anything() =>
        Assert.True(CoreInfo.Unknown.Supports(ProtocolKind.Tailscale));

    // ===================== редактор =====================

    [Fact]
    public void Editor_offers_only_what_the_core_supports_but_keeps_the_edited_protocol()
    {
        ProtocolKind[] noTailscale = [ProtocolKind.VlessReality, ProtocolKind.Naive];

        var fresh = new ProfileEditorViewModel(null, noTailscale);
        Assert.DoesNotContain("Tailscale", fresh.ProtocolOptions);

        // Профиль уже есть - его тип не пропадает, иначе его не открыть
        var editing = new ProfileEditorViewModel(Home(), noTailscale);
        Assert.Contains("Tailscale", editing.ProtocolOptions);
        Assert.Equal("Tailscale", editing.ProtocolOptions[editing.ProtocolIndex]);
        Assert.True(editing.ShowTailscale);
        Assert.False(editing.ShowServer);
    }

    [Fact]
    public void Tailscale_needs_no_host_and_gets_a_stable_state_id()
    {
        var editor = new ProfileEditorViewModel(null);
        editor.ProtocolIndex = editor.ProtocolOptions.ToList().IndexOf("Tailscale");

        Assert.True(editor.TrySave());
        Assert.Equal("Tailscale", editor.Draft.Name);
        Assert.False(string.IsNullOrWhiteSpace(editor.Draft.StateId));

        // Повторное сохранение не заводит новый каталог: иначе - новый вход и новое устройство
        var id = editor.Draft.StateId;
        var again = new ProfileEditorViewModel(editor.Draft);
        Assert.True(again.TrySave());
        Assert.Equal(id, again.Draft.StateId);
    }

    [Theory]
    [InlineData("headscale.example.net")]
    [InlineData("ftp://headscale.example.net")]
    public void Control_server_must_be_a_web_address(string url)
    {
        var editor = new ProfileEditorViewModel(new ServerProfile { Protocol = ProtocolKind.Tailscale, ControlUrl = url });

        Assert.False(editor.TrySave());
        Assert.True(editor.HasError);
    }

    // ===================== вход =====================

    [Fact]
    public void Sign_in_link_is_found_in_the_core_log()
    {
        // Так эту строку пишет sing-box (protocol/tailscale/endpoint.go)
        const string line =
            "+0300 2026-12-01 10:15:02 INFO endpoint/tailscale[Home-exit]: Waiting for authentication: https://login.tailscale.com/a/1a2b3c4d5e";

        Assert.Equal("https://login.tailscale.com/a/1a2b3c4d5e", TunnelSession.FindLoginUrl(line));
        Assert.Null(TunnelSession.FindLoginUrl("+0300 2026-12-01 10:15:03 INFO sing-box started (0.32s)"));
    }
}
