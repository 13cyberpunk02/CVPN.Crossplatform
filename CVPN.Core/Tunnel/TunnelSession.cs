using CVPN.Core;
using CVPN.Localization;
using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Platform;
using CVPN.Services;
using CVPN.ViewModels;

namespace CVPN.Tunnel;

/// <summary>
/// Что сессии туннеля нужно от приложения: настройки, профили, журнал и строка
/// состояния. Узкий интерфейс вместо всей MainViewModel - сессия не знает
/// о страницах, навигации и разметке.
/// </summary>
public interface ITunnelHost
{
    AppSettings Settings { get; }

    IReadOnlyList<ServerProfile> Profiles { get; }

    ServerProfile? Active { get; }

    RoutingProfile ActiveRouting { get; }

    /// <summary>Строка в журнал (экран и файл).</summary>
    void Log(string line);

    /// <summary>Сообщение в строке состояния и в журнале.</summary>
    void Notify(string message);

    /// <summary>Только строка состояния; пустая строка её очищает.</summary>
    void SetStatus(string message);

    /// <summary>Сохранить профили и настройки.</summary>
    void Persist();

    /// <summary>Поднять ByeDPI, если он включён. Пустая строка - успех или не нужен.</summary>
    Task<string> StartByeDpiAsync();

    Task StopByeDpiAsync();

    /// <summary>Сделать сервер активным, как при выборе пользователем (сторож переходит на запасной).</summary>
    Task SwitchServerAsync(ServerProfile profile);
}

/// <summary>
/// Жизнь туннеля: запуск и остановка ядра, системный прокси, kill switch,
/// Clash API, сторож подключения и восстановление после падения ядра.
/// Работает в потоке UI; события ядра из фоновых потоков переносит туда сама.
/// </summary>
public sealed class TunnelSession : ObservableObject
{
    private readonly PlatformServices _platform;
    private readonly ITunnelHost _host;

    private ITunnelBackend? _backend;
    private IClashApi? _api;
    private TunnelState _state = TunnelState.Disconnected;
    private bool? _activeTun;
    private string? _backendTitle;

    private bool _adapterErrorSeen;
    private bool _adapterRetryUsed;

    public TunnelSession(PlatformServices platform, ITunnelHost host)
    {
        _platform = platform;
        _host = host;
        Meter = new TrafficMeter(platform.Ui);
    }

    /// <summary>Время, скорость, график и итоги сессии.</summary>
    public TrafficMeter Meter { get; }

    public TunnelState State
    {
        get => _state;
        private set => Set(ref _state, value);
    }

    public bool IsConnected => State == TunnelState.Connected;

    /// <summary>Режим запущенной сессии: TUN или системный прокси. null - ядро не работает.</summary>
    public bool? ActiveTun => _activeTun;

    /// <summary>Подпись бэкенда запущенной сессии: «TUN», «TUN · служба», «VPN».</summary>
    public string? BackendTitle => _backendTitle;

    /// <summary>Clash API запущенного ядра - для страниц соединений и замеров.</summary>
    public IClashApi? Api => _api;

    /// <summary>
    /// Как создаётся клиент Clash API по номеру порта. Тесты подменяют его,
    /// чтобы проверять подключение без настоящего ядра.
    /// </summary>
    internal Func<int, IClashApi> ClashApiFactory { get; set; } = port => new ClashApiClient(port);

    /// <summary>Паузы перед повтором и замером. Тесты подменяют их, чтобы не ждать секундами.</summary>
    internal Func<TimeSpan, Task> Delay { get; set; } = Task.Delay;

    private AppSettings Settings => _host.Settings;
    private ServerProfile? Active => _host.Active;

    // ===================== подключение =====================

    /// <summary>Кнопка подключения: подключено или подключается - отключиться, иначе подключиться.</summary>
    public async Task ToggleAsync()
    {
        // Ручное нажатие - новая попытка: прошлый неудачный запуск не должен
        // блокировать автоповтор навсегда
        _adapterRetryUsed = false;

        if (State is TunnelState.Connected or TunnelState.Connecting)
        {
            await DisconnectAsync();
            return;
        }

        await StartAsync(retry: false);
    }

    /// <summary>Подключиться; если туннель уже поднят или поднимается - ничего не делать.</summary>
    public Task ConnectAsync() => StartAsync(retry: false);

    /// <param name="retry">
    /// Повторная попытка после падения ядра: состояние уже «подключается», и
    /// защита от двойного запуска не должна её отбросить. Старое ядро к этому
    /// моменту снято (TeardownAsync), так что второго процесса не будет.
    /// </param>
    private async Task StartAsync(bool retry)
    {
        // Второй запуск поверх живого туннеля затирал ссылку на первое ядро:
        // процесс sing-box оставался без хозяина - ни отключить, ни снять при выходе
        if (!retry && State is TunnelState.Connected or TunnelState.Connecting)
        {
            Log("[cvpn] already connected, skipping a second start");
            return;
        }

        // Ссылка прошлой сессии устарела: если вход снова нужен, ядро напишет новую
        LoginUrl = null;

        // Остатки прошлой попытки (ядро упало, а объект ещё жив) - снимаем до нового запуска
        if (_backend is not null) await TeardownAsync();

        var active = Active;
        if (active is null)
        {
            // Раньше кнопка в этом случае просто не нажималась, и причина была не видна
            var reason = _host.Profiles.Count == 0
                ? Loc.T("Connect_NoProfiles")
                : Loc.T("Connect_NoActiveProfile");
            _host.SetStatus(reason);
            Log($"[cvpn] {reason}");
            return;
        }

        // Выбран профиль, который ядро этого устройства не умеет (Tailscale на Android):
        // в конфиг он не попадает, и подключаться через него нечем - говорим прямо
        if (!_host.Profiles.Contains(active))
        {
            Fail(Loc.T("Connect_ProtocolUnsupported", active.ProtocolLabel));
            return;
        }

        if (!File.Exists(Settings.CorePath))
        {
            Fail(Loc.T("Core_FileNotFound", Settings.CorePath));
            return;
        }

        var backend = await _platform.Tunnel.SelectAsync(Settings);

        // TUN не поднимется без прав. Служба и VpnService права приносят сами.
        if (Settings.TunEnabled && backend.NeedsTunPrivileges && !await EnsureTunPrivilegesAsync()) return;

        State = TunnelState.Connecting;
        Log("[cvpn] building configuration");

        var byeDpiProblem = await _host.StartByeDpiAsync();
        if (byeDpiProblem.Length > 0)
        {
            // Туннель не рушим: без ByeDPI пострадают только сайты по его правилам
            Log($"[cvpn] ByeDPI: {byeDpiProblem}");
            _host.Notify(byeDpiProblem);
        }

        string configPath;
        try
        {
            configPath = ConfigBuilder.Write([.. _host.Profiles], Active ?? active, _host.ActiveRouting, Settings);
        }
        catch (Exception ex)
        {
            Fail(Loc.T("Config_BuildFailed", ex.Message));
            return;
        }

        ExplainRouting();

        _backend = backend;
        backend.LineReceived += OnCoreLine;
        backend.Exited += OnCoreExited;

        var (ok, message) = await backend.StartAsync(configPath);
        if (!ok)
        {
            Fail(message);
            await TeardownAsync();
            return;
        }

        // Без TUN трафик надо кому-то отдать: прописываем mixed-порт системным прокси
        if (!Settings.TunEnabled && _platform.SystemProxy.IsSupported)
        {
            try
            {
                _platform.SystemProxy.Enable(Settings.MixedPort);
                Log($"[cvpn] system proxy: 127.0.0.1:{Settings.MixedPort}");
            }
            catch (Exception ex)
            {
                Log($"[cvpn] could not set the system proxy: {ex.Message}");
            }
        }

        SetMode(Settings.TunEnabled, backend.Title);

        _api = ClashApiFactory(Settings.ClashApiPort);
        _api.TrafficReceived += OnTraffic;
        _api.Start();
        await ApplySelectionAsync();

        // Ожидание ядра бывает долгим. Если за это время пользователь нажал «Отключить»
        // или ядро упало, дальше не идём: иначе kill switch включился бы, а «Подключено»
        // затёрло бы «Отключено» или «Ошибка»
        if (!StillStarting(backend)) return;

        if (Settings.KillSwitch && _platform.KillSwitch.IsSupported)
        {
            var problem = await _platform.KillSwitch.EnableAsync(
                Settings.CorePath,
                ConfigBuilder.ByeDpiActive(Settings) ? Settings.ByeDpiPath : null);

            if (problem.Length > 0)
            {
                Log($"[cvpn] {problem}");
                _host.SetStatus(problem);
            }
            else
            {
                Log("[cvpn] kill switch on: traffic outside the tunnel is blocked");
            }

            // Снимали, пока включался kill switch, - его надо вернуть назад
            if (!StillStarting(backend))
            {
                if (_platform.KillSwitch.IsActive) await _platform.KillSwitch.DisableAsync();
                return;
            }
        }

        _adapterErrorSeen = false;
        active = Active ?? active;
        Meter.Start(active.Name);
        State = TunnelState.Connected;
        _host.SetStatus("");
        Log(Settings.AutoSelectFastest && _host.Profiles.Count > 1
            ? $"[cvpn] auto-selecting the fastest of {_host.Profiles.Count} servers"
            : $"[cvpn] connecting to {active.Name} ({active.ProtocolLabel})");

        // Первый замер с задержкой: ядру нужно поднять Clash API и сам туннель.
        // Без Task.Run: ожидание не занимает поток, а продолжение вернётся в поток UI -
        // туда же, где с моделью работает всё остальное
        _ = MeasureLaterAsync();

        StartWatchdog();
    }

    /// <summary>Отключение пользователем: туннель снимается, система возвращается как была.</summary>
    public async Task DisconnectAsync()
    {
        LoginUrl = null;
        _adapterRetryUsed = false;
        _adapterErrorSeen = false;

        // Отключение руками - сторож не должен поднимать туннель обратно
        _restarts = 0;

        _platform.SystemProxy.Restore();
        Meter.Reset();
        if (Active is not null) Active.LatencyMs = -1;

        await TeardownAsync();

        State = TunnelState.Disconnected;
        Log("[cvpn] disconnected");
    }

    /// <summary>Выход из приложения: ядро, kill switch и ByeDPI снимаются без смены состояния.</summary>
    public Task ShutdownAsync() => TeardownAsync();

    /// <summary>Ошибка вне подключения (например, проверка конфига) - показать как сбой туннеля.</summary>
    public void ReportFailure(string message) => Fail(message);

    private async Task TeardownAsync()
    {
        StopWatchdog();
        await _host.StopByeDpiAsync();

        if (_platform.KillSwitch.IsActive)
        {
            var problem = await _platform.KillSwitch.DisableAsync();
            Log(problem.Length > 0
                ? $"[cvpn] could not disable the kill switch: {problem}"
                : "[cvpn] kill switch off");
        }

        SetMode(null, null);

        if (_api is not null)
        {
            _api.TrafficReceived -= OnTraffic;
            await _api.StopAsync();
            _api = null;
        }

        var backend = _backend;
        if (backend is null) return;

        _backend = null;
        backend.LineReceived -= OnCoreLine;
        backend.Exited -= OnCoreExited;
        await backend.StopAsync();
    }

    /// <summary>
    /// Права на TUN. На Windows это может закончиться перезапуском приложения
    /// с правами администратора - тогда текущий процесс сохраняет состояние и выходит.
    /// </summary>
    private async Task<bool> EnsureTunPrivilegesAsync()
    {
        var (outcome, message) = await _platform.TunPrivileges.EnsureAsync();

        switch (outcome)
        {
            case PrivilegeOutcome.Ready:
                return true;

            case PrivilegeOutcome.Restarting:
                _host.Persist();
                _platform.Lifetime.Shutdown();
                return false;

            case PrivilegeOutcome.Cancelled:
                _host.SetStatus(message.Length > 0 ? message : Loc.T("Elevation_Cancelled"));
                State = TunnelState.Disconnected;
                return false;

            default:
                Fail(message.Length > 0 ? message : Loc.T("Elevation_Denied"));
                return false;
        }
    }

    /// <summary>
    /// Пишет в лог, как разошлись правила. Помогает понять, почему сайт всё ещё
    /// идёт через прокси: чаще всего домена просто нет в наборе.
    /// </summary>
    private void ExplainRouting()
    {
        var routing = _host.ActiveRouting;
        var active = routing.Rules.Where(r => r.Enabled).ToList();
        var direct = active.Count(r => r.Action == RouteAction.Direct);
        var blocked = active.Count(r => r.Action == RouteAction.Block);

        Log($"[cvpn] set “{routing.Name}”: {active.Count} rules " +
            $"(direct {direct}, blocked {blocked}), " +
            $"everything else {(routing.ProxyByDefault ? "through proxy" : "direct")}");

        // В DNS переносятся только доменные условия и локальные наборы:
        // остальное на момент инициализации ядру недоступно
        var dnsUnfriendly = active
            .Where(r => r.Action == RouteAction.Direct)
            .Where(r => r.Match is MatchKind.Geoip or MatchKind.Geosite
                or MatchKind.RuleSetRemote or MatchKind.Process)
            .Select(r => $"{r.MatchLabel} {r.DisplayValue}")
            .ToList();

        if (dnsUnfriendly.Count > 0)
        {
            Log($"[cvpn] direct rules ({string.Join(", ", dnsUnfriendly)}) apply " +
                "to connections only, not to DNS: those domains resolve through the tunnel. " +
                "For geo-balanced sites add a domain rule.");
        }
    }

    // ===================== выбор сервера =====================

    /// <summary>
    /// Запуск этого бэкенда всё ещё в силе: его не сняли (отключение, повторный запуск)
    /// и ядро не упало (обработчик падения ставит «Ошибка», не снимая туннель).
    /// </summary>
    private bool StillStarting(ITunnelBackend backend) =>
        ReferenceEquals(_backend, backend) && State == TunnelState.Connecting;

    // Сколько ждать Clash API при запуске. Ядро поднимает его только после того,
    // как скачает наборы правил (geosite, geoip), а качает их через сам VPN-сервер:
    // при первом запуске и раз в неделю, когда наборы обновляются, это бывает
    // дольше 3 секунд, которых раньше хватало. Сначала часто, потом раз в секунду -
    // всего около 30 секунд
    private const int QuickSelectAttempts = 10;
    private const int SlowSelectAttempts = 27;

    /// <summary>
    /// cache_file запоминает выбор селектора между запусками, и ядро берёт его
    /// вместо default из конфига. Поэтому сервер выбирается явно, когда Clash API
    /// уже поднят, и в журнал пишется то, что реально выбрано.
    /// </summary>
    private async Task ApplySelectionAsync()
    {
        var api = _api;
        var active = Active;
        if (api is null || active is null) return;

        var tag = Settings.AutoSelectFastest && _host.Profiles.Count > 1
            ? ConfigBuilder.AutoTag
            : ConfigBuilder.BuildTags([.. _host.Profiles]).GetValueOrDefault(active);

        if (tag is null) return;

        for (var attempt = 1; attempt <= QuickSelectAttempts + SlowSelectAttempts; attempt++)
        {
            if (await api.SelectAsync(tag))
            {
                var now = await api.GetSelectedAsync();
                Log($"[cvpn] selector: {now ?? tag}");
                return;
            }

            // Пока ждали, туннель сняли или ядро упало - выбирать уже нечего
            if (!ReferenceEquals(api, _api) || State != TunnelState.Connecting) return;

            if (attempt == QuickSelectAttempts)
                Log("[cvpn] the core is still starting (downloading rule sets?), waiting for the Clash API");

            await Delay(TimeSpan.FromMilliseconds(attempt < QuickSelectAttempts ? 300 : 1000));

            if (!ReferenceEquals(api, _api) || State != TunnelState.Connecting) return;
        }

        Log($"[cvpn] could not select {active.Name} through the Clash API: the core may use a saved choice");
    }

    /// <summary>
    /// Смена сервера на живом туннеле - через селектор Clash API: ядро не
    /// перезапускается, существующие соединения не рвутся. Конфиг перегенерируется
    /// только чтобы выбор пережил перезапуск. Без туннеля ничего не делает.
    /// </summary>
    public async Task SwitchSelectorAsync(ServerProfile profile)
    {
        if (!IsConnected || _api is null) return;

        var tag = ConfigBuilder.BuildTags([.. _host.Profiles]).GetValueOrDefault(profile);
        if (tag is null) return;

        if (await _api.SelectAsync(tag))
        {
            Log($"[cvpn] switched to {profile.Name} without restarting the core");
            ConfigBuilder.Write([.. _host.Profiles], profile, _host.ActiveRouting, Settings);
            await MeasureAsync();
        }
        else
        {
            _host.SetStatus(Loc.T("Server_SwitchFailed"));
            Log("[cvpn] the selector did not answer, reconnect needed");
        }
    }

    // ===================== замеры =====================

    private async Task MeasureLaterAsync()
    {
        await Delay(TimeSpan.FromSeconds(2));
        await MeasureAsync();
    }

    /// <summary>Задержку меряет само ядро через Clash API - свой пинг мимо туннеля бессмыслен.</summary>
    public async Task MeasureAsync()
    {
        if (_api is null || Active is null) return;

        var ms = await _api.MeasureDelayAsync();

        Dispatch(() =>
        {
            if (Active is null) return;

            Active.LatencyMs = ms;
            if (ms < 0) Log("[cvpn] latency probe failed");
        });
    }

    // ===================== сторож подключения =====================

    private IUiTimer? _watchdog;
    private int _watchFailures;
    private bool _watchBusy;

    /// <summary>Перезапусков упавшего ядра подряд. Обнуляется, когда связь снова есть.</summary>
    private int _restarts;

    /// <summary>Об отказе всех серверов сказали - не повторяем, пока связь не вернётся.</summary>
    private bool _allDownReported;

    private void StartWatchdog()
    {
        StopWatchdog();
        if (!Settings.AutoReconnect) return;

        _watchFailures = 0;
        _allDownReported = false;
        _watchdog = _platform.Ui.CreateTimer(Failover.CheckInterval, () => _ = WatchAsync());
        _watchdog.Start();
    }

    private void StopWatchdog()
    {
        _watchdog?.Stop();
        _watchdog = null;
    }

    /// <summary>
    /// Проверка: ходит ли трафик через текущий сервер. Меряет само ядро -
    /// значит, проверяется вся цепочка, а не только то, что сервер жив.
    /// </summary>
    private async Task WatchAsync()
    {
        if (_watchBusy || _api is null || State != TunnelState.Connected) return;

        _watchBusy = true;
        try
        {
            var ms = await _api.MeasureDelayAsync();

            if (ms >= 0)
            {
                _watchFailures = 0;
                _restarts = 0;
                _allDownReported = false;
                if (Active is not null) Active.LatencyMs = ms;
                return;
            }

            _watchFailures++;
            Log($"[cvpn] watchdog: the server did not answer ({_watchFailures}/{Failover.FailuresBeforeSwitch})");

            if (_watchFailures < Failover.FailuresBeforeSwitch) return;

            _watchFailures = 0;
            await SwitchToLiveServerAsync();
        }
        finally
        {
            _watchBusy = false;
        }
    }

    /// <summary>
    /// Текущий сервер не отвечает - меряем остальные через ядро и переходим на
    /// самый быстрый. Автовыбор быстрейшего ядро делает само, тогда только пишем в лог.
    /// </summary>
    private async Task SwitchToLiveServerAsync()
    {
        if (_api is null) return;

        if (Settings.AutoSelectFastest && _host.Profiles.Count > 1)
        {
            Log("[cvpn] watchdog: auto-select is on, the core picks another server itself");
            return;
        }

        var tags = ConfigBuilder.BuildTags([.. _host.Profiles]);
        var api = _api;
        var current = Active;

        var measured = await Task.WhenAll(tags
            .Where(t => !ReferenceEquals(t.Key, current))
            .Select(async t => (Profile: t.Key, DelayMs: await api.MeasureDelayAsync(t.Value))));

        var replacement = Failover.PickReplacement(current, measured);

        if (replacement is null)
        {
            // Не ответил никто - скорее всего, пропал сам интернет. Метаться
            // между серверами бессмысленно: ждём, сторож проверит ещё раз
            Log("[cvpn] watchdog: no server answers, waiting for the network");
            if (!_allDownReported) _host.Notify(Loc.T("Watch_AllDown"));
            _allDownReported = true;
            return;
        }

        var failed = current?.Name ?? "";
        Log($"[cvpn] watchdog: {failed} is down, switching to {replacement.Name}");
        _host.Notify(Loc.T("Watch_Switched", failed, replacement.Name));

        await _host.SwitchServerAsync(replacement);
    }

    // ===================== события ядра =====================

    private void OnCoreLine(string line) => Dispatch(() =>
    {
        if (IsStaleAdapterError(line)) _adapterErrorSeen = true;
        Log(line);

        if (FindLoginUrl(line) is { } url && url != LoginUrl)
        {
            LoginUrl = url;
            _host.Notify(Loc.T("Tailscale_LoginNeeded"));
        }
    });

    private string? _loginUrl;

    /// <summary>
    /// Ссылка для входа в Tailscale, если узел ждёт авторизации. Ядро пишет её в журнал:
    /// «Waiting for authentication: https://login.tailscale.com/a/…».
    /// </summary>
    public string? LoginUrl
    {
        get => _loginUrl;
        private set => Set(ref _loginUrl, value);
    }

    /// <summary>Ссылку открыли - кнопка больше не нужна. Новую ядро напишет само, если вход не завершён.</summary>
    public void ForgetLoginUrl() => LoginUrl = null;

    private static readonly System.Text.RegularExpressions.Regex LoginUrlPattern =
        new(@"Waiting for authentication: (https?://\S+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? FindLoginUrl(string line)
    {
        var match = LoginUrlPattern.Match(line);
        return match.Success ? match.Groups[1].Value : null;
    }

    private void OnCoreExited(CoreExit exit) => Dispatch(async () =>
    {
        if (exit.Graceful) return;

        _platform.SystemProxy.Restore();
        Meter.Pause();

        // Одна автоматическая попытка: Windows освобождает адаптер с задержкой,
        // и повторный запуск через пару секунд обычно проходит
        if (_adapterErrorSeen && !_adapterRetryUsed)
        {
            _adapterRetryUsed = true;
            _adapterErrorSeen = false;

            Log("[cvpn] stale TUN adapter from a previous run, retrying in 3 s");
            _host.SetStatus(Loc.T("Tun_Releasing"));
            State = TunnelState.Connecting;

            await TeardownAsync();
            await Delay(TimeSpan.FromSeconds(3));
            await StartAsync(retry: true);

            return;
        }

        // Сторож: ядро упало посреди работы - поднимаем заново, с растущей паузой.
        // Несколько неудач подряд - сдаёмся и показываем ошибку, а не крутимся вечно
        if (Settings.AutoReconnect && _restarts < Failover.MaxRestarts && Active is not null)
        {
            _restarts++;

            Log($"[cvpn] core stopped (code {exit.Code}), restarting: attempt {_restarts} of {Failover.MaxRestarts}");
            _host.Notify(Loc.T("Watch_Restarting", _restarts, Failover.MaxRestarts));
            State = TunnelState.Connecting;

            await TeardownAsync();
            await Delay(Failover.RestartDelay(_restarts));

            // Пока ждали, пользователь мог нажать «Отключить»
            if (State != TunnelState.Connecting) return;

            await StartAsync(retry: true);
            return;
        }

        State = TunnelState.Failing;
        _host.SetStatus(exit.Message ?? Loc.T("Core_Exited", exit.Code));
        Log($"[cvpn] core stopped, code {exit.Code}");
    });

    private void OnTraffic(long up, long down) => Dispatch(() => Meter.Push(up, down));

    /// <summary>
    /// Признак «осиротевшего» TUN-адаптера: прошлый процесс sing-box был снят
    /// принудительно и не успел удалить интерфейс. Создать новый нельзя -
    /// он уже есть, открыть существующий тоже нельзя - запись повреждена.
    /// </summary>
    private static bool IsStaleAdapterError(string line) =>
        line.Contains("configure tun interface", StringComparison.OrdinalIgnoreCase)
        || line.Contains("create adapter", StringComparison.OrdinalIgnoreCase);

    // ===================== служебное =====================

    private void SetMode(bool? tun, string? title)
    {
        _activeTun = tun;
        _backendTitle = title;
        Raise(nameof(BackendTitle));
        Raise(nameof(ActiveTun));
    }

    private void Fail(string message)
    {
        State = TunnelState.Failing;
        _host.SetStatus(message);
        Log($"[cvpn] {message}");
    }

    private void Log(string line) => _host.Log(line);

    /// <summary>События ядра и Clash API приходят из фоновых потоков, модель живёт в потоке UI.</summary>
    private void Dispatch(Action action)
    {
        if (_platform.Ui.CheckAccess()) action();
        else _platform.Ui.Post(action);
    }

#if DEBUG
    /// <summary>Отладочный снимок: показать подключённое состояние без ядра.</summary>
    public void ShowDemoConnected() => State = TunnelState.Connected;
#endif
}
