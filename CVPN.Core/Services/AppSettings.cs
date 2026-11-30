using CVPN.Core;

namespace CVPN.Services;

public sealed class AppSettings : ObservableObject
{
    private string _logLevel = "info";
    
    /// <summary>Полный путь к sing-box.exe.</summary>
    public string CorePath
    {
        get;
        set => Set(ref field, value);
    } = AppPaths.DefaultCorePath;

    /// <summary>
    /// Сохранённый путь к ядру мог устареть, а встроенное ядро на месте: AppImage
    /// монтируется в новый каталог при каждом запуске, распакованный архив переносят,
    /// Android после переустановки кладёт библиотеки в другую папку. Тогда берём
    /// встроенное. Возвращает прежний путь, если его пришлось заменить.
    /// </summary>
    public string? RepairCorePath()
    {
        var bundled = AppPaths.DefaultCorePath;
        if (File.Exists(CorePath) || CorePath == bundled || !File.Exists(bundled)) return null;

        var previous = CorePath;
        CorePath = bundled;
        return previous;
    }

    /// <summary>TUN перехватывает весь системный трафик, но требует прав администратора.</summary>
    public bool TunEnabled
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>HTTP+SOCKS на одном порту - для приложений, которые настраивают прокси сами.</summary>
    public int MixedPort
    {
        get;
        set => Set(ref field, value);
    } = 2080;

    public string RemoteDns
    {
        get;
        set => Set(ref field, value);
    } = "https://1.1.1.1/dns-query";

    public string LocalDns
    {
        get;
        set => Set(ref field, value);
    } = "8.8.8.8";

    /// <summary>Что делать с трафиком вне правил: true - через прокси, false - напрямую.</summary>
    public bool ProxyByDefault
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>Порт Clash API - через него читаются счётчики трафика и задержки.</summary>
    public int ClashApiPort
    {
        get;
        set => Set(ref field, value);
    } = 9191;

    public string LogLevel { get => _logLevel; set => Set(ref _logLevel, value); }

    /// <summary>
    /// Уровень debug заставляет ядро писать, какое правило сработало для каждого
    /// соединения. Единственный способ понять, почему сайт пошёл не туда,
    /// но лог становится очень многословным.
    /// </summary>
    public bool VerboseLog
    {
        get => _logLevel == "debug";
        set
        {
            LogLevel = value ? "debug" : "info";
            Raise();
        }
    }

    /// <summary>Крестик прячет окно в трей вместо выхода. Выйти можно из меню значка.</summary>
    public bool CloseToTray
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>Подсказку «как это работает» на странице маршрутов уже прочитали и закрыли.</summary>
    public bool RoutingHelpHidden
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>Запись в разделе автозапуска Windows. Окно открывается сразу в трее.</summary>
    public bool AutoStart
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>Подключаться к последнему профилю сразу после запуска.</summary>
    public bool AutoConnect
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// Следить за подключением: сервер перестал отвечать - перейти на другой,
    /// ядро упало - перезапустить. По умолчанию включено.
    /// </summary>
    public bool AutoReconnect
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// Подписки провайдеров. Их может быть несколько - основная и запасная.
    /// Ссылки шифруются внутри Subscription.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<Models.Subscription> Subscriptions { get; set; } = [];

    /// <summary>
    /// Старый формат: подписка была одна. Читается ради совместимости и при
    /// загрузке переносится в Subscriptions (см. StoredState.Migrate).
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(Core.ProtectedStringConverter))]
    public string SubscriptionUrl
    {
        get;
        set => Set(ref field, value);
    } = string.Empty;

    /// <summary>Ядро само держит соединение на быстрейшем сервере и перепроверяет раз в три минуты.</summary>
    public bool AutoSelectFastest
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// Поднимать туннель через службу, если она установлена. Так TUN работает
    /// без запроса прав администратора при каждом запуске.
    /// </summary>
    public bool UseService
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// Код языка интерфейса: «en», «ru» или пустая строка - язык системы.
    /// Применяется при запуске.
    /// </summary>
    /// <summary>Тема интерфейса: «dark», «light» или пустая строка - как в системе.</summary>
    public string Theme
    {
        get;
        set
        {
            // null приходит от выпадающего списка, пока он не нашёл пункт: это не выбор.
            // «Как в системе» - пустая строка, её выбрать по-прежнему можно
            if (value is not null) Set(ref field, value);
        }
    } = string.Empty;

    public string Language
    {
        get;
        set
        {
            // То же: раньше null превращался в «» - язык системы, и при каждом открытии
            // настроек приложение предлагало перезапуститься ради смены языка
            if (value is not null) Set(ref field, value);
        }
    } = string.Empty;

    /// <summary>Проверять новую версию на GitHub при запуске.</summary>
    public bool CheckUpdates
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>Обновлять подписку не чаще раза в сутки при запуске.</summary>
    public bool AutoUpdateSubscription
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// Когда подписка обновлялась в последний раз. Хранится, чтобы не дёргать
    /// сервер при каждом запуске приложения.
    /// </summary>
    public DateTimeOffset? SubscriptionUpdated
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// Запрещать трафик мимо туннеля. Защищает от утечки при обрыве, но при
    /// сбое приложения может оставить систему без интернета - снимается
    /// автоматически при следующем запуске.
    /// </summary>
    public bool KillSwitch
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// strict_route у TUN. Защищает от утечек мимо туннеля, но на Windows ставит
    /// фильтры на уровне системы, и под ними могут перестать открываться
    /// локальные сервисы. Выключатель - для диагностики и обхода.
    /// </summary>
    public bool StrictRoute
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// Дать TUN-адаптеру IPv6-адрес. Без него строгая маршрутизация считает IPv6
    /// неподдерживаемым и глушит его целиком, вместе с ::1 - а на ::1 по умолчанию
    /// слушают dev-серверы Node (Angular, Vite и т. п.). Сам IPv6-интернет при этом
    /// отклоняется правилом маршрута, так что трафик идёт по IPv4, как и раньше.
    /// </summary>
    public bool TunIpv6
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// Запускать ByeDPI вместе с туннелем. Правила «Через ByeDPI» без этого
    /// работают как обычный прокси - страница не должна ломать маршруты.
    /// </summary>
    public bool ByeDpiEnabled
    {
        get;
        set => Set(ref field, value);
    }

    /// <summary>
    /// Путь к ciadpi. На Windows его можно сменить на свою сборку; на Linux и
    /// Android ciadpi всегда тот, что вшит в приложение (byedpi/ciadpi и
    /// libciadpi.so) - сохранённое значение там не используется.
    /// </summary>
    public string ByeDpiPath
    {
        // Пустое поле - значит «тот, что поставлен с приложением». Так путь
        // подставляется независимо от того, что лежит в старом profiles.json
        get => !CanChooseByeDpi || string.IsNullOrWhiteSpace(field) ? AppPaths.DetectByeDpiPath() : field;
        set => Set(ref field, value);
    } = AppPaths.DetectByeDpiPath();

    /// <summary>Свой ciadpi выбирают только на Windows - на остальных ОС он вшит.</summary>
    public static bool CanChooseByeDpi => OperatingSystem.IsWindows();

    /// <summary>
    /// Аргументы ciadpi как их ввёл человек. Адрес и порт приложение
    /// подставляет само, см. <see cref="ByeDpiArguments"/>.
    /// </summary>
    public string ByeDpiArgs
    {
        get;
        set => Set(ref field, value);
    } = "-m1 -d3+s -s5+s -d9+s -r-6+se -r16+s -Qr -o1 -q1 -u2";

    /// <summary>Локальный SOCKS-порт ciadpi.</summary>
    public int ByeDpiPort
    {
        get;
        set => Set(ref field, value);
    } = 1081;

    /// <summary>
    /// В режиме TUN привязывать исходящие соединения ciadpi к адресу физического
    /// адаптера, чтобы они шли мимо туннеля и приёмы обхода DPI работали как у
    /// самостоятельного ByeDPI.
    /// </summary>
    public bool ByeDpiBypassTun
    {
        get;
        set => Set(ref field, value);
    } = true;

    /// <summary>
    /// Для сайтов ByeDPI отбрасывать QUIC (UDP 443): браузер тогда переходит на
    /// TCP, где приёмы ByeDPI работают. Через UDP они почти бесполезны.
    /// </summary>
    public bool ByeDpiBlockQuic
    {
        get;
        set => Set(ref field, value);
    } = true;
}