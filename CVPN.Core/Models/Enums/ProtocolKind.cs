namespace CVPN.Models.Enums;

public enum ProtocolKind
{
    VlessReality,
    VlessWs,
    VlessXhttp,
    AnyTls,
    Naive,

    /// <summary>
    /// Узел Tailscale: выход в интернет через свой exit node и доступ к устройствам
    /// tailnet. В sing-box это эндпоинт, а не outbound. Значение в конце: числа
    /// остальных протоколов не меняются.
    /// </summary>
    Tailscale
}