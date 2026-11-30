using System.Buffers.Binary;

namespace CVPN.Services;

/// <summary>
/// Разбор capabilities файла в Linux: то, что выдаёт «setcap» и показывает «getcap».
/// Ядро хранит их в расширенном атрибуте security.capability (struct vfs_cap_data):
///
///   le32 magic_etc            - версия формата и флаг «effective»
///   le32 permitted, inheritable - биты 0..31
///   le32 permitted, inheritable - биты 32..63 (с версии 2)
///   le32 rootid               - только версия 3 (файл из user namespace)
///
/// Атрибут читаем сами, а не через утилиту getcap: на Debian она лежит в /usr/sbin,
/// которого нет в PATH обычного пользователя, и проверка считала, что прав нет,
/// хотя setcap их уже выдал.
/// </summary>
public static class FileCapabilities
{
    /// <summary>Имя расширенного атрибута с capabilities.</summary>
    public const string XattrName = "security.capability";

    /// <summary>Номер CAP_NET_ADMIN - права на настройку сети и создание TUN.</summary>
    public const int NetAdmin = 12;

    private const uint RevisionMask = 0xFF000000;
    private const uint EffectiveFlag = 0x000001;
    private const uint Revision1 = 0x01000000;
    private const uint Revision2 = 0x02000000;
    private const uint Revision3 = 0x03000000;

    /// <summary>
    /// Даёт ли файл при запуске эту capability: она есть в permitted и стоит флаг
    /// effective («+ep» в setcap). Без effective процесс получил бы право, но не
    /// пользовался бы им - sing-box его не включает сам.
    /// </summary>
    public static bool Grants(ReadOnlySpan<byte> xattr, int capability)
    {
        if (xattr.Length < 12) return false;

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(xattr);
        var expected = (magic & RevisionMask) switch
        {
            Revision1 => 12,
            Revision2 => 20,
            Revision3 => 24,
            _ => -1
        };
        if (expected < 0 || xattr.Length < expected) return false;
        if ((magic & EffectiveFlag) == 0) return false;

        if (capability is < 0 or > 63) return false;
        if (capability >= 32 && expected == 12) return false;

        var offset = capability < 32 ? 4 : 12;
        var permitted = BinaryPrimitives.ReadUInt32LittleEndian(xattr[offset..]);
        return (permitted & (1u << (capability % 32))) != 0;
    }
}
