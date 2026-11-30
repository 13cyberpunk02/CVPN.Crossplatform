using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using CVPN.ViewModels;

namespace CVPN;

#if DEBUG
/// <summary>
/// Инструменты для проверки вёрстки без ручных кликов. Только в Debug-сборке:
/// в релизе вызовы partial-методов удаляет компилятор.
/// </summary>
public partial class App
{
    partial void ApplyDebugArguments(MainViewModel shell)
    {
        // --page=routing - сразу открыть страницу: удобно проверять вёрстку
        var page = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--page=", StringComparison.Ordinal))?["--page=".Length..];
        var target = shell.NavItems.FirstOrDefault(n => n.Key == page);
        if (target is not null) shell.SelectedNav = target;

        // --theme=light - тема только на этот запуск, в настройки не пишется
        var theme = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--theme=", StringComparison.Ordinal))?["--theme=".Length..];
        if (theme is not null) ApplyTheme(theme);

        // --demo - график и список соединений с выдуманными данными: для снимков вёрстки
        if (Environment.GetCommandLineArgs().Contains("--demo")) FillDemo(shell);
    }

    /// <summary>
    /// Debug: --snapshot=путь.png[:ширина] - отрисовать окно в картинку и выйти.
    /// Рисуется только наше дерево элементов, а не экран: в кадр не попадёт
    /// ничего постороннего. Нужно, чтобы проверять вёрстку без ручных кликов.
    /// </summary>
    partial void ScheduleSnapshot()
    {
        var arg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--snapshot=", StringComparison.Ordinal));
        if (arg is null || _topLevel is not Window window) return;

        // Формат: путь.png[|ширина[|высота[|задержка, мс]]] - задержка нужна, чтобы поймать кадр анимации
        var parts = arg["--snapshot=".Length..].Split('|');
        var spec = parts[0];
        var width = parts.Length > 1 && int.TryParse(parts[1], out var w) ? w : 980;
        var height = parts.Length > 2 && int.TryParse(parts[2], out var h) ? h : width < 720 ? 820 : 660;
        var delay = parts.Length > 3 && int.TryParse(parts[3], out var ms) ? ms : 1200;

        window.Width = width;
        window.Height = height;

        var scrollEnd = Environment.GetCommandLineArgs().Contains("--scroll-end");

        window.Opened += async (_, _) =>
        {
            await Task.Delay(delay);

            // --scroll-end: показать низ длинной страницы - окно не бывает выше экрана
            if (scrollEnd)
            {
                foreach (var scroll in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ScrollViewer>())
                    scroll.ScrollToEnd();
                await Task.Delay(500);
            }

            var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
            bitmap.Render(window);
            // Отладочный код: PNG по умолчанию устраивает, новая перегрузка с параметрами кодека не нужна
#pragma warning disable CS0618
            bitmap.Save(spec);
#pragma warning restore CS0618

            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        };
    }

    private static void FillDemo(MainViewModel shell)
    {
        var random = new Random(7);

        shell.SettingsPage.ShowDemoUpdate(new Services.ReleaseInfo("1.2.0", "https://github.com", "",
        [
            new Services.ReleaseAsset("CVPN-1.2.0-setup.exe", "https://github.com", 30_477_072, null),
            new Services.ReleaseAsset("CVPN-1.2.0-portable.zip", "https://github.com", 88_953_583, null)
        ]));

        // Две подписки: обычная и та, у которой кончается срок
        const long gb = 1024L * 1024 * 1024;
        var main = new Models.Subscription { Url = "https://panel.example.net/sub/demo" };
        main.Apply(new Models.SubscriptionInfo("Example VPN · Premium", 3 * gb, 38 * gb, 100 * gb,
            DateTimeOffset.Now.AddDays(34)));
        var spare = new Models.Subscription { Url = "https://spare.example.org/s/demo" };
        spare.Apply(new Models.SubscriptionInfo("", gb / 2, 46 * gb, 50 * gb, DateTimeOffset.Now.AddDays(2)));
        shell.Settings.Subscriptions.Clear();
        shell.Settings.Subscriptions.Add(main);
        shell.Settings.Subscriptions.Add(spare);

        shell.Meter.Session.Begin(shell.Active?.Name ?? "Demo", DateTimeOffset.Now.AddSeconds(-5077));
        long lastUp = 0, lastDown = 0;
        for (var i = 0; i < 60; i++)
        {
            var wave = Math.Sin(i / 6.0) * 0.5 + 0.5;
            var down = (long)((300 + 2200 * wave + random.Next(0, 600)) * 1024);
            var up = (long)((40 + 260 * (1 - wave) + random.Next(0, 90)) * 1024);
            if (i is > 38 and < 44) down *= 2;

            shell.Meter.Session.Add(up, down);
            shell.Meter.Traffic.Push(up, down);
            (lastUp, lastDown) = (up, down);
        }

        shell.ShowDemoConnected(lastUp, lastDown);

        foreach (var line in (string[])
        [
            "[cvpn] building configuration",
            "[cvpn] connecting to Amsterdam - Reality (vless · reality)",
            "+0300 2026-11-10 14:02:11 INFO network: updated default interface Ethernet, index 12",
            "+0300 2026-11-10 14:02:11 INFO inbound/tun[tun-in]: started at tun0",
            "+0300 2026-11-10 14:02:11 INFO sing-box started (0.41s)",
            "+0300 2026-11-10 14:02:12 INFO [3527064221 0ms] inbound/tun[tun-in]: inbound connection to www.youtube.com:443",
            "+0300 2026-11-10 14:02:12 INFO [3527064221 12ms] outbound/vless[proxy]: outbound connection to www.youtube.com:443",
            "+0300 2026-11-10 14:02:13 DEBUG dns: exchanged api.telegram.org A 149.154.167.220 300",
            "+0300 2026-11-10 14:02:14 WARN [1873009917 5.01s] outbound/direct[direct]: dial tcp 10.0.0.15:445: i/o timeout",
            "+0300 2026-11-10 14:02:15 INFO [2208815310 0ms] inbound/tun[tun-in]: inbound connection to steamcdn-a.akamaihd.net:443",
            "+0300 2026-11-10 14:02:16 ERROR [998120454 30.2s] outbound/vless[proxy]: read tcp 192.168.1.20:51432->203.0.113.7:443: connection reset by peer",
            "+0300 2026-11-10 14:02:17 INFO [3014456627 0ms] inbound/tun[tun-in]: inbound packet connection to 1.1.1.1:53",
            "[cvpn] latency: 84 ms",
            "+0300 2026-11-10 14:02:19 INFO [1220993844 0ms] outbound/direct[direct]: outbound connection to gosuslugi.ru:443"
        ])
            shell.Append(line);

        var now = DateTimeOffset.Now;
        Models.ConnectionInfo Make(string host, int port, string outbound, string rule, string process, string net,
            long down, long up, int seconds) => new()
        {
            Id = host, Host = host, Port = port, Outbound = outbound, Rule = rule, Process = process,
            Network = net, Download = down, Upload = up, Started = now.AddSeconds(-seconds)
        };

        shell.ConnectionsPage.ShowDemo(
        [
            Make("rr4---sn-n8v7znsl.googlevideo.com", 443, "proxy", "final", "chrome.exe", "tcp", 48_200_000, 1_100_000, 312),
            Make("api.telegram.org", 443, "proxy", "domain_suffix=telegram.org", "Telegram.exe", "tcp", 6_400_000, 820_000, 1260),
            Make("steamcdn-a.akamaihd.net", 443, "direct", "domain_suffix=akamaihd.net", "steam.exe", "tcp", 21_000_000, 240_000, 95),
            Make("discord.com", 443, "byedpi", "domain_suffix=discord.com", "Discord.exe", "udp", 3_100_000, 1_900_000, 640),
            Make("gosuslugi.ru", 443, "direct", "geosite-ru", "msedge.exe", "tcp", 900_000, 120_000, 48),
            Make("github.com", 443, "proxy", "final", "git.exe", "tcp", 310_000, 64_000, 12)
        ]);
    }

}
#endif
