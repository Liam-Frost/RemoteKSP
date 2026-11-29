using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace RemoteKSP.Client.Core;

/// <summary>
/// 把访问服务端时的异常归成 <see cref="ServerErrorKind"/>。所有显示服务端错误的界面都走这里，
/// 不再各自拿 ex.Message 或在消息文字里找状态码
/// </summary>
public static class ServerErrors
{
    /// <param name="serverUrl">出错时访问的服务端地址，用来在说明里指出是哪个 host:port</param>
    public static ServerError Describe(Exception ex, string? serverUrl = null)
    {
        var endpoint = Endpoint(serverUrl);
        var detail = Technical(ex);
        ServerError Error(ServerErrorKind kind, string title, string message) => new(kind, title, message, detail);
        string Format(string template) => string.Format(template, endpoint);

        switch (ex)
        {
            case TlsMismatchException:
                return Error(ServerErrorKind.TlsMismatch, Strings.Err_TlsMismatch, ex.Message);
            case NotRemoteKspException:
            case JsonException:
                return Error(ServerErrorKind.NotRemoteKsp, Strings.Err_NotRemoteKsp, Format(Strings.Err_NotRemoteKspMessage));
            case UnauthorizedException:
                return Error(ServerErrorKind.Unauthorized, Strings.Err_Unauthorized, ex.Message);
            case PairingRejectedException:
                return Error(ServerErrorKind.PairingRejected, Strings.Err_PairingRejected, ex.Message);
            case PairingExpiredException:
                return Error(ServerErrorKind.PairingExpired, Strings.Err_PairingExpired, ex.Message);
            case ServerHttpException http:
                return http.StatusCode switch
                {
                    HttpStatusCode.Forbidden => Error(ServerErrorKind.Forbidden, Strings.Err_Forbidden,
                        http.Detail ?? Strings.Api_Forbidden),
                    HttpStatusCode.NotFound => Error(ServerErrorKind.NotFound, Strings.Err_NotFound,
                        http.Detail ?? Strings.Api_NotFound),
                    HttpStatusCode.ServiceUnavailable => Error(ServerErrorKind.KeySourceNotReady,
                        Strings.Err_KeySourceNotReady, http.Detail ?? Strings.Err_KeySourceNotReadyMessage),
                    _ => Error(ServerErrorKind.ServerFailure, Strings.Err_ServerFailure,
                        http.Detail ?? string.Format(Strings.Err_ServerFailureMessage, (int)http.StatusCode))
                };
            case ArgumentException or UriFormatException:
                return Error(ServerErrorKind.InvalidAddress, Strings.Err_InvalidAddress, ex.Message);
            // HttpClient 超时抛 TaskCanceledException，InnerException 是 TimeoutException；用户取消则没有
            case OperationCanceledException { InnerException: TimeoutException }:
                return Error(ServerErrorKind.Timeout, Strings.Err_Timeout, Format(Strings.Err_TimeoutMessage));
            case OperationCanceledException:
                return Error(ServerErrorKind.Cancelled, Strings.Err_Cancelled, Strings.Err_CancelledMessage);
            case HttpRequestException request:
                return FromRequest(request, Error, Format);
            default:
                return Error(ServerErrorKind.Unexpected, Strings.Err_Unexpected, ex.Message);
        }
    }

    private static ServerError FromRequest(HttpRequestException ex,
        Func<ServerErrorKind, string, string, ServerError> error, Func<string, string> format)
    {
        var socket = FindInner<SocketException>(ex);
        if (ex.HttpRequestError == HttpRequestError.NameResolutionError || socket?.SocketErrorCode == SocketError.HostNotFound)
            return error(ServerErrorKind.HostNotFound, Strings.Err_HostNotFound, format(Strings.Err_HostNotFoundMessage));
        if (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
            return error(ServerErrorKind.TlsFailed, Strings.Err_TlsFailed, format(Strings.Err_TlsFailedMessage));
        if (ex.HttpRequestError is HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded
            or HttpRequestError.HttpProtocolError)
            return error(ServerErrorKind.NotRemoteKsp, Strings.Err_NotRemoteKsp, format(Strings.Err_NotRemoteKspMessage));
        return socket?.SocketErrorCode switch
        {
            SocketError.ConnectionRefused =>
                error(ServerErrorKind.ConnectionRefused, Strings.Err_ConnectionRefused, format(Strings.Err_ConnectionRefusedMessage)),
            SocketError.TimedOut =>
                error(ServerErrorKind.Timeout, Strings.Err_Timeout, format(Strings.Err_TimeoutMessage)),
            _ => error(ServerErrorKind.Unreachable, Strings.Err_Unreachable, format(Strings.Err_UnreachableMessage))
        };
    }

    private static T? FindInner<T>(Exception ex) where T : Exception
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
            if (e is T match)
                return match;
        return null;
    }

    private static string Endpoint(string? serverUrl) =>
        Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) ? uri.Authority : Strings.Err_TheServer;

    /// <summary>异常链，每层一行：类型和消息。给「技术详情」用</summary>
    private static string Technical(Exception ex)
    {
        var lines = new List<string>();
        for (Exception? e = ex; e != null && lines.Count < 6; e = e.InnerException)
            lines.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(Environment.NewLine, lines);
    }
}
