using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using CVPN.Core;
using CVPN.Localization;
using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Platform;
using CVPN.Services;
using CVPN.Shared;
using CVPN.Tunnel;

namespace CVPN.ViewModels;

/// <summary>
/// Оболочка приложения: профили, наборы правил, настройки, журнал, навигация
/// и строка состояния. Жизнь туннеля - в <see cref="TunnelSession"/>; отсюда
/// разметка видит её состояние через те же свойства, что и раньше.
/// </summary>
public sealed class MainViewModel : ObservableObject, ITunnelHost
{
    private const int MaxLogLines = 500;

    private readonly StoredState _state;
    private RoutingProfile _routing;

    private ServerProfile? _active;
    private string _singBoxVersion = Loc.T("Core_NotFound");
    private string _status = "";

    public MainViewModel(PlatformServices platform)
    {
        Platform = platform;
        CommandRequery.Post = platform.Ui.Post;

        _state = ProfileStore.Load();

        Profiles = new ObservableCollection<ServerProfile>(_state.Profiles);
        RoutingProfiles = new ObservableCollection<RoutingProfile>(_state.RoutingProfiles);
        Settings = _state.Settings;

        _routing = RoutingProfiles.FirstOrDefault(r => r.Name == _state.ActiveRoutingProfile)
                   ?? RoutingProfiles[0];

        Active = Profiles.FirstOrDefault(p => p.Name == _state.ActiveProfileName)
                 ?? Profiles.FirstOrDefault();

        // Импорт добавляет профили в уже открытое приложение: если активного нет, берём первый
        Profiles.CollectionChanged += (_, _) => Active ??= Profiles.FirstOrDefault();

        Settings.PropertyChanged += (_, _) => RaiseMode();

        Tunnel = new TunnelSession(platform, this);
        Tunnel.PropertyChanged += OnTunnelChanged;

        ConnectionsPage = new ConnectionsViewModel(this);
        LogsPage = new LogsViewModel(this);
        RoutingPage = new RoutingViewModel(this);
        ProfilesPage = new ProfilesViewModel(this);
        SettingsPage = new SettingsViewModel(this);
        ByeDpiPage = new ByeDpiViewModel(this);

        SubscribeRules();

        ToggleConnection = new AsyncRelayCommand(Tunnel.ToggleAsync, allowConcurrent: true);
        OpenConfig = new AsyncRelayCommand(() => ShowGeneratedConfigAsync(), () => Platform.Launcher.CanOpenFiles);
        MeasureDelay = new AsyncRelayCommand(Tunnel.MeasureAsync, () => IsConnected);
        CheckConfig = new AsyncRelayCommand(() => CheckAsync());
        OpenTailscaleLogin = new AsyncRelayCommand(OpenTailscaleLoginAsync, () => NeedsTailscaleLogin);

        // Система могла разойтись с настройкой, если приложение перенесли
        if (platform.AutoStart.IsSupported)
        {
            platform.AutoStart.Sync(Settings.AutoStart);
            Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppSettings.AutoStart)) platform.AutoStart.Apply(Settings.AutoStart);
            };
        }

        StampBuild();

        if (Settings.RepairCorePath() is { } lostCore)
        {
            Append($"[cvpn] the core is no longer at {lostCore}, using the bundled one: {Settings.CorePath}");
            Persist();
        }

        if (ProfileStore.LastLoadWarning.Length > 0)
        {
            Status = ProfileStore.LastLoadWarning;
            Append($"[cvpn] {Status.ToLowerInvariant()}");
        }

        _ = DetectCoreAsync();

        _ = SettingsPage.StartupCheckAsync();
        _ = ProfilesPage.StartupRefreshAsync();
    }

    /// <summary>Платформенные сервисы - для страниц.</summary>
    public PlatformServices Platform { get; }

    /// <summary>Туннель: подключение, сторож, kill switch, Clash API.</summary>
    public TunnelSession Tunnel { get; }

    public ObservableCollection<ServerProfile> Profiles { get; }

    /// <summary>
    /// Страница соединений. Экземпляр один: навигация пересоздаёт разметку,
    /// но состояние страницы должно переживать переходы.
    /// </summary>
    public ConnectionsViewModel ConnectionsPage { get; }

    public RoutingViewModel RoutingPage { get; }
    public LogsViewModel LogsPage { get; }
    public ProfilesViewModel ProfilesPage { get; }
    public SettingsViewModel SettingsPage { get; }
    public ByeDpiViewModel ByeDpiPage { get; }

    /// <summary>Имя активного профиля для круга подключения.</summary>
    public string ActiveName => Active?.Name ?? Loc.T("Connection_NoProfile");

    public ObservableCollection<RoutingProfile> RoutingProfiles { get; }

    /// <summary>Правила активного набора. При смене набора коллекция подменяется целиком.</summary>
    public ObservableCollection<RouteRule> Rules => ActiveRouting.Rules;

    /// <summary>
    /// Активный набор правил. Смена на лету требует перезапуска ядра:
    /// маршруты живут в конфиге, а не в Clash API, в отличие от выбора сервера.
    /// </summary>
    public RoutingProfile ActiveRouting
    {
        get => _routing;
        set
        {
            if (value is null || ReferenceEquals(value, _routing)) return;

            UnsubscribeRules();
            Set(ref _routing, value);
            SubscribeRules();

            _state.ActiveRoutingProfile = value.Name;

            Raise(nameof(Rules));
            Raise(nameof(ActiveRuleCount));
            Persist();

            if (IsConnected) Status = Loc.T("Routing_SetAfterReconnect");
        }
    }

    public ObservableCollection<LogEntry> Log { get; } = [];

    /// <summary>Время, скорость, график и итоги сессии - для главной страницы.</summary>
    public TrafficMeter Meter => Tunnel.Meter;

    public AppSettings Settings { get; }

    public ICommand ToggleConnection { get; }
    public ICommand OpenConfig { get; }
    public ICommand MeasureDelay { get; }
    public ICommand CheckConfig { get; }

    /// <summary>Узел Tailscale ждёт входа - на главной странице кнопка «Войти в Tailscale».</summary>
    public bool NeedsTailscaleLogin => Tunnel.LoginUrl is not null;

    public ICommand OpenTailscaleLogin { get; }

    /// <summary>
    /// Открыть страницу входа в браузере. Не вышло (нет браузера, Android без
    /// обработчика) - ссылка копируется в буфер, её можно открыть на другом устройстве.
    /// </summary>
    private async Task OpenTailscaleLoginAsync()
    {
        if (Tunnel.LoginUrl is not { } url) return;

        if (await Platform.Launcher.OpenUrlAsync(url))
        {
            Tunnel.ForgetLoginUrl();
            return;
        }

        await Platform.Clipboard.SetTextAsync(url);
        Notify(Loc.T("Tailscale_LinkCopied"));
    }

    // ===================== состояние туннеля =====================

    public TunnelState State => Tunnel.State;

    public bool IsConnected => State == TunnelState.Connected;

    // Отдельные флаги - для классов в разметке Avalonia (Classes.connected="{Binding IsConnected}")
    public bool IsConnecting => State == TunnelState.Connecting;
    public bool IsFailing => State == TunnelState.Failing;

    /// <summary>Доступ к Clash API для страниц.</summary>
    public IClashApi? Api => Tunnel.Api;

    /// <summary>Подмена клиента Clash API в тестах - передаётся сессии туннеля.</summary>
    internal Func<int, IClashApi> ClashApiFactory
    {
        get => Tunnel.ClashApiFactory;
        init => Tunnel.ClashApiFactory = value;
    }

    /// <summary>Подмена пауз в тестах - передаётся сессии туннеля.</summary>
    internal Func<TimeSpan, Task> Delay
    {
        get => Tunnel.Delay;
        init => Tunnel.Delay = value;
    }

    /// <summary>Сессия поменялась - разметка смотрит на свойства оболочки, поэтому пересылаем.</summary>
    private void OnTunnelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(TunnelSession.State):
                Raise(nameof(State));
                Raise(nameof(StateLabel));
                Raise(nameof(IsConnected));
                Raise(nameof(IsConnecting));
                Raise(nameof(IsFailing));
                Raise(nameof(PrimaryActionLabel));
                break;

            case nameof(TunnelSession.ActiveTun):
                RaiseMode();
                break;

            case nameof(TunnelSession.LoginUrl):
                Raise(nameof(NeedsTailscaleLogin));
                break;
        }
    }

    // ===================== навигация =====================

    /// <summary>Пункты меню. Страницы живут всё время работы, переход меняет только разметку.</summary>
    public IReadOnlyList<NavItem> NavItems => _navItems ??=
    [
        new("connection", Loc.T("Nav_Connection"), this),
        new("profiles", Loc.T("Nav_Profiles"), ProfilesPage),
        new("routing", Loc.T("Nav_Routing"), RoutingPage),
        new("connections", Loc.T("Nav_Connections"), ConnectionsPage),
        new("logs", Loc.T("Nav_Logs"), LogsPage),
        new("byedpi", Loc.T("Nav_ByeDpi"), ByeDpiPage),
        new("settings", Loc.T("Nav_Settings"), SettingsPage)
    ];

    private IReadOnlyList<NavItem>? _navItems;
    private NavItem? _selectedNav;

    /// <summary>
    /// Выбранный пункт. Уход со страницы останавливает её таймеры, приход -
    /// запускает: раньше это делали Loaded/Unloaded каждой вьюхи.
    /// </summary>
    public NavItem SelectedNav
    {
        get => _selectedNav ??= NavItems[0];
        set
        {
            if (value is null || ReferenceEquals(value, _selectedNav)) return;

            (SelectedNav.Page as PageViewModel)?.Deactivate();
            _selectedNav = value;
            (value.Page as PageViewModel)?.Activate();

            Raise();
        }
    }

    /// <summary>Сообщение в строке состояния и в логе - общая точка для страниц.</summary>
    public void Notify(string message)
    {
        Status = message;
        Append($"[cvpn] {message.ToLowerInvariant()}");
    }

    // ===================== режим =====================

    /// <summary>Режим запущенной сессии; если ядро не работает - то, что выбрано в настройках.</summary>
    private bool EffectiveTun => Tunnel.ActiveTun ?? Settings.TunEnabled;

    public string ModeTitle => EffectiveTun
        ? Tunnel.BackendTitle ?? "TUN"
        : Loc.T("Mode_SystemProxy");

    public string ModeDetail => EffectiveTun
        ? Loc.T("Mode_AllTraffic")
        : $"127.0.0.1:{Settings.MixedPort}";

    /// <summary>Режим активен только при живом туннеле - иначе это просто настройка.</summary>
    public bool ModeActive => Tunnel.ActiveTun is not null;

    /// <summary>Настройку поменяли на ходу: к текущей сессии она не относится.</summary>
    public bool ModePending => Tunnel.ActiveTun is { } tun && tun != Settings.TunEnabled;

    public string ModePendingHint => Settings.TunEnabled
        ? Loc.T("Mode_PendingTun")
        : Loc.T("Mode_PendingProxy");

    private void RaiseMode()
    {
        Raise(nameof(ModeTitle));
        Raise(nameof(ModeDetail));
        Raise(nameof(ModeActive));
        Raise(nameof(ModePending));
        Raise(nameof(ModePendingHint));
    }

    public string StateLabel => State switch
    {
        TunnelState.Connected => Loc.T("State_ConnectedCaps"),
        TunnelState.Connecting => Loc.T("State_ConnectingCaps"),
        TunnelState.Failing => Loc.T("State_FailedCaps"),
        _ => Loc.T("State_DisconnectedCaps")
    };

    public string PrimaryActionLabel => State is TunnelState.Connected or TunnelState.Connecting
        ? Loc.T("Action_Disconnect")
        : Loc.T("Action_Connect");

    public ServerProfile? Active
    {
        get => _active;
        set
        {
            if (_active is not null) _active.IsActive = false;
            Set(ref _active, value);
            if (_active is not null) _active.IsActive = true;
            _state.ActiveProfileName = _active?.Name;
            Raise(nameof(ActiveName));
            Raise(nameof(ChosenServer));
        }
    }

    /// <summary>
    /// Выбор сервера прямо на главной странице: то же, что «Выбрать» в профилях,
    /// включая переключение без перезапуска ядра.
    /// </summary>
    public ServerProfile? ChosenServer
    {
        get => _active;
        set
        {
            if (value is not null && !ReferenceEquals(value, _active)) _ = SelectServerAsync(value);
        }
    }

    /// <summary>Ядра нет или оно не отвечает - подключиться не выйдет, это надо видеть сразу.</summary>
    public bool CoreProblem { get; private set; } = true;

    public string SingBoxVersion
    {
        get => _singBoxVersion;
        private set => Set(ref _singBoxVersion, value);
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public int ActiveRuleCount => Rules.Count(r => r.Enabled);

    // ===================== подключение =====================

#if DEBUG
    /// <summary>Отладочный снимок: показать подключённое состояние без ядра.</summary>
    public void ShowDemoConnected(long up, long down)
    {
        Tunnel.ShowDemoConnected();
        Meter.ShowDemo(up, down);
        if (Active is not null) Active.LatencyMs = 84;
    }
#endif

    /// <summary>
    /// Подключиться по просьбе снаружи - из плитки в шторке Android. Если туннель
    /// уже поднят или поднимается, ничего не делает: повторное нажатие не должно
    /// его ронять.
    /// </summary>
    public void ConnectFromOutside()
    {
        if (State is TunnelState.Connected or TunnelState.Connecting) return;
        if (ToggleConnection.CanExecute(null)) ToggleConnection.Execute(null);
    }

    /// <summary>Переключить из плитки: подключено - отключиться, иначе подключиться.</summary>
    public void ToggleFromOutside()
    {
        if (State == TunnelState.Connecting) return;
        if (ToggleConnection.CanExecute(null)) ToggleConnection.Execute(null);
    }

    /// <summary>
    /// Перед установкой обновления: туннель снимается штатно - с возвратом прокси
    /// и kill switch, - а настройки сохраняются. Иначе установщик застал бы
    /// запущенное ядро и занятые файлы.
    /// </summary>
    public async Task StopForUpdateAsync()
    {
        if (State is TunnelState.Connected or TunnelState.Connecting or TunnelState.Failing)
            await Tunnel.DisconnectAsync();

        Persist();
    }

    /// <summary>Вызывается при закрытии приложения: нельзя оставить систему с чужим прокси.</summary>
    public async Task ShutdownAsync()
    {
        Platform.SystemProxy.Restore();
        Persist();
        await Tunnel.ShutdownAsync();
    }

    /// <summary>Автоподключение при старте - вызывается окном после загрузки.</summary>
    public async Task StartupAsync()
    {
        if (!Settings.AutoConnect || Active is null) return;

        Append("[cvpn] auto-connecting");
        await Tunnel.ConnectAsync();
    }

    /// <summary>
    /// Смена сервера. При живом туннеле идёт через селектор Clash API -
    /// ядро не перезапускается, существующие соединения не рвутся.
    /// </summary>
    public async Task SelectServerAsync(ServerProfile profile)
    {
        Active = profile;
        Persist();

        await Tunnel.SwitchSelectorAsync(profile);
    }

    // ===================== ядро =====================

    private async Task CheckAsync()
    {
        if (Active is null) return;

        try
        {
            var path = ConfigBuilder.Write([.. UsableProfiles], Active, ActiveRouting, Settings);
            var service = new SingBoxService(Settings.CorePath);
            var (ok, message) = await service.CheckConfigAsync(path);
            Status = ok ? Loc.T("Core_ConfigValid") : message;
            Append($"[cvpn] check: {Status}");
        }
        catch (Exception ex)
        {
            Tunnel.ReportFailure(ex.Message);
        }
    }

    /// <summary>Перечитать версию ядра - например, после смены пути.</summary>
    public void RefreshCoreVersion() => _ = DetectCoreAsync();

    private async Task DetectCoreAsync()
    {
        if (!File.Exists(Settings.CorePath))
        {
            SetCore(Loc.T("Core_NotFound"), problem: true);
            return;
        }

        try
        {
            var service = new SingBoxService(Settings.CorePath);
            var info = await service.GetInfoAsync();
            Core = info;
            // «sing-box version 1.14.6» не помещается в боковое меню - слово version лишнее
            SetCore(info.Version.Replace("sing-box version ", "sing-box ", StringComparison.Ordinal), problem: false);
        }
        catch
        {
            SetCore(Loc.T("Core_NotResponding"), problem: true);
        }
    }

    private void SetCore(string label, bool problem)
    {
        SingBoxVersion = label;
        CoreProblem = problem;
        Raise(nameof(CoreProblem));
    }

    /// <summary>Версия и возможности ядра: по ним редактор показывает только то, что ядро умеет.</summary>
    public CoreInfo Core { get; internal set; } = CoreInfo.Unknown;

    /// <summary>Протоколы, которые можно выбрать в редакторе профиля.</summary>
    public IReadOnlyList<ProtocolKind> AvailableProtocols =>
        [.. Enum.GetValues<ProtocolKind>().Where(Core.Supports)];

    /// <summary>Открывает сгенерированный config.json - удобно сверить с рабочим вручную.</summary>
    private async Task ShowGeneratedConfigAsync()
    {
        try
        {
            if (Active is not null) ConfigBuilder.Write([.. UsableProfiles], Active, ActiveRouting, Settings);

            if (!File.Exists(AppPaths.GeneratedConfig))
            {
                Status = Loc.T("Config_NotBuilt");
                return;
            }

            if (!await Platform.Launcher.OpenFileAsync(AppPaths.GeneratedConfig))
                Status = Loc.T("Config_OpenFailed", AppPaths.GeneratedConfig);
        }
        catch (Exception ex)
        {
            Status = Loc.T("Config_OpenFailed", ex.Message);
        }
    }

    // ===================== правила =====================

    /// <summary>Счётчик активных правил зависит и от состава списка, и от галочки в каждом правиле.</summary>
    private void SubscribeRules()
    {
        Rules.CollectionChanged += OnRulesChanged;
        foreach (var rule in Rules) rule.PropertyChanged += OnRulePropertyChanged;
    }

    private void UnsubscribeRules()
    {
        Rules.CollectionChanged -= OnRulesChanged;
        foreach (var rule in Rules) rule.PropertyChanged -= OnRulePropertyChanged;
    }

    private void OnRulesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var rule in e.NewItems?.OfType<RouteRule>() ?? [])
            rule.PropertyChanged += OnRulePropertyChanged;
        foreach (var rule in e.OldItems?.OfType<RouteRule>() ?? [])
            rule.PropertyChanged -= OnRulePropertyChanged;

        Raise(nameof(ActiveRuleCount));
    }

    private void OnRulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RouteRule.Enabled)) Dispatch(() => Raise(nameof(ActiveRuleCount)));
    }

    public void AddRule(MatchKind match, string value, RouteAction action)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        Rules.Add(new RouteRule { Match = match, Value = value.Trim(), Action = action });
        Raise(nameof(ActiveRuleCount));
        Persist();
    }

    // ===================== сохранение и журнал =====================

    public void Persist()
    {
        _state.Profiles = [.. Profiles];
        _state.RoutingProfiles = [.. RoutingProfiles];
        _state.ActiveRoutingProfile = ActiveRouting.Name;
        _state.Settings = Settings;

        try
        {
            var warning = ProfileStore.Save(_state);
            if (warning.Length > 0)
            {
                Status = warning;
                Append($"[cvpn] {warning}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Нет места или файл заблокирован: изменения в памяти живы, сообщаем, а не падаем
            Status = Loc.T("Store_SaveFailed", ex.Message);
            Append($"[cvpn] {Status}");
        }
    }

    /// <summary>
    /// Версия и путь к запущенному файлу - первое, что нужно знать при разборе
    /// «правка не подействовала»: часто работает не та сборка, которую собрали.
    /// </summary>
    private void StampBuild()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;

        Append($"[cvpn] build {version} · {Environment.ProcessPath}");

        var launcher = Platform.ElevatedLauncher;
        if (!launcher.IsSupported || !launcher.Exists || launcher.PathMatchesCurrent()) return;

        Append($"[cvpn] warning: the scheduled task launches a different file - {launcher.RegisteredPath()}");
        Append("[cvpn] recreate the task in settings, otherwise your changes will not apply");
    }

    /// <summary>Отметка о нажатии на круг - для диагностики привязок.</summary>
    public void NoteDialClick() =>
        Append($"[cvpn] dial clicked: state {StateLabel}, profile {Active?.Name ?? "none"}");

    public void Append(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        // В файл пишем всё; на экране остаются последние строки
        FileLog.Current.Write(line);

        Log.Add(LogEntry.Parse(line, DateTime.Now));
        while (Log.Count > MaxLogLines) Log.RemoveAt(0);
    }

    /// <summary>Вывод ядра приходит из фонового потока, а коллекции UI этого не прощают.</summary>
    public void Dispatch(Action action)
    {
        if (Platform.Ui.CheckAccess()) action();
        else Platform.Ui.Post(action);
    }

    // ===================== ITunnelHost =====================

    IReadOnlyList<ServerProfile> ITunnelHost.Profiles => UsableProfiles;

    /// <summary>
    /// Профили, которые умеет текущее ядро. Остальные в конфиг не попадают: все
    /// профили идут в него сразу, и один неподдерживаемый (Tailscale на Android)
    /// ронял ядро целиком - не работал ни один сервер.
    /// </summary>
    public IReadOnlyList<ServerProfile> UsableProfiles => [.. Profiles.Where(p => Core.Supports(p.Protocol))];

    void ITunnelHost.Log(string line) => Append(line);

    void ITunnelHost.SetStatus(string message) => Status = message;

    Task<string> ITunnelHost.StartByeDpiAsync() => ByeDpiPage.EnsureStartedAsync();

    Task ITunnelHost.StopByeDpiAsync() => ByeDpiPage.StopAsync();

    Task ITunnelHost.SwitchServerAsync(ServerProfile profile) => SelectServerAsync(profile);
}
