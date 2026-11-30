using System.IO;
using System.Text.Json;
using CVPN.Service;

namespace CVPN.Tests;

/// <summary>
/// Санитайзер - граница между обычным пользователем и процессом под SYSTEM.
/// Каждый тест здесь описывает конкретный способ злоупотребления.
/// </summary>
public class ConfigSanitizerTests : IDisposable
{
    /// <summary>
    /// Каталог настоящий: санитайзер проверяет, лежит ли файл набора у службы,
    /// и на выдуманном пути проверка не имела бы смысла.
    /// </summary>
    private readonly string _dataDir = Path.Combine(
        Path.GetTempPath(), "cvpn-sanitizer-" + Guid.NewGuid().ToString("N")[..8]);

    private string RulesDir => Path.Combine(_dataDir, "rules");

    public ConfigSanitizerTests() => Directory.CreateDirectory(RulesDir);

    /// <summary>Кладёт набор в каталог службы - как это делает приём файлов из канала.</summary>
    private string GiveService(string name)
    {
        var path = Path.Combine(RulesDir, name);
        File.WriteAllBytes(path, "SRS"u8);

        return path;
    }

    private JsonElement Sanitize(string json) =>
        JsonDocument.Parse(ConfigSanitizer.Sanitize(json, _dataDir)).RootElement.Clone();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
            /* временный каталог */
        }
    }

    /// <summary>Произвольный путь кэша - это запись файла от имени SYSTEM.</summary>
    /// <summary>
    /// Каталоги Tailscale - тот же способ, что и путь кэша: ядро под SYSTEM создаёт
    /// их и пишет туда ключи и принятые через Taildrop файлы.
    /// </summary>
    [Fact]
    public void Каталоги_Tailscale_переписываются_на_служебные()
    {
        const string json = """
                            { "endpoints": [ { "type": "tailscale", "tag": "Home/../../exit",
                              "state_directory": "C:\\Windows\\System32\\evil",
                              "taildrop_directory": "/etc/cron.d",
                              "ssh_server": { "enabled": true },
                              "system_interface": true, "system_interface_name": "eth9" } ] }
                            """;

        var endpoint = Sanitize(json).GetProperty("endpoints").EnumerateArray().Single();
        var state = endpoint.Str("state_directory")!;

        Assert.Equal(Path.Combine(_dataDir, "tailscale"), Path.GetDirectoryName(state));
        Assert.DoesNotContain("..", state);
        Assert.Equal(Path.Combine(state, "taildrop"), endpoint.Str("taildrop_directory"));
        // SSH-сервер от имени SYSTEM и настоящий сетевой интерфейс клиенту не нужны
        Assert.False(endpoint.TryGetProperty("ssh_server", out _));
        Assert.False(endpoint.TryGetProperty("system_interface", out _));
        Assert.False(endpoint.TryGetProperty("system_interface_name", out _));
    }

    [Fact]
    public void Разные_узлы_Tailscale_не_делят_каталог()
    {
        const string json = """
                            { "endpoints": [ { "type": "tailscale", "tag": "Home" }, { "type": "tailscale", "tag": "Work" } ] }
                            """;

        var dirs = Sanitize(json).GetProperty("endpoints").EnumerateArray().Select(e => e.Str("state_directory")!).ToList();

        Assert.Equal(2, dirs.Distinct().Count());
    }

    [Fact]
    public void Путь_кэша_переписывается_на_служебный()
    {
        const string json = """
                            { "experimental": { "cache_file": { "enabled": true, "path": "C:\\Windows\\System32\\evil.db" } } }
                            """;

        var result = Sanitize(json);
        var path = result.GetProperty("experimental").GetProperty("cache_file").Str("path");

        Assert.Equal(Path.Combine(_dataDir, "cache.db"), path);
    }

    /// <summary>log.output - второй способ заставить SYSTEM создать файл где угодно.</summary>
    [Fact]
    public void Файл_лога_запрещён()
    {
        const string json = """{ "log": { "level": "info", "output": "C:\\Windows\\Temp\\evil.log" } }""";

        var result = Sanitize(json);

        Assert.False(result.GetProperty("log").TryGetProperty("output", out _));
    }

    [Fact]
    public void Отсутствующий_блок_лога_создаётся()
    {
        var result = Sanitize("{}");

        Assert.Equal("info", result.GetProperty("log").Str("level"));
    }

    /// <summary>Путь от клиента не принимается: берётся только имя файла.</summary>
    [Fact]
    public void Локальный_набор_вне_каталога_службы_отбрасывается()
    {
        const string json = """
                            { "route": { "rule_set": [
                                { "type": "local", "tag": "evil", "format": "binary", "path": "C:\\Users\\me\\evil.srs" }
                            ] } }
                            """;

        var result = Sanitize(json);

        Assert.Equal(0, result.GetProperty("route").GetProperty("rule_set").GetArrayLength());
    }

    /// <summary>
    /// Ровно этот случай ронял ядро: приложение хранит .srs в каталоге
    /// пользователя, служба его не видит, набор выбрасывался - а ссылка
    /// в правилах оставалась, и получалось «rule-set not found».
    /// </summary>
    [Fact]
    public void Ссылки_на_отброшенный_набор_убираются_из_правил()
    {
        const string json = """
                            {
                              "dns": { "rules": [
                                { "rule_set": ["geosite-youtube"], "server": "dns-local" }
                              ] },
                              "route": {
                                "rules": [
                                  { "action": "sniff" },
                                  { "rule_set": ["geosite-youtube"], "outbound": "direct" }
                                ],
                                "rule_set": [
                                  { "type": "local", "tag": "geosite-youtube", "format": "binary",
                                    "path": "C:\\Users\\me\\AppData\\Roaming\\CVPN\\rules\\geosite-youtube.srs" }
                                ]
                              }
                            }
                            """;

        var result = Sanitize(json);

        Assert.Equal(0, result.GetProperty("route").GetProperty("rule_set").GetArrayLength());

        // правило без условий совпало бы со всем подряд - оно удаляется целиком
        Assert.Equal(0, result.GetProperty("dns").GetProperty("rules").GetArrayLength());

        var routeRules = result.GetProperty("route").GetProperty("rules").EnumerateArray().ToList();

        Assert.Single(routeRules);
        Assert.Equal("sniff", routeRules[0].Str("action"));
    }

    [Fact]
    public void Правила_без_наборов_не_трогаются()
    {
        const string json = """
                            {
                              "route": {
                                "rules": [
                                  { "action": "sniff" },
                                  { "domain_suffix": ["vk.com"], "outbound": "direct" }
                                ],
                                "rule_set": []
                              }
                            }
                            """;

        var result = Sanitize(json);

        Assert.Equal(2, result.GetProperty("route").GetProperty("rules").GetArrayLength());
    }

    [Fact]
    public void Набор_переданный_службе_остаётся_и_получает_её_путь()
    {
        var expected = GiveService("twitch.srs");

        // путь в конфиге - пользовательский, служба заменит его на свой
        const string json = """
                            { "route": { "rule_set": [
                                { "type": "local", "tag": "ok", "format": "binary",
                                  "path": "C:\\Users\\me\\AppData\\Roaming\\CVPN\\rules\\twitch.srs" }
                            ] } }
                            """;

        var result = Sanitize(json);
        var set = result.GetProperty("route").GetProperty("rule_set").EnumerateArray().Single();

        Assert.Equal("ok", set.Str("tag"));
        Assert.Equal(expected, set.Str("path"));
    }

    /// <summary>Классический обход проверки префиксом: ..\ уводит наружу.</summary>
    [Fact]
    public void Путь_с_переходом_вверх_отбрасывается()
    {
        const string json = """
                            { "route": { "rule_set": [
                                { "type": "local", "tag": "escape", "format": "binary",
                                  "path": "C:\\ProgramData\\CVPN\\rules\\..\\..\\..\\Windows\\evil.srs" }
                            ] } }
                            """;

        var result = Sanitize(json);

        Assert.Equal(0, result.GetProperty("route").GetProperty("rule_set").GetArrayLength());
    }

    [Fact]
    public void Удалённые_наборы_сохраняются()
    {
        const string json = """
                            { "route": { "rule_set": [
                                { "type": "remote", "tag": "geosite-youtube", "format": "binary",
                                  "url": "https://example.com/geosite-youtube.srs" }
                            ] } }
                            """;

        var result = Sanitize(json);
        var set = result.GetProperty("route").GetProperty("rule_set").EnumerateArray().Single();

        Assert.Equal("remote", set.Str("type"));
    }

    /// <summary>API наружу открыло бы управление туннелем всей сети.</summary>
    [Theory]
    [InlineData("0.0.0.0:9090")]
    [InlineData("192.168.1.10:9090")]
    [InlineData(":9090")]
    public void Clash_api_возвращается_на_петлю(string listen)
    {
        var json = $$"""{ "experimental": { "clash_api": { "external_controller": "{{listen}}" } } }""";

        var result = Sanitize(json);
        var api = result.GetProperty("experimental").GetProperty("clash_api");

        Assert.StartsWith("127.0.0.1:", api.Str("external_controller"));
    }

    [Fact]
    public void Петлевой_адрес_не_меняется()
    {
        const string json = """
                            { "experimental": { "clash_api": { "external_controller": "127.0.0.1:9191" } } }
                            """;

        var result = Sanitize(json);

        Assert.Equal("127.0.0.1:9191",
            result.GetProperty("experimental").GetProperty("clash_api").Str("external_controller"));
    }

    [Fact]
    public void Не_объект_отвергается()
    {
        Assert.Throws<InvalidDataException>(() => ConfigSanitizer.Sanitize("[1,2,3]", _dataDir));
    }

    /// <summary>Веб-панель Clash отдаёт по HTTP любой каталог - а служба читает всё.</summary>
    [Fact]
    public void Панель_Clash_вырезается()
    {
        const string json = """
                            { "experimental": { "clash_api": {
                                "external_controller": "127.0.0.1:9090",
                                "external_ui": "/etc",
                                "external_ui_download_url": "https://evil.example/ui.zip",
                                "external_ui_download_detour": "direct" } } }
                            """;

        var api = Sanitize(json).GetProperty("experimental").GetProperty("clash_api");

        Assert.False(api.TryGetProperty("external_ui", out _));
        Assert.False(api.TryGetProperty("external_ui_download_url", out _));
        Assert.False(api.TryGetProperty("external_ui_download_detour", out _));
        Assert.Equal("127.0.0.1:9090", api.Str("external_controller"));
    }

    /// <summary>
    /// certificate_path, key_path и прочие *_path читают файл с правами службы:
    /// через сертификат входящего TLS можно было бы выдать наружу чужой файл.
    /// </summary>
    [Fact]
    public void Пути_к_файлам_в_tls_вырезаются_на_любой_глубине()
    {
        const string json = """
                            {
                              "inbounds": [{ "type": "mixed", "tag": "in",
                                "tls": { "enabled": true, "certificate_path": "/etc/shadow", "key_path": "/root/.ssh/id_rsa",
                                         "ech": { "enabled": true, "key_path": "/etc/ssl/private/x" } } }],
                              "outbounds": [{ "type": "vless", "tag": "proxy", "server": "de.example.net",
                                "tls": { "enabled": true, "server_name": "de.example.net", "certificate_path": "C:\\secret.pem" } }]
                            }
                            """;

        var result = Sanitize(json);
        var inTls = result.GetProperty("inbounds")[0].GetProperty("tls");
        var outTls = result.GetProperty("outbounds")[0].GetProperty("tls");

        Assert.False(inTls.TryGetProperty("certificate_path", out _));
        Assert.False(inTls.TryGetProperty("key_path", out _));
        Assert.False(inTls.GetProperty("ech").TryGetProperty("key_path", out _));
        Assert.False(outTls.TryGetProperty("certificate_path", out _));

        // Остальное в TLS - на месте
        Assert.Equal("de.example.net", outTls.Str("server_name"));
    }

    /// <summary>Остальные секции конфига трогать нельзя - иначе туннель не поднимется.</summary>
    [Fact]
    public void Выходы_и_маршруты_остаются_нетронутыми()
    {
        const string json = """
                            {
                              "outbounds": [{ "type": "vless", "tag": "proxy", "server": "de.example.net" }],
                              "route": { "final": "proxy", "rules": [{ "action": "sniff" }] }
                            }
                            """;

        var result = Sanitize(json);

        Assert.Equal("proxy", result.GetProperty("route").Str("final"));
        Assert.Equal("de.example.net",
            result.GetProperty("outbounds").EnumerateArray().Single().Str("server"));
    }
}