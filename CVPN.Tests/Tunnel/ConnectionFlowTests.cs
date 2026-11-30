using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Services;

namespace CVPN.Tests.Tunnel;

/// <summary>
/// Подключение, отключение и восстановление после падения ядра - самая
/// рискованная часть MainViewModel. Ядро, Clash API и система подставные.
/// </summary>
// Последовательно с ProfileStoreTests и SecretTests: все трогают AppPaths и Secret
[Collection("SecretState")]
public class ConnectionFlowTests
{
    // ===================== подключение =====================

    [Fact]
    public void Connect_starts_core_and_selects_the_active_server() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Connected, t.Vm.State);
        Assert.Equal(1, t.Backend.Starts);
        Assert.Equal(AppPaths.GeneratedConfig, t.Backend.ConfigPath);
        Assert.True(File.Exists(AppPaths.GeneratedConfig));

        var tags = ConfigBuilder.BuildTags([.. t.Vm.Profiles]);
        Assert.True(t.Api.Started);
        Assert.Equal(tags[t.Vm.Active!], Assert.Single(t.Api.Selected));
    });

    [Fact]
    public void Connect_without_profiles_explains_and_stays_disconnected() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s =>
        {
            s.Profiles = [];
            s.ActiveProfileName = null;
        });

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Disconnected, t.Vm.State);
        Assert.Empty(t.Backends.Created);
        Assert.NotEmpty(t.Vm.Status);
    });

    [Fact]
    public void Missing_core_file_fails_without_starting_anything() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        File.Delete(t.CorePath);

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Failing, t.Vm.State);
        Assert.Empty(t.Backends.Created);
        Assert.Contains(t.CorePath, t.Vm.Status);
    });

    [Fact]
    public void Failed_start_shows_the_reason_and_releases_the_backend() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        t.Backends.Next = () => new FakeBackend { StartResult = (false, "port 9090 is busy") };

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Failing, t.Vm.State);
        Assert.Equal("port 9090 is busy", t.Vm.Status);
        Assert.Equal(1, t.Backend.Stops);
        Assert.Empty(t.Apis);
    });

    [Fact]
    public void Second_start_over_a_live_tunnel_is_ignored() => UiThread.Run(async ui =>
    {
        // Второй запуск затирал ссылку на первое ядро: процесс оставался без хозяина
        using var t = new TunnelHarness(ui, s => s.Settings.AutoConnect = true);

        await t.ToggleAsync();
        await t.Vm.StartupAsync();

        Assert.Single(t.Backends.Created);
        Assert.Equal(TunnelState.Connected, t.Vm.State);
        Assert.True(t.LogContains("already connected"));
    });

    [Fact]
    public void System_proxy_mode_sets_the_proxy_and_disconnect_restores_it() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s =>
        {
            s.Settings.TunEnabled = false;
            s.Settings.MixedPort = 2080;
        });

        await t.ToggleAsync();
        Assert.Equal(2080, t.Proxy.EnabledPort);

        await t.ToggleAsync();
        Assert.Null(t.Proxy.EnabledPort);
        Assert.Equal(TunnelState.Disconnected, t.Vm.State);
    });

    [Fact]
    public void Window_bindings_hear_about_tunnel_changes() => UiThread.Run(async ui =>
    {
        // Разметка смотрит на свойства MainViewModel, а меняются они в TunnelSession:
        // без пересылки кнопка и статус застыли бы, хотя туннель работает
        using var t = new TunnelHarness(ui);
        var raised = new HashSet<string?>();
        t.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await t.ToggleAsync();

        Assert.Subset(raised, new HashSet<string?>
        {
            nameof(t.Vm.State), nameof(t.Vm.IsConnected), nameof(t.Vm.IsConnecting),
            nameof(t.Vm.StateLabel), nameof(t.Vm.PrimaryActionLabel),
            nameof(t.Vm.ModeActive), nameof(t.Vm.ModeTitle)
        });
        Assert.True(t.Vm.IsConnected);
        Assert.True(t.Vm.ModeActive);
        Assert.Equal("TUN", t.Vm.ModeTitle);
    });

    // ===================== профиль, которого ядро не умеет =====================

    // Ядро для Android собрано без Tailscale
    private static readonly CoreInfo PhoneCore =
        CoreInfo.Parse("sing-box version 1.14.6\nTags: with_utls,with_clash_api,with_quic\n");

    private static ServerProfile TailscaleProfile() =>
        new() { Name = "Home tailnet", Protocol = ProtocolKind.Tailscale, StateId = "ts" };

    [Fact]
    public void Unsupported_profile_does_not_break_the_others() => UiThread.Run(async ui =>
    {
        // Раньше все профили шли в конфиг, и один Tailscale на Android ронял ядро:
        // не работал ни один сервер
        using var t = new TunnelHarness(ui, s => s.Profiles.Add(TailscaleProfile()));
        t.Vm.Core = PhoneCore;

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Connected, t.Vm.State);
        var config = File.ReadAllText(t.Backend.ConfigPath!);
        Assert.DoesNotContain("\"tailscale\"", config);
        Assert.DoesNotContain("\"endpoints\"", config);
    });

    [Fact]
    public void Selecting_an_unsupported_profile_explains_instead_of_starting() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s =>
        {
            s.Profiles.Add(TailscaleProfile());
            s.ActiveProfileName = "Home tailnet";
        });
        t.Vm.Core = PhoneCore;

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Failing, t.Vm.State);
        Assert.Contains("tailscale", t.Vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(t.Backends.Created);
    });

    // ===================== вход в Tailscale =====================

    [Fact]
    public void Tailscale_sign_in_link_shows_a_button_until_disconnect() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        await t.ToggleAsync();
        Assert.False(t.Vm.NeedsTailscaleLogin);

        await t.Backend.EmitAsync(
            "+0300 2026-12-01 10:15:02 INFO endpoint/tailscale[Home]: Waiting for authentication: https://login.tailscale.com/a/1a2b3c");
        await TunnelHarness.WaitUntil(() => t.Vm.NeedsTailscaleLogin, "sign-in button shown");

        Assert.Equal("https://login.tailscale.com/a/1a2b3c", t.Vm.Tunnel.LoginUrl);
        Assert.True(t.Vm.OpenTailscaleLogin.CanExecute(null));

        await t.ToggleAsync();
        Assert.False(t.Vm.NeedsTailscaleLogin);
    });

    // ===================== медленный старт ядра =====================

    [Fact]
    public void Server_is_selected_even_when_the_core_starts_slowly() => UiThread.Run(async ui =>
    {
        // Ядро при старте качает наборы правил через VPN-сервер, и всё это время
        // Clash API молчит. Раньше выбор сдавался через 3 секунды (10 попыток), и
        // ядро брало сервер из своего кэша, а не выбранный
        using var t = new TunnelHarness(ui);
        t.ConfigureApi = api => api.NotReadyFor = 20;

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Connected, t.Vm.State);
        var tags = ConfigBuilder.BuildTags([.. t.Vm.Profiles]);
        Assert.Equal(tags[t.Vm.Active!], Assert.Single(t.Api.Selected));
        Assert.True(t.LogContains("still starting"));
        Assert.False(t.LogContains("could not select"));
    });

    [Fact]
    public void Selection_gives_up_eventually_but_the_tunnel_stays_up() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        t.ConfigureApi = api => api.NotReadyFor = int.MaxValue;

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Connected, t.Vm.State);
        Assert.True(t.LogContains("could not select"));
        Assert.Empty(t.Api.Selected);
    });

    [Fact]
    public void Disconnect_while_waiting_for_the_core_does_not_bring_the_tunnel_back() => UiThread.Run(async ui =>
    {
        // Пока ждали Clash API, пользователь нажал «Отключить». Раньше запуск после
        // ожидания шёл дальше: включал kill switch и показывал «Подключено» поверх снятого туннеля
        using var t = new TunnelHarness(ui, s => s.Settings.KillSwitch = true);
        Task? disconnect = null;
        t.ConfigureApi = api =>
        {
            api.NotReadyFor = int.MaxValue;
            api.OnSelect = n =>
            {
                if (n == 5) disconnect = t.ToggleAsync();
            };
        };

        await t.ToggleAsync();
        await disconnect!;

        Assert.Equal(TunnelState.Disconnected, t.Vm.State);
        Assert.Equal(0, t.KillSwitch.Enables);
        Assert.False(t.KillSwitch.IsActive);
        Assert.Null(t.Vm.Api);
        Assert.Null(t.Ui.Watchdog);
        Assert.Equal("00:00:00", t.Vm.Meter.Uptime);
    });

    [Fact]
    public void Core_crash_while_waiting_for_the_core_does_not_bring_the_tunnel_back() => UiThread.Run(async ui =>
    {
        // Ядро упало, пока качало наборы правил. Без автопереподключения обработчик
        // только показывает ошибку и туннель не снимает - раньше запуск после ожидания
        // шёл дальше и затирал «Ошибку» статусом «Подключено»
        using var t = new TunnelHarness(ui, s => s.Settings.KillSwitch = true);
        t.ConfigureApi = api =>
        {
            api.NotReadyFor = int.MaxValue;
            api.OnSelect = n =>
            {
                if (n == 5) t.Backend.CrashNow();
            };
        };

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Failing, t.Vm.State);
        Assert.Equal(0, t.KillSwitch.Enables);
        Assert.Null(t.Ui.Watchdog);
    });

    // ===================== отключение =====================

    [Fact]
    public void Disconnect_stops_core_api_and_kill_switch() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s => s.Settings.KillSwitch = true);

        await t.ToggleAsync();
        Assert.True(t.KillSwitch.IsActive);

        await t.ToggleAsync();

        Assert.Equal(TunnelState.Disconnected, t.Vm.State);
        Assert.Equal(1, t.Backend.Stops);
        Assert.True(t.Api.Stopped);
        Assert.False(t.KillSwitch.IsActive);
        Assert.Equal("00:00:00", t.Vm.Meter.Uptime);
    });

    [Fact]
    public void Traffic_from_the_core_reaches_the_meter() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        await t.ToggleAsync();

        await t.Api.PushTrafficAsync(up: 1024, down: 3 * 1024 * 1024);

        await TunnelHarness.WaitUntil(() => t.Vm.Meter.Session.HasData, "traffic is counted");
        Assert.NotEqual("0.0", t.Vm.Meter.Download);
    });

    // ===================== падение ядра =====================

    [Fact]
    public void Crash_without_auto_reconnect_shows_failure() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        await t.ToggleAsync();

        await t.Backend.CrashAsync(code: 2);

        await TunnelHarness.WaitUntil(() => t.Vm.State == TunnelState.Failing, "state is Failing");
        Assert.Single(t.Backends.Created);
    });

    [Fact]
    public void Crashed_core_is_restarted_with_auto_reconnect() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();
        var first = t.Backend;

        await first.CrashAsync();

        await TunnelHarness.WaitUntil(
            () => t.Backends.Created.Count == 2 && t.Vm.State == TunnelState.Connected, "core restarted");
        Assert.Equal(1, first.Stops);
        Assert.Equal(1, t.Backend.Starts);
    });

    [Fact]
    public void Restarts_give_up_after_the_limit() => UiThread.Run(async ui =>
    {
        // Ядро падает снова и снова: сдаёмся и показываем ошибку, а не крутимся вечно
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();

        for (var restart = 1; restart <= Failover.MaxRestarts; restart++)
        {
            await t.Backend.CrashAsync();
            var expected = restart + 1;
            await TunnelHarness.WaitUntil(
                () => t.Backends.Created.Count == expected && t.Vm.State == TunnelState.Connected,
                $"restart {restart}");
        }

        await t.Backend.CrashAsync();

        await TunnelHarness.WaitUntil(() => t.Vm.State == TunnelState.Failing, "gave up");
        Assert.Equal(Failover.MaxRestarts + 1, t.Backends.Created.Count);
    });

    [Fact]
    public void Disconnect_during_the_restart_pause_cancels_the_restart() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();

        var pause = new TaskCompletionSource();
        t.Delay = () => pause.Task;

        await t.Backend.CrashAsync();
        await TunnelHarness.WaitUntil(() => t.Vm.State == TunnelState.Connecting, "waiting to restart");

        // Пользователь нажал «Отключить», пока шла пауза перед перезапуском
        await t.ToggleAsync();
        pause.SetResult();
        await Task.Delay(50);

        Assert.Equal(TunnelState.Disconnected, t.Vm.State);
        Assert.Single(t.Backends.Created);
    });

    [Fact]
    public void Stale_tun_adapter_is_retried_once() => UiThread.Run(async ui =>
    {
        // Windows освобождает адаптер с задержкой: одна автоматическая попытка обычно проходит
        using var t = new TunnelHarness(ui);
        await t.ToggleAsync();

        await t.Backend.EmitAsync("FATAL start service: configure tun interface: Cannot create a file");
        await t.Backend.CrashAsync();
        await TunnelHarness.WaitUntil(
            () => t.Backends.Created.Count == 2 && t.Vm.State == TunnelState.Connected, "retried");

        // Та же ошибка снова - второй автоматической попытки нет
        await t.Backend.EmitAsync("FATAL start service: configure tun interface: Cannot create a file");
        await t.Backend.CrashAsync();
        await TunnelHarness.WaitUntil(() => t.Vm.State == TunnelState.Failing, "no second retry");
        Assert.Equal(2, t.Backends.Created.Count);
    });

    // ===================== сторож подключения =====================

    [Fact]
    public void Watchdog_switches_to_a_live_server_after_repeated_failures() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();

        var tags = ConfigBuilder.BuildTags([.. t.Vm.Profiles]);
        var spare = t.Vm.Profiles.Single(p => p.Name == "Amsterdam");
        // Текущий сервер (через селектор proxy) молчит, запасной отвечает
        t.Api.DelayFor = tag => tag == tags[spare] ? 50 : -1;

        var watchdog = t.Ui.Watchdog ?? throw new InvalidOperationException("watchdog is not running");
        for (var i = 0; i < Failover.FailuresBeforeSwitch; i++)
        {
            watchdog.Tick();
            await TunnelHarness.WaitUntil(() => t.LogContains($"({i + 1}/{Failover.FailuresBeforeSwitch})")
                                               || ReferenceEquals(t.Vm.Active, spare), $"check {i + 1}");
        }

        await TunnelHarness.WaitUntil(() => ReferenceEquals(t.Vm.Active, spare), "switched to the spare");
        Assert.Equal(tags[spare], t.Api.Selected[^1]);
        // Сервер сменился через селектор - ядро не перезапускалось
        Assert.Single(t.Backends.Created);
    });

    [Fact]
    public void Watchdog_stays_put_when_no_server_answers() => UiThread.Run(async ui =>
    {
        // Не отвечает никто - скорее всего, пропал сам интернет: метаться бессмысленно
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();
        var current = t.Vm.Active;
        t.Api.DelayFor = _ => -1;

        var watchdog = t.Ui.Watchdog!;
        for (var i = 0; i < Failover.FailuresBeforeSwitch; i++)
        {
            watchdog.Tick();
            await Task.Delay(20);
        }

        await TunnelHarness.WaitUntil(() => t.LogContains("no server answers"), "gave up looking");
        Assert.Same(current, t.Vm.Active);
    });

    [Fact]
    public void Watchdog_is_off_without_auto_reconnect() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui);
        await t.ToggleAsync();

        Assert.Null(t.Ui.Watchdog);
    });

    [Fact]
    public void Watchdog_stops_on_disconnect() => UiThread.Run(async ui =>
    {
        using var t = new TunnelHarness(ui, s => s.Settings.AutoReconnect = true);
        await t.ToggleAsync();
        Assert.NotNull(t.Ui.Watchdog);

        await t.ToggleAsync();

        Assert.Null(t.Ui.Watchdog);
    });
}
