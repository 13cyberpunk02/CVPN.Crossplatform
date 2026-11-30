using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CVPN.Models;
using CVPN.Models.Enums;

namespace CVPN.Services;

public static class ProfileStore
{
    /// <summary>Заполняется при загрузке, если часть секретов не расшифровалась.</summary>
    public static string LastLoadWarning { get; private set; } = "";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static StoredState Load()
    {
        try
        {
            if (!File.Exists(AppPaths.ProfilesFile)) return Seed();

            Core.Secret.ResetFailures();

            var json = File.ReadAllText(AppPaths.ProfilesFile);
            var state = JsonSerializer.Deserialize<StoredState>(json, Options) ?? Seed();
            state.Migrate();

            // Файл перенесли с другой машины или из другой учётной записи:
            // DPAPI привязан к пользователю, и секреты стали нечитаемыми
            if (Core.Secret.FailureCount > 0)
                LastLoadWarning = Localization.Loc.T("Store_DecryptFailed", Core.Secret.FailureCount);

            return state;
        }
        catch (Exception ex)
        {
            // Битый файл не должен мешать запуску: начинаем с набора по умолчанию.
            // Но и затирать его нельзя - первое же сохранение уничтожило бы все
            // профили. Откладываем копию и говорим о ней.
            LastLoadWarning = Localization.Loc.T("Store_LoadFailed", Backup(), ex.Message);
            return Seed();
        }
    }

    /// <summary>Переименовывает нечитаемый profiles.json рядом. Возвращает путь копии.</summary>
    private static string Backup()
    {
        try
        {
            var target = $"{AppPaths.ProfilesFile}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(AppPaths.ProfilesFile, target);
            return target;
        }
        catch (Exception)
        {
            return AppPaths.ProfilesFile;
        }
    }

    /// <summary>
    /// Сохраняет состояние. Возвращает предупреждение для пользователя или пустую строку.
    /// Пишет во временный файл и подменяет им старый: обрыв посреди записи
    /// (выключили питание, кончилось место) не оставит profiles.json обрезанным.
    /// </summary>
    public static string Save(StoredState state)
    {
        AppPaths.EnsureCreated();

        Core.Secret.ResetProtectFailures();
        var json = JsonSerializer.Serialize(state, Options);

        var temp = AppPaths.ProfilesFile + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, AppPaths.ProfilesFile, overwrite: true);

        return Core.Secret.ProtectFailureCount > 0
            ? Localization.Loc.T("Store_EncryptFailed", Core.Secret.ProtectFailureCount)
            : "";
    }

    /// <summary>Набор правил, с которого разумно начинать: реклама в блок, частные адреса напрямую.</summary>
    private static StoredState Seed()
    {
        var state = new StoredState
        {
            RoutingProfiles =
            [
                new RoutingProfile
                {
                    Name = Localization.Loc.T("Routing_DefaultSet"),
                    Rules =
                    [
                        new RouteRule
                            { Match = MatchKind.Geosite, Value = "category-ads-all", Action = RouteAction.Block },
                        new RouteRule { Match = MatchKind.Geoip, Value = "ru", Action = RouteAction.Direct }
                    ]
                }
            ]
        };

        state.Migrate();
        return state;
    }
}