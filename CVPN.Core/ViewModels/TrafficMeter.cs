using CVPN.Core;
using CVPN.Localization;
using CVPN.Models;
using CVPN.Platform;

namespace CVPN.ViewModels;

/// <summary>
/// Живые показатели сессии для главной страницы: время подключения, текущая
/// скорость, график за минуту и итоги. Ничего не знает о ядре и туннеле:
/// подключение сообщает «начали», «остановились» и присылает замеры.
/// </summary>
public sealed class TrafficMeter : ObservableObject
{
    private const string ZeroRate = "0.0";

    private readonly IUiTimer _timer;
    private DateTime _startedAt;

    private string _uptime = FormatUptime(TimeSpan.Zero);
    private string _download = ZeroRate;
    private string _upload = ZeroRate;
    private string _downloadUnit = Loc.T("Unit_KBps");
    private string _uploadUnit = Loc.T("Unit_KBps");

    public TrafficMeter(IUiDispatcher ui)
    {
        _timer = ui.CreateTimer(TimeSpan.FromSeconds(1), Tick);
    }

    /// <summary>Итоги текущей сессии: сколько прошло трафика и за какое время.</summary>
    public SessionStats Session { get; } = new();

    /// <summary>Скорость за последнюю минуту - для графика на главной странице.</summary>
    public TrafficHistory Traffic { get; } = new();

    public string Uptime
    {
        get => _uptime;
        private set => Set(ref _uptime, value);
    }

    public string Download
    {
        get => _download;
        private set => Set(ref _download, value);
    }

    public string Upload
    {
        get => _upload;
        private set => Set(ref _upload, value);
    }

    public string DownloadUnit
    {
        get => _downloadUnit;
        private set => Set(ref _downloadUnit, value);
    }

    public string UploadUnit
    {
        get => _uploadUnit;
        private set => Set(ref _uploadUnit, value);
    }

    /// <summary>Туннель поднят: новая сессия, график с чистого листа, часы пошли.</summary>
    public void Start(string server)
    {
        Session.Begin(server);
        Traffic.Clear();
        _startedAt = DateTime.Now;
        _timer.Start();
    }

    /// <summary>Ядро упало: часы стоят, но последние цифры остаются на экране.</summary>
    public void Pause() => _timer.Stop();

    /// <summary>Отключились: всё в ноль.</summary>
    public void Reset()
    {
        _timer.Stop();
        Uptime = FormatUptime(TimeSpan.Zero);
        Download = Upload = ZeroRate;
        DownloadUnit = UploadUnit = Loc.T("Unit_KBps");
    }

    /// <summary>Замер скорости от ядра, байт в секунду. Вызывать в потоке UI.</summary>
    public void Push(long up, long down)
    {
        (Upload, UploadUnit) = ByteFormat.Rate(up);
        (Download, DownloadUnit) = ByteFormat.Rate(down);

        Session.Add(up, down);
        Traffic.Push(up, down);
    }

    /// <summary>
    /// Часы:минуты:секунды. Часы не обнуляются через сутки: формат «hh» у TimeSpan
    /// показывает только остаток от дней, и туннель, работающий 25 часов, показывал бы 01:00:00.
    /// </summary>
    internal static string FormatUptime(TimeSpan elapsed) =>
        $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    private void Tick()
    {
        Uptime = FormatUptime(DateTime.Now - _startedAt);
        Session.RaiseElapsed();
    }

#if DEBUG
    /// <summary>Отладочный снимок: показать подключённое состояние без ядра.</summary>
    public void ShowDemo(long up, long down)
    {
        Uptime = "01:24:37";
        (Upload, UploadUnit) = ByteFormat.Rate(up);
        (Download, DownloadUnit) = ByteFormat.Rate(down);
    }
#endif
}
