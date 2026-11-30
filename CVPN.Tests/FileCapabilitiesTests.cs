using CVPN.Services;

namespace CVPN.Tests;

/// <summary>
/// Разбор атрибута security.capability. Байты - то, что ядро Linux хранит после
/// setcap (видно через «getfattr -n security.capability -e hex файл»).
/// </summary>
public class FileCapabilitiesTests
{
    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void Setcap_as_suggested_by_the_app_grants_net_admin()
    {
        // setcap cap_net_admin,cap_net_raw,cap_net_bind_service+ep - формат v2, 20 байт
        var xattr = Hex("0100000200340000000000000000000000000000");

        Assert.True(FileCapabilities.Grants(xattr, FileCapabilities.NetAdmin));
    }

    [Fact]
    public void Namespaced_v3_attribute_is_understood()
    {
        // Файл с capabilities внутри user namespace (контейнеры): v3, 24 байта с rootid
        var xattr = Hex("010000030010000000000000000000000000000000000000");

        Assert.True(FileCapabilities.Grants(xattr, FileCapabilities.NetAdmin));
    }

    [Fact]
    public void Permitted_without_effective_is_not_enough()
    {
        // setcap cap_net_admin+p: право есть, но при запуске не включается
        var xattr = Hex("0000000200100000000000000000000000000000");

        Assert.False(FileCapabilities.Grants(xattr, FileCapabilities.NetAdmin));
    }

    [Fact]
    public void Other_capabilities_do_not_count()
    {
        // setcap cap_net_raw+ep - без cap_net_admin TUN не создать
        var xattr = Hex("0100000200200000000000000000000000000000");

        Assert.False(FileCapabilities.Grants(xattr, FileCapabilities.NetAdmin));
    }

    [Theory]
    [InlineData("")]
    [InlineData("01000002")]
    // Объявлена v2, а байт меньше 20
    [InlineData("010000020010000000000000")]
    // Неизвестная версия формата
    [InlineData("0100000900100000000000000000000000000000")]
    public void Broken_or_unknown_attribute_grants_nothing(string hex) =>
        Assert.False(FileCapabilities.Grants(Hex(hex), FileCapabilities.NetAdmin));
}
