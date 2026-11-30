using System.Collections.Concurrent;
using CVPN.Core;
using CVPN.Models;
using CVPN.Platform;
using CVPN.Services;
using CVPN.Tunnel;
using CVPN.ViewModels;

namespace CVPN.Tests.Tunnel;

/// <summary>
/// Однопоточный «поток UI» для тестов. В приложении продолжения async-кода
/// возвращаются в поток UI, и MainViewModel на это рассчитывает. Здесь так же:
/// тест и все продолжения выполняются по очереди в одном потоке, без гонок.
/// </summary>
public sealed class UiThread : SynchronizationContext
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private Thread? _thread;

    public bool IsCurrent => Thread.CurrentThread == _thread;

    public bool IsFinished => _queue.IsAddingCompleted;

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // Тест закончился, а кто-то ещё просит поток UI (например, перепроверка команд).
            // Выполняем на месте, чтобы ничего не повисло в чужом тесте
            d(state);
        }
    }

    public static void Run(Func<UiThread, Task> body)
    {
        var ui = new UiThread { _thread = Thread.CurrentThread };
        var previous = Current;
        SetSynchronizationContext(ui);

        try
        {
            var task = WithLimit(body(ui));
            task.ContinueWith(_ => ui._queue.CompleteAdding(), TaskScheduler.Default);

            foreach (var (callback, state) in ui._queue.GetConsumingEnumerable())
                callback(state);

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    private static async Task WithLimit(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(Limit)).ConfigureAwait(false) != task)
            throw new TimeoutException($"The test did not finish in {Limit.TotalSeconds} s");

        await task.ConfigureAwait(false);
    }
}

/// <summary>
/// MainViewModel с подставным окружением: ядро, Clash API, kill switch и
/// системный прокси - заглушки, которые запоминают, что с ними делали.
/// Данные - во временном каталоге, в сеть ничего не ходит.
/// </summary>
public sealed class TunnelHarness : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvpn-tunnel-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _previousDataDir = AppPaths.DataDir;

    public TunnelHarness(UiThread ui, Action<StoredState>? configure = null)
    {
        Directory.CreateDirectory(_dir);
        AppPaths.Configure(dataDir: _dir);

        CorePath = Path.Combine(_dir, "sing-box.exe");
        File.WriteAllBytes(CorePath, []);

        var state = new StoredState
        {
            Profiles = [TestData.Reality("Frankfurt"), TestData.WebSocket("Amsterdam")],
            ActiveProfileName = "Frankfurt",
            Settings = new AppSettings
            {
                CorePath = CorePath,
                TunEnabled = true,
                // В сеть из тестов не ходим
                CheckUpdates = false,
                AutoUpdateSubscription = false,
                AutoConnect = false,
                AutoReconnect = false,
                AutoSelectFastest = false,
                KillSwitch = false,
                ByeDpiEnabled = false
            }
        };
        configure?.Invoke(state);
        state.Migrate();
        ProfileStore.Save(state);

        Ui = new FakeUi(ui);

        var platform = new PlatformServices
        {
            Ui = Ui,
            Dialogs = Nothing.Instance,
            Files = Nothing.Instance,
            Clipboard = Nothing.Instance,
            Launcher = Nothing.Instance,
            Lifetime = Nothing.Instance,
            Tunnel = Backends,
            TunPrivileges = Nothing.Instance,
            SystemProxy = Proxy,
            KillSwitch = KillSwitch
        };

        Vm = new MainViewModel(platform)
        {
            ClashApiFactory = _ =>
            {
                var api = new FakeClashApi();
                ConfigureApi?.Invoke(api);
                Apis.Add(api);
                return api;
            },
            // Паузы перед повтором - без ожидания, но с возвратом в очередь потока UI
            Delay = _ => Delay()
        };
    }

    public MainViewModel Vm { get; }
    public FakeUi Ui { get; }
    public FakeBackends Backends { get; } = new();
    public FakeSystemProxy Proxy { get; } = new();
    public FakeKillSwitch KillSwitch { get; } = new();
    public List<FakeClashApi> Apis { get; } = [];
    public string CorePath { get; }

    /// <summary>Настройка каждого нового клиента Clash API - например, какие задержки он отдаёт.</summary>
    public Action<FakeClashApi>? ConfigureApi { get; set; }

    /// <summary>Пауза перед повтором. По умолчанию мгновенная; тест может её придержать.</summary>
    public Func<Task> Delay { get; set; } = async () => await Task.Yield();

    public FakeBackend Backend => Backends.Created[^1];
    public FakeClashApi Api => Apis[^1];

    public Task ToggleAsync() => ((AsyncRelayCommand)Vm.ToggleConnection).ExecuteAsync();

    /// <summary>Ждёт, пока условие станет верным: цепочки после падения ядра идут в фоне.</summary>
    public static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Did not happen: " + what);
            await Task.Delay(5);
        }
    }

    public bool LogContains(string text) =>
        Vm.Log.Any(e => e.Raw.Contains(text, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        // MainViewModel направил перепроверку команд в наш поток UI - возвращаем как было
        CommandRequery.Post = action => action();
        AppPaths.Configure(dataDir: _previousDataDir);

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Временный каталог - не страшно, если что-то осталось
        }
    }
}

public sealed class FakeUi(UiThread ui) : IUiDispatcher
{
    public List<FakeTimer> Timers { get; } = [];

    public bool CheckAccess() => ui.IsCurrent;

    public void Post(Action action) => ui.Post(_ => action(), null);

    public IUiTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = new FakeTimer(interval, tick);
        Timers.Add(timer);
        return timer;
    }

    /// <summary>Таймер сторожа подключения, если он запущен.</summary>
    public FakeTimer? Watchdog => Timers.LastOrDefault(t => t.Interval == Failover.CheckInterval && t.IsRunning);
}

public sealed class FakeTimer(TimeSpan interval, Action tick) : IUiTimer
{
    public TimeSpan Interval { get; } = interval;
    public bool IsRunning { get; private set; }

    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;

    public void Tick() => tick();
}

public sealed class FakeBackends : ITunnelBackendProvider
{
    public List<FakeBackend> Created { get; } = [];

    /// <summary>Каким будет следующий бэкенд. По умолчанию запускается успешно.</summary>
    public Func<FakeBackend> Next { get; set; } = () => new FakeBackend();

    public Task<ITunnelBackend> SelectAsync(AppSettings settings)
    {
        var backend = Next();
        Created.Add(backend);
        return Task.FromResult<ITunnelBackend>(backend);
    }
}

public sealed class FakeBackend : ITunnelBackend
{
    public (bool Ok, string Message) StartResult { get; init; } = (true, "");

    public string? ConfigPath { get; private set; }
    public int Starts { get; private set; }
    public int Stops { get; private set; }

    public string Title => "TUN";
    public bool NeedsTunPrivileges => false;

    public event Action<string>? LineReceived;
    public event Action<CoreExit>? Exited;

    public Task<(bool Ok, string Message)> StartAsync(string configPath)
    {
        Starts++;
        ConfigPath = configPath;
        return Task.FromResult(StartResult);
    }

    public Task StopAsync()
    {
        Stops++;
        return Task.CompletedTask;
    }

    /// <summary>Строка от ядра. Как в жизни - из фонового потока.</summary>
    public Task EmitAsync(string line) => Task.Run(() => LineReceived?.Invoke(line));

    /// <summary>Ядро упало само. Как в жизни - из фонового потока.</summary>
    public Task CrashAsync(int code = 1) => Task.Run(() => Exited?.Invoke(new CoreExit(code, Graceful: false)));

    /// <summary>Падение, уже перенесённое в поток UI, - обрабатывается ровно в этот момент.</summary>
    public void CrashNow(int code = 1) => Exited?.Invoke(new CoreExit(code, Graceful: false));
}

public sealed class FakeClashApi : IClashApi
{
    public event Action<long, long>? TrafficReceived;

    public bool Started { get; private set; }
    public bool Stopped { get; private set; }
    public List<string> Selected { get; } = [];

    /// <summary>Задержка через outbound по его тегу; -1 - сервер не ответил.</summary>
    public Func<string, int> DelayFor { get; set; } = _ => 42;

    public void Start() => Started = true;

    public Task StopAsync()
    {
        Stopped = true;
        return Task.CompletedTask;
    }

    public Task<int> MeasureDelayAsync(string outboundTag = ConfigBuilder.ProxyTag, CancellationToken ct = default) =>
        Task.FromResult(DelayFor(outboundTag));

    /// <summary>
    /// Сколько первых запросов выбора сервера API отклоняет: ядро ещё запускается
    /// (качает наборы правил), и Clash API не отвечает.
    /// </summary>
    public int NotReadyFor { get; set; }

    /// <summary>Сколько раз просили выбрать сервер, включая отклонённые.</summary>
    public int SelectAttempts { get; private set; }

    /// <summary>Вызывается при каждом запросе выбора - например, чтобы отключиться посреди ожидания.</summary>
    public Action<int>? OnSelect { get; set; }

    public Task<bool> SelectAsync(string outboundTag, CancellationToken ct = default)
    {
        SelectAttempts++;
        OnSelect?.Invoke(SelectAttempts);
        if (SelectAttempts <= NotReadyFor) return Task.FromResult(false);

        Selected.Add(outboundTag);
        return Task.FromResult(true);
    }

    public Task<string?> GetSelectedAsync(CancellationToken ct = default) =>
        Task.FromResult(Selected.LastOrDefault());

    public Task<List<ConnectionInfo>> GetConnectionsAsync(CancellationToken ct = default) =>
        Task.FromResult(new List<ConnectionInfo>());

    public Task<bool> CloseConnectionAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>Замер трафика от ядра. Как в жизни - из фонового потока.</summary>
    public Task PushTrafficAsync(long up, long down) => Task.Run(() => TrafficReceived?.Invoke(up, down));
}

public sealed class FakeSystemProxy : ISystemProxy
{
    public bool IsSupported => true;
    public int? EnabledPort { get; private set; }
    public int Restores { get; private set; }

    public void Enable(int port) => EnabledPort = port;

    public void Restore()
    {
        EnabledPort = null;
        Restores++;
    }
}

public sealed class FakeKillSwitch : IKillSwitch
{
    public bool IsSupported => true;
    public bool IsActive { get; private set; }
    public int Enables { get; private set; }

    public Task<string> EnableAsync(string corePath, string? byeDpiPath)
    {
        Enables++;
        IsActive = true;
        return Task.FromResult("");
    }

    public Task<string> DisableAsync()
    {
        IsActive = false;
        return Task.FromResult("");
    }

    public Task RestoreAfterCrashAsync() => Task.CompletedTask;
}

/// <summary>Окружение, которое в тестах подключения не участвует.</summary>
public sealed class Nothing : IDialogService, IFilePicker, IClipboardService, ILauncher, IAppLifetime, ITunPrivileges
{
    public static Nothing Instance { get; } = new();

    public Task<bool> ConfirmAsync(string message) => Task.FromResult(true);
    public Task<ServerProfile?> EditProfileAsync(ServerProfile? existing, IReadOnlyList<CVPN.Models.Enums.ProtocolKind> protocols) => Task.FromResult<ServerProfile?>(null);
    public Task ShowExportAsync(string payload, string title, string subtitle) => Task.CompletedTask;

    public Task<PickedFile?> OpenAsync(string title, IReadOnlyList<FileFilter> filters, string? startDirectory = null) =>
        Task.FromResult<PickedFile?>(null);

    public Task SetTextAsync(string text) => Task.CompletedTask;
    public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);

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
