using CVPN.Services;

namespace CVPN.Tests;

/// <summary>
/// Сохранённый путь к ядру устаревает: AppImage монтируется в новый каталог при
/// каждом запуске, архив переносят, Android после переустановки меняет папку
/// библиотек. Раньше это заканчивалось «файл ядра не найден» при каждом подключении.
/// </summary>
// AppPaths - статический: последовательно с остальными, кто его меняет
[Collection("SecretState")]
public class CorePathRepairTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvpn-core-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _previousBinaries = AppPaths.BinariesDir;

    public CorePathRepairTests()
    {
        Directory.CreateDirectory(_dir);
        AppPaths.Configure(binariesDir: _dir);
    }

    public void Dispose()
    {
        AppPaths.Configure(binariesDir: _previousBinaries);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // временный каталог
        }
    }

    private static void PlaceBundledCore()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.DefaultCorePath)!);
        File.WriteAllBytes(AppPaths.DefaultCorePath, []);
    }

    [Fact]
    public void Vanished_path_falls_back_to_the_bundled_core()
    {
        PlaceBundledCore();
        var stale = "/tmp/.mount_CVPNa1b2c3/core/sing-box";
        var settings = new AppSettings { CorePath = stale };

        Assert.Equal(stale, settings.RepairCorePath());
        Assert.Equal(AppPaths.DefaultCorePath, settings.CorePath);
    }

    [Fact]
    public void Existing_custom_core_is_kept()
    {
        PlaceBundledCore();
        var custom = Path.Combine(_dir, "my-sing-box");
        File.WriteAllBytes(custom, []);
        var settings = new AppSettings { CorePath = custom };

        Assert.Null(settings.RepairCorePath());
        Assert.Equal(custom, settings.CorePath);
    }

    [Fact]
    public void Without_a_bundled_core_the_saved_path_stays_for_the_error_message()
    {
        // Подменять нечем: пусть пользователь увидит, какой путь не нашёлся
        var missing = Path.Combine(_dir, "gone", "sing-box");
        var settings = new AppSettings { CorePath = missing };

        Assert.Null(settings.RepairCorePath());
        Assert.Equal(missing, settings.CorePath);
    }
}
