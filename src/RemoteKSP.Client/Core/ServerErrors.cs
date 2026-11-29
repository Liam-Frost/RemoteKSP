using System;
using System.Net;

namespace RemoteKSP.Client.Core;

/// <summary>访问服务端失败的类别。界面按类别给出标题和处理建议，不直接显示异常文字</summary>
public enum ServerErrorKind
{
    InvalidAddress,     // 地址或端口不合法
    HostNotFound,       // 主机名解析不出来
    ConnectionRefused,  // 端口上没有服务
    Unreachable,        // 网络不通
    Timeout,            // 没有响应
    TlsFailed,          // HTTPS 握手失败（不是 HTTPS 服务、被代理或安全软件拦截）
    TlsMismatch,        // TLS 证书与配对时记录的不一致
    NotRemoteKsp,       // 端口上有服务，但不是 RemoteKSP
    Unauthorized,       // 401
    Forbidden,          // 403
    NotFound,           // 404
    KeySourceNotReady,  // 503
    ServerFailure,      // 其他 HTTP 错误
    PairingRejected,
    PairingExpired,
    Cancelled,
    Unexpected
}

/// <summary>
/// 一次失败的用户可读描述：Title 是一句话结论，Message 说明原因和怎么处理，
/// Detail 是给排查用的技术信息（异常链、HTTP 状态、响应头），默认折叠显示
/// </summary>
public sealed record ServerError(ServerErrorKind Kind, string Title, string Message, string? Detail)
{
    /// <summary>一行显示用：「标题：说明」</summary>
    public string Summary => string.Format(Strings.Err_Summary, Title, Message);
}

/// <summary>端口上有服务应答，但不是 RemoteKSP 服务端（例如 nginx 网页）</summary>
public class NotRemoteKspException(string respondedWith)
    : InvalidOperationException(string.Format(Strings.Err_NotRemoteKspDetail, respondedWith))
{
    /// <summary>对方的特征，例如「HTTP 200, text/html, nginx/1.31.8」</summary>
    public string RespondedWith { get; } = respondedWith;
}

/// <summary>RemoteKSP 服务端返回了 HTTP 错误；Detail 是服务端给出的说明（Problem Details 的 detail）</summary>
public class ServerHttpException(HttpStatusCode statusCode, string? detail)
    : InvalidOperationException(detail is { Length: > 0 } ? $"HTTP {(int)statusCode}: {detail}" : $"HTTP {(int)statusCode}")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? Detail { get; } = detail;
}

/// <summary>服务端管理员拒绝了配对请求</summary>
public class PairingRejectedException() : InvalidOperationException(Strings.Pair_Rejected);

/// <summary>配对请求已过期或凭据已被领取</summary>
public class PairingExpiredException() : InvalidOperationException(Strings.Pair_Expired);
