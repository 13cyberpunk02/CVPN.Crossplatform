using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CVPN.Localization;
using CVPN.Platform;
using CVPN.Services;

namespace CVPN.Desktop.Platform.Linux;

/// <summary>Короткий запуск утилиты с ожиданием вывода.</summary>
internal static class Tool
{
    public static (int Code, string Output) Run(string file, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) info.ArgumentList.Add(a);

            using var process = Process.Start(info);
            if (process is null) return (-1, "");

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                return (-1, output);
            }

            return (process.ExitCode, output.Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public static bool Exists(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(':', StringSplitOptions.RemoveEmptyEntries)
        .Any(dir => File.Exists(Path.Combine(dir, name)));
}

/// <summary>
/// Права на TUN под Linux. Нужен root или capability CAP_NET_ADMIN у самого
/// sing-box - второе удобнее: выдаётся один раз через setcap, и приложение
/// дальше работает от обычного пользователя. Если прав нет, приложение выдаёт
/// их само через pkexec - polkit покажет системное окно пароля.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxTunPrivileges(Func<string> corePath) : ITunPrivileges
{
    /// <summary>То же, что пользователю раньше предлагалось выполнить руками.</summary>
    private const string Capabilities = "cap_net_admin,cap_net_raw,cap_net_bind_service+ep";

    // Флаги монтирования из statvfs
    private const ulong MountReadOnly = 1;
    private const ulong MountNoSuid = 2;

    // Смещение f_flag в struct statvfs на 64-битном Linux (glibc и musl):
    // восемь 64-битных счётчиков и f_fsid перед ним
    private const int StatvfsFlagOffset = 72;

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern nint getxattr(string path, string name, byte[] value, nint size);

    [DllImport("libc", SetLastError = true)]
    private static extern int statvfs(string path, byte[] buffer);

    public async Task<(PrivilegeOutcome Outcome, string Message)> EnsureAsync()
    {
        if (geteuid() == 0) return (PrivilegeOutcome.Ready, "");

        var path = corePath();
        if (HasNetAdmin(path)) return (PrivilegeOutcome.Ready, "");

        // AppImage монтируется только для чтения и с nosuid, архив могли распаковать
        // на раздел с nosuid: setcap там либо не запишется, либо не подействует.
        // Просить пароль бессмысленно - сразу говорим, что делать
        if (MountIgnoresCapabilities(path)) return (PrivilegeOutcome.Failed, Loc.T("Linux_TunCapsImpossible", path));

        var setcap = FindSetcap();
        if (setcap is null)
            return (PrivilegeOutcome.Failed, $"{Loc.T("Linux_NoSetcap")} {Loc.T("Linux_TunNeedsCap", path)}");

        var (cancelled, error) = await Root.ExecAsync(setcap, [Capabilities, path]);
        if (cancelled) return (PrivilegeOutcome.Cancelled, Loc.T("Linux_AuthCancelled"));
        if (error.Length > 0) return (PrivilegeOutcome.Failed, $"{error.TrimEnd('.')}. {Loc.T("Linux_TunNeedsCap", path)}");

        // setcap отработал, а прав нет - например, файловая система не хранит xattr
        return HasNetAdmin(path)
            ? (PrivilegeOutcome.Ready, "")
            : (PrivilegeOutcome.Failed, Loc.T("Linux_TunNeedsCap", path));
    }

    /// <summary>setcap лежит в sbin, которого в PATH пользователя может не быть.</summary>
    private static string? FindSetcap() =>
        new[] { "/usr/sbin/setcap", "/sbin/setcap", "/usr/bin/setcap" }.FirstOrDefault(File.Exists);

    /// <summary>
    /// Раздел только для чтения (setcap не запишет) или с nosuid (ядро Linux
    /// игнорирует capabilities файлов при запуске с такого раздела).
    /// </summary>
    private static bool MountIgnoresCapabilities(string path)
    {
        if (!Environment.Is64BitProcess) return false;

        var buffer = new byte[512];
        // Не удалось узнать - пусть попробует setcap, ошибка будет видна
        if (statvfs(path, buffer) != 0) return false;

        var flags = BitConverter.ToUInt64(buffer, StatvfsFlagOffset);
        return (flags & (MountReadOnly | MountNoSuid)) != 0;
    }

    /// <summary>
    /// Capability читается прямо из атрибута файла, без утилиты getcap: на Debian
    /// она в /usr/sbin, которого нет в PATH пользователя, и запуск по имени не находил
    /// её - права, выданные через setcap, приложение не видело.
    /// </summary>
    private static bool HasNetAdmin(string path)
    {
        var buffer = new byte[64];
        var length = getxattr(path, FileCapabilities.XattrName, buffer, buffer.Length);

        // -1: атрибута нет (capabilities не выдавали) или файла нет
        return length > 0 && FileCapabilities.Grants(buffer.AsSpan(0, (int)length), FileCapabilities.NetAdmin);
    }
}

/// <summary>Автозапуск по стандарту freedesktop: ярлык в ~/.config/autostart.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxAutoStart : IAutoStart
{
    private static string EntryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "cvpn.desktop");

    public bool IsSupported => true;

    public void Apply(bool enabled)
    {
        if (!enabled)
        {
            if (File.Exists(EntryPath)) File.Delete(EntryPath);
            return;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(EntryPath)!);
        File.WriteAllText(EntryPath,
            $"""
             [Desktop Entry]
             Type=Application
             Name=CVPN
             Exec="{exe}" --minimized
             X-GNOME-Autostart-enabled=true
             """);
    }

    public void Sync(bool enabled)
    {
        if (enabled || File.Exists(EntryPath)) Apply(enabled);
    }
}

/// <summary>
/// Системный прокси через gsettings (GNOME и производные: Cinnamon, Budgie, Unity).
/// Браузеры и большинство программ GTK читают именно его.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class GnomeSystemProxy : ISystemProxy
{
    private const string Schema = "org.gnome.system.proxy";
    private string? _previousMode;

    public bool IsSupported { get; } = Tool.Exists("gsettings");

    public void Enable(int port)
    {
        if (_previousMode is null)
        {
            var (code, mode) = Tool.Run("gsettings", "get", Schema, "mode");
            _previousMode = code == 0 ? mode.Trim('\'') : "none";
        }

        foreach (var kind in new[] { "http", "https", "socks" })
        {
            Tool.Run("gsettings", "set", $"{Schema}.{kind}", "host", "127.0.0.1");
            Tool.Run("gsettings", "set", $"{Schema}.{kind}", "port", port.ToString());
        }

        Tool.Run("gsettings", "set", Schema, "ignore-hosts",
            "['localhost', '127.0.0.0/8', '::1', '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '*.local', '*.lan']");
        Tool.Run("gsettings", "set", Schema, "mode", "manual");
    }

    public void Restore()
    {
        if (_previousMode is null) return;

        Tool.Run("gsettings", "set", Schema, "mode", _previousMode);
        _previousMode = null;
    }
}
