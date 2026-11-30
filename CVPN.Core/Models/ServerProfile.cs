using System.Text.Json.Serialization;
using CVPN.Core;
using CVPN.Models.Enums;

namespace CVPN.Models;

public sealed class ServerProfile : ObservableObject
{
    private string _name = "";
    private string _host = "";
    private int _port = 443;
    private ProtocolKind _protocol = ProtocolKind.VlessReality;
    private int _latencyMs = -1;
    private bool _isActive;

    public string Name
    {
        get => _name;
        set { Set(ref _name, value); Raise(nameof(CountryCode)); }
    }
    public string Host { get => _host; set => Set(ref _host, value); }
    public int Port { get => _port; set => Set(ref _port, value); }
    public ProtocolKind Protocol { get => _protocol; set { Set(ref _protocol, value); Raise(nameof(ProtocolLabel)); } }

    /// <summary>-1 означает «ещё не измеряли».</summary>
    [JsonIgnore]
    public int LatencyMs
    {
        get => _latencyMs;
        set { Set(ref _latencyMs, value); Raise(nameof(LatencyLabel)); Raise(nameof(LatencyGrade)); Raise(nameof(HasLatency)); }
    }

    /// <summary>Состояние интерфейса, в файл не пишется.</summary>
    [JsonIgnore]
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string Uuid { get; set; } = "";

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string Password { get; set; } = "";
    public string Sni { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string ShortId { get; set; } = "";
    public string Flow { get; set; } = "xtls-rprx-vision";
    public string Path { get; set; } = "/";

    /// <summary>
    /// Отпечаток TLS (uTLS): chrome, firefox, safari, ios, random… Пусто - по умолчанию:
    /// для VLESS это chrome, для AnyTLS uTLS не включается. См. <c>TlsFingerprint</c>.
    /// </summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>
    /// Заголовок Host для XHTTP. Отдельно от адреса сервера и от SNI:
    /// у провайдеров там нередко длинная строка с параметрами.
    /// </summary>
    public string HttpHost { get; set; } = "";

    /// <summary>Режим XHTTP: auto, packet-up, stream-up, stream-one.</summary>
    public string Mode { get; set; } = "auto";
    public string Username { get; set; } = "";

    /// <summary>
    /// Ссылка подписки, из которой пришёл профиль. Пусто - создан вручную.
    /// По этому признаку обновление подписки заменяет только свои профили
    /// и не трогает добавленные руками.
    /// </summary>
    public string Subscription { get; set; } = "";

    // ===================== Tailscale =====================

    /// <summary>
    /// Ключ авторизации Tailscale (tskey-auth-…). Необязателен: без него ядро
    /// пишет в журнал ссылку для входа. Секрет - хранится зашифрованным.
    /// </summary>
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string AuthKey { get; set; } = "";

    /// <summary>Сервер координации. Пусто - серверы Tailscale; адрес своего Headscale - сюда.</summary>
    public string ControlUrl { get; set; } = "";

    /// <summary>Exit node: имя или адрес узла tailnet, через который идёт интернет. Пусто - только tailnet.</summary>
    public string ExitNode { get; set; } = "";

    /// <summary>Принимать маршруты, которые объявляют другие узлы (subnet routers).</summary>
    public bool AcceptRoutes { get; set; }

    /// <summary>Имя этого устройства в tailnet. Пусто - имя компьютера.</summary>
    public string DeviceName { get; set; } = "";

    /// <summary>
    /// Каталог состояния узла (ключи, вход). Своё имя, а не имя профиля: иначе
    /// переименование профиля означало бы новый вход и новое устройство в tailnet.
    /// </summary>
    public string StateId { get; set; } = "";

    [JsonIgnore]
    public bool IsTailscale => Protocol == ProtocolKind.Tailscale;

    [JsonIgnore]
    public string Endpoint => IsTailscale
        ? string.IsNullOrWhiteSpace(ExitNode) ? "tailnet" : $"exit node · {ExitNode}"
        : $"{Host}:{Port}";

    private string _countryCode = "";

    /// <summary>
    /// Двухбуквенный код страны: заданный вручную либо определённый по названию.
    /// Windows не рисует флаги-эмодзи из regional indicator, поэтому флаги
    /// лежат картинками в Assets/Flags.
    /// </summary>
    [JsonIgnore]
    public string CountryCode
    {
        get => _countryCode.Length > 0 ? _countryCode : GuessCountry();
        set
        {
            Set(ref _countryCode, value.Trim().ToUpperInvariant());
        }
    }

    /// <summary>
    /// В файл пишется только явно заданный код. Пустая строка означает
    /// «определять автоматически» - иначе догадка застыла бы навсегда
    /// и переименование профиля перестало бы на неё влиять.
    /// </summary>
    [JsonPropertyName("CountryCode")]
    public string StoredCountryCode
    {
        get => _countryCode;
        set
        {
            _countryCode = value.Trim().ToUpperInvariant();
            Raise(nameof(CountryCode));
        }
    }


    /// <summary>
    /// Догадка по имени профиля и по хосту вида nl-01.example.net.
    /// Именно догадка: всегда можно задать код вручную.
    /// </summary>
    private string GuessCountry()
    {
        foreach (var (needle, code) in Countries)
            if (Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return code;

        var head = Host.Split('.', '-').FirstOrDefault() ?? "";
        if (head.Length == 2 && head.All(char.IsLetter)) return head.ToUpperInvariant();

        return "";
    }

    private static readonly (string Name, string Code)[] Countries =
    [
        ("netherlands", "NL"), ("нидерланд", "NL"), ("amsterdam", "NL"),
        ("germany", "DE"), ("герман", "DE"), ("frankfurt", "DE"),
        ("finland", "FI"), ("финлянд", "FI"), ("helsinki", "FI"),
        ("sweden", "SE"), ("швец", "SE"), ("stockholm", "SE"),
        ("france", "FR"), ("франц", "FR"), ("paris", "FR"),
        ("britain", "GB"), ("london", "GB"), ("англ", "GB"),
        ("turkey", "TR"), ("турц", "TR"), ("istanbul", "TR"),
        ("japan", "JP"), ("япон", "JP"), ("tokyo", "JP"),
        ("singapore", "SG"), ("сингапур", "SG"),
        ("poland", "PL"), ("польш", "PL"), ("warsaw", "PL"),
        ("latvia", "LV"), ("латв", "LV"), ("riga", "LV"),
        ("estonia", "EE"), ("эстон", "EE"),
        ("usa", "US"), ("united states", "US"), ("сша", "US"),
        ("canada", "CA"), ("канад", "CA"),
        ("russia", "RU"), ("росси", "RU"), ("moscow", "RU")
    ];

    [JsonIgnore]
    public string ProtocolLabel => Protocol switch
    {
        ProtocolKind.VlessReality => "vless · reality",
        ProtocolKind.VlessWs => "vless · ws + tls",
        ProtocolKind.VlessXhttp => "vless · xhttp",
        ProtocolKind.AnyTls => "anytls",
        ProtocolKind.Naive => "naive",
        ProtocolKind.Tailscale => "tailscale",
        _ => "-"
    };

    [JsonIgnore]
    public string LatencyLabel => LatencyMs < 0 ? "-" : $"{LatencyMs} ms";

    /// <summary>Задержку уже замеряли - иначе в круге подключения ей не место.</summary>
    [JsonIgnore]
    public bool HasLatency => LatencyMs >= 0;

    /// <summary>Качество канала для подсветки: unknown · good · fair · poor · dead.</summary>
    [JsonIgnore]
    public string LatencyGrade => LatencyMs switch
    {
        < 0 => "unknown",
        0 => "dead",
        < 80 => "good",
        < 200 => "fair",
        _ => "poor"
    };
}