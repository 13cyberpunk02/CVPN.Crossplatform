using System.Text.Json;
using System.Text.Json.Serialization;
using CVPN.Shared;

namespace CVPN.Tests;

/// <summary>
/// Сообщения службы теперь сериализует генератор, а не рефлексия. Формат обязан
/// остаться прежним: обновлённое приложение говорит с уже установленной службой
/// старой версии и наоборот.
/// </summary>
public class IpcWireFormatTests
{
    // Настройки, с которыми сообщения сериализовались до генератора
    private static readonly JsonSerializerOptions Legacy = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static IpcRequest Request() => new()
    {
        Command = IpcCommand.Start,
        Config = "{\"log\":{}}",
        RuleSets = [new RuleSetFile { Name = "geosite-ru.srs", Content = "AAEC" }]
    };

    private static IpcResponse Response() => new()
    {
        Ok = true,
        Running = true,
        Message = "запущено",
        Log = ["line 1", "line 2"]
    };

    [Fact]
    public void Request_bytes_match_the_previous_format() =>
        Assert.Equal(
            JsonSerializer.Serialize(Request(), Legacy),
            JsonSerializer.Serialize(Request(), IpcContract.Json.IpcRequest));

    [Fact]
    public void Response_bytes_match_the_previous_format() =>
        Assert.Equal(
            JsonSerializer.Serialize(Response(), Legacy),
            JsonSerializer.Serialize(Response(), IpcContract.Json.IpcResponse));

    [Fact]
    public void Messages_from_an_older_version_are_read()
    {
        var request = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(Request(), Legacy), IpcContract.Json.IpcRequest)!;
        Assert.Equal(IpcCommand.Start, request.Command);
        Assert.Equal("geosite-ru.srs", Assert.Single(request.RuleSets).Name);

        var response = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(Response(), Legacy), IpcContract.Json.IpcResponse)!;
        Assert.True(response.Running);
        Assert.Equal(["line 1", "line 2"], response.Log);
    }
}
