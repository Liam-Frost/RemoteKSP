using System;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteKSP.Client.Core;

/// <summary>
/// 配对客户端。建立在 <see cref="ServerApi"/> 上，超时、直连、错误分类与其他服务端请求一致：
/// 先 GET /info 确认对方是 RemoteKSP 并记下 TLS 指纹，之后的 /pair 和轮询都固定这张证书
/// </summary>
public sealed class PairingClient : IDisposable
{
    private readonly string _serverUrl;
    private readonly TimeSpan? _timeout;
    private ServerApi? _api;

    /// <summary>首次连接看到的服务端 TLS 证书指纹，用于计算验证码；配对成功后保存下来</summary>
    public string? LastServerTlsThumbprint { get; private set; }

    /// <summary>确认身份时服务端报告的信息</summary>
    public ServerInfo? ServerInfo { get; private set; }

    public PairingClient(string serverUrl, TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException(Strings.Pair_HttpsRequired, nameof(serverUrl));
        _serverUrl = serverUrl.TrimEnd('/');
        _timeout = timeout;
    }

    /// <summary>确认服务端身份并发起配对请求</summary>
    public async Task<PairingResponse> StartPairingAsync(string machineName, CancellationToken cancellationToken = default)
    {
        // 首次连接接受任何证书：配对前靠验证码防中间人
        using (var probe = new ServerApi(_serverUrl, timeout: _timeout))
        {
            ServerInfo = await probe.GetInfoAsync(cancellationToken);
            LastServerTlsThumbprint = probe.LastTlsThumbprint
                ?? throw new InvalidOperationException(Strings.Pair_NoTlsThumbprint);
        }

        _api?.Dispose();
        _api = new ServerApi(_serverUrl, pinnedTlsThumbprint: LastServerTlsThumbprint, timeout: _timeout);
        var clientNonce = Guid.NewGuid().ToString("N");
        var start = await _api.PostJsonAsync<PairingStartResponse>("/pair",
            new { MachineName = machineName, ClientNonce = clientNonce }, cancellationToken);
        if (string.IsNullOrEmpty(start.RequestId) || string.IsNullOrEmpty(start.ServerNonce))
            throw new NotRemoteKspException(Strings.Err_InvalidResponse);

        return new PairingResponse
        {
            RequestId = start.RequestId,
            ServerNonce = start.ServerNonce,
            ClientNonce = clientNonce
        };
    }

    /// <summary>轮询配对状态；仍在等待批准时返回 null</summary>
    public async Task<PairingResult?> CheckPairingStatusAsync(string requestId, CancellationToken cancellationToken = default)
    {
        var api = _api ?? throw new InvalidOperationException(nameof(StartPairingAsync));
        PairingStatusResponse status;
        try
        {
            status = await api.GetJsonAsync<PairingStatusResponse>($"/pair/{Uri.EscapeDataString(requestId)}", cancellationToken);
        }
        catch (ServerHttpException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // 服务端重启或请求已清理：请求不存在了
            throw new PairingExpiredException();
        }

        return status.Status switch
        {
            "approved" when !string.IsNullOrEmpty(status.ClientId) && !string.IsNullOrEmpty(status.Secret) =>
                new PairingResult { ClientId = status.ClientId, Secret = status.Secret },
            "rejected" => throw new PairingRejectedException(),
            "expired" or "consumed" => throw new PairingExpiredException(),
            // 已批准但这次没领到凭据（另一个并发轮询正在领取）：下一次轮询会得到 consumed 或凭据
            "pending" or "approved" => null,
            _ => throw new NotRemoteKspException(Strings.Err_InvalidResponse)
        };
    }

    public void Dispose() => _api?.Dispose();

    record PairingStartResponse(string RequestId, string ServerNonce, DateTime ExpiresAt);
    record PairingStatusResponse(string Status, string? ClientId, string? Secret);
}

public class PairingResponse
{
    public string RequestId { get; set; } = "";
    public string ServerNonce { get; set; } = "";
    public string ClientNonce { get; set; } = "";
}

public class PairingResult
{
    public string ClientId { get; set; } = "";
    public string Secret { get; set; } = "";
}
