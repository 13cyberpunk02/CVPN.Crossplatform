using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CVPN.Models;
using CVPN.Models.Enums;
using CVPN.Services;

namespace CVPN.Tests;

/// <summary>
/// profiles.json теперь пишет и читает код генератора, а не рефлексия (это нужно
/// для обрезки сборки). Файлы, сохранённые прежними версиями, должны читаться,
/// а новые - выглядеть точно так же, как раньше.
/// </summary>
// Secret и AppPaths статические - последовательно с остальными, кто их трогает
[Collection("SecretState")]
public class ProfilesFormatTests
{
    // Настройки, с которыми profiles.json писался до генератора
    private static readonly JsonSerializerOptions Legacy = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Всё, что бывает в файле: профили всех протоколов, правила всех видов, подписки, настройки.</summary>
    private static StoredState Rich()
    {
        var subscription = new Subscription { Url = "https://panel.example.net/sub/Токен", Updated = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.FromHours(3)) };
        subscription.Apply(new SubscriptionInfo("Пример VPN", 1_000, 2_000, 100_000, new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero)));

        var rules = new RoutingProfile { Name = "Россия напрямую", ProxyByDefault = true };
        foreach (var match in Enum.GetValues<MatchKind>())
            rules.Rules.Add(new RouteRule { Match = match, Value = $"значение-{match}", Action = (RouteAction)((int)match % 4), Enabled = (int)match % 2 == 0 });

        var reality = TestData.Reality("Франкфурт");
        reality.CountryCode = "DE";

        return new StoredState
        {
            Profiles = [reality, TestData.WebSocket(), TestData.Xhttp(), TestData.AnyTls(), TestData.Naive()],
            ActiveProfileName = "Франкфурт",
            RoutingProfiles = [rules, new RoutingProfile { Name = "Пустой" }],
            ActiveRoutingProfile = "Россия напрямую",
            Settings = new AppSettings
            {
                CorePath = @"C:\Program Files\CVPN\core\sing-box.exe",
                TunEnabled = false,
                MixedPort = 2081,
                Language = "ru",
                Theme = "light",
                KillSwitch = true,
                AutoReconnect = true,
                ByeDpiArgs = "--split 1 --disorder 3+s",
                Subscriptions = [subscription]
            }
        };
    }

    /// <summary>Секреты шифруются заново при каждой записи - сравниваем только формат метки.</summary>
    private static string Normalize(string json)
    {
        var node = JsonNode.Parse(json)!;
        Mask(node);
        return node.ToJsonString(Legacy);

        static void Mask(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj.ToList())
                    {
                        if (value is JsonValue v && v.TryGetValue<string>(out var s) && (s.StartsWith("dpapi:") || s.StartsWith("aes:")))
                            obj[key] = s[..s.IndexOf(':')] + ":<secret>";
                        else
                            Mask(value);
                    }

                    break;

                case JsonArray arr:
                    foreach (var item in arr) Mask(item);
                    break;
            }
        }
    }

    [Fact]
    public void New_file_looks_exactly_like_before()
    {
        var state = Rich();

        var before = JsonSerializer.Serialize(state, Legacy);
        var now = JsonSerializer.Serialize(state, ProfileStore.Options);

        Assert.Equal(Normalize(before), Normalize(now));
        // Кириллица - как есть, без \u0420: файл по-прежнему читается глазами
        Assert.Contains("Франкфурт", now);
    }

    [Fact]
    public void File_saved_by_an_older_version_is_read_completely()
    {
        var saved = JsonSerializer.Serialize(Rich(), Legacy);

        var loaded = JsonSerializer.Deserialize<StoredState>(saved, ProfileStore.Options)!;

        // Прочитано всё: после записи обратно получается то же самое
        Assert.Equal(Normalize(saved), Normalize(JsonSerializer.Serialize(loaded, Legacy)));
        Assert.Equal(5, loaded.Profiles.Count);
        Assert.Equal(TestData.Reality().Uuid, loaded.Profiles[0].Uuid);
        Assert.Equal("https://panel.example.net/sub/Токен", Assert.Single(loaded.Settings.Subscriptions).Url);
        Assert.Equal(Enum.GetValues<MatchKind>().Length, loaded.RoutingProfiles[0].Rules.Count);
    }
}
