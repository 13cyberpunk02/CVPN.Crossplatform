using Avalonia;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.Threading;
using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Platform;
using CVPN.Services;
using CVPN.Tunnel;
using CVPN.UiTests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace CVPN.UiTests;

/// <summary>
/// Приложение для тестов интерфейса: настоящий App со всей разметкой, темами и
/// переводами, но данные во временном каталоге, а ядро, Clash API и система -
/// заглушки. В сеть и в настоящий sing-box тесты не ходят.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        TestEnvironment.Prepare();

        return AppBuilder.Configure<App>()
            .UseSkia()
            .UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}

public static class TestEnvironment
{
    private static readonly string DataDir =
        Path.Combine(Path.GetTempPath(), "cvpn-ui-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>Бэкенды ядра, которые выдал текущий экземпляр приложения.</summary>
    public static FakeBackends Backends { get; private set; } = new();

    /// <summary>Ошибки привязок и исключения в потоке UI с начала теста.</summary>
    public static ProblemSink Problems { get; } = new();

    public static string CorePath => Path.Combine(DataDir, "sing-box.exe");

    public static void Prepare()
    {
        Directory.CreateDirectory(DataDir);
        AppPaths.Configure(dataDir: DataDir);
        File.WriteAllBytes(CorePath, []);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(DataDir, recursive: true);
            }
            catch
            {
                // Временный каталог - не страшно, если журнал ещё открыт
            }
        };

        // Приложение создаётся заново на каждый тест, а этот метод - один раз на все.
        // Профили пишутся при каждом создании: иначе тема или выбор сервера,
        // сохранённые одним тестом, достались бы следующему
        App.ConfigurePlatform = common =>
        {
            Seed();
            Backends = new FakeBackends();
            return new PlatformServices
            {
                Ui = common.Ui,
                Dialogs = common.Dialogs,
                Files = common.Files,
                Clipboard = common.Clipboard,
                Launcher = Stubs.Instance,
                Lifetime = Stubs.Instance,
                Tunnel = Backends,
                TunPrivileges = Stubs.Instance
            };
        };

        Logger.Sink = Problems;
    }

    /// <summary>Каждый тест начинает с одних и тех же профилей и настроек.</summary>
    private static void Seed()
    {
        var state = new StoredState
        {
            Profiles =
            [
                Profile("Frankfurt", "de.example.net"),
                Profile("Amsterdam", "nl.example.net")
            ],
            ActiveProfileName = "Frankfurt",
            Settings = new AppSettings
            {
                CorePath = CorePath,
                Language = "en",
                Theme = "dark",
                // В сеть и в настоящее ядро тесты не ходят
                CheckUpdates = false,
                AutoUpdateSubscription = false,
                AutoConnect = false,
                AutoStart = false,
                // Заведомо закрытый порт - на случай, если подмена Clash API не сработает
                ClashApiPort = 1
            }
        };
        state.Migrate();
        ProfileStore.Save(state);
    }

    /// <summary>
    /// Готовит открытое приложение к тесту: подменяет Clash API и паузы, начинает
    /// собирать ошибки заново. Приложение само глотает исключения в потоке UI,
    /// чтобы не ронять туннель, - тест их видеть должен.
    /// </summary>
    public static ViewModels.MainViewModel StartTest()
    {
        var shell = App.Shell ?? throw new InvalidOperationException("App is not initialised");
        shell.Tunnel.ClashApiFactory = _ => new FakeClashApi();
        shell.Tunnel.Delay = _ => Task.CompletedTask;

        Problems.Clear();
        Dispatcher.UIThread.UnhandledException += (_, e) => Problems.Add($"UI exception: {e.Exception}");

        return shell;
    }

    private static ServerProfile Profile(string name, string host) => new()
    {
        Name = name,
        Host = host,
        Port = 8443,
        Protocol = ProtocolKind.VlessReality,
        Uuid = "8f1ce66e-719d-48b8-9ee6-804b52887082",
        PublicKey = "A32t3s5q0ea82zSZKJOtT-HrXKwkwa9r9pjgnRveVT8",
        ShortId = "f40fa49adab4f9a9",
        Sni = "www.google.com",
        Flow = "xtls-rprx-vision"
    };
}

/// <summary>
/// Ошибки привязок из журнала Avalonia и исключения потока UI - тест на них падает.
/// Предупреждения собираются отдельно: «Value is null» у привязок через #Root
/// бывает, пока страница собирается и DataContext ещё не дошёл, - это не поломка.
/// </summary>
public sealed class ProblemSink : ILogSink
{
    private readonly List<string> _items = [];
    private readonly List<string> _warnings = [];

    public IReadOnlyList<string> Items
    {
        get
        {
            lock (_items) return [.. _items];
        }
    }

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_items) return [.. _warnings];
        }
    }

    public void Clear()
    {
        lock (_items)
        {
            _items.Clear();
            _warnings.Clear();
        }
    }

    public void Add(string problem)
    {
        lock (_items) _items.Add(problem);
    }

    public bool IsEnabled(LogEventLevel level, string area) =>
        level >= LogEventLevel.Warning && area == LogArea.Binding;

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
    {
        if (IsEnabled(level, area)) Record(level, $"{level} {area}: {messageTemplate} ({source})");
    }

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate,
        params object?[] propertyValues)
    {
        if (!IsEnabled(level, area)) return;

        Record(level, $"{level} {area}: {messageTemplate} [{string.Join(", ", propertyValues)}] ({source})");
    }

    private void Record(LogEventLevel level, string text)
    {
        lock (_items) (level >= LogEventLevel.Error ? _items : _warnings).Add(text);
    }
}

public sealed class FakeBackends : ITunnelBackendProvider
{
    public List<FakeBackend> Created { get; } = [];

    public Task<ITunnelBackend> SelectAsync(AppSettings settings)
    {
        var backend = new FakeBackend();
        Created.Add(backend);
        return Task.FromResult<ITunnelBackend>(backend);
    }
}

public sealed class FakeBackend : ITunnelBackend
{
    public int Starts { get; private set; }

    public string Title => "TUN";
    public bool NeedsTunPrivileges => false;

#pragma warning disable CS0067 // ядро в этих тестах не пишет и не падает
    public event Action<string>? LineReceived;
    public event Action<CoreExit>? Exited;
#pragma warning restore CS0067

    public Task<(bool Ok, string Message)> StartAsync(string configPath)
    {
        Starts++;
        return Task.FromResult((true, ""));
    }

    public Task StopAsync() => Task.CompletedTask;
}

public sealed class FakeClashApi : IClashApi
{
#pragma warning disable CS0067 // трафик в этих тестах не нужен
    public event Action<long, long>? TrafficReceived;
#pragma warning restore CS0067

    public void Start()
    {
    }

    public Task StopAsync() => Task.CompletedTask;

    public Task<int> MeasureDelayAsync(string outboundTag = ConfigBuilder.ProxyTag, CancellationToken ct = default) =>
        Task.FromResult(42);

    public Task<bool> SelectAsync(string outboundTag, CancellationToken ct = default) => Task.FromResult(true);

    public Task<string?> GetSelectedAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task<List<ConnectionInfo>> GetConnectionsAsync(CancellationToken ct = default) =>
        Task.FromResult(new List<ConnectionInfo>());

    public Task<bool> CloseConnectionAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
}

/// <summary>Окружение, которое в тестах интерфейса не участвует.</summary>
public sealed class Stubs : ILauncher, IAppLifetime, ITunPrivileges
{
    public static Stubs Instance { get; } = new();

    public bool CanOpenFiles => false;
    public Task<bool> OpenFileAsync(string path) => Task.FromResult(false);
    public Task<bool> OpenFolderAsync(string path) => Task.FromResult(false);
    public Task<bool> OpenUrlAsync(string url) => Task.FromResult(false);

    public void Shutdown()
    {
    }

    public bool Restart() => false;

    public Task<(PrivilegeOutcome Outcome, string Message)> EnsureAsync() =>
        Task.FromResult((PrivilegeOutcome.Ready, ""));
}
