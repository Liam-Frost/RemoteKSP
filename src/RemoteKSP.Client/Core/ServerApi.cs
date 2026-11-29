using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteKSP.Shared;

namespace RemoteKSP.Client.Core;

/// <summary>GET /info 响应</summary>
public record ServerInfo(string? Service, string? Version, string[]? Features, string? Thumbprint, string? Mode)
{
    public bool SupportsMultiCert => Features?.Contains(Protocol.FeatureMultiCert) == true;
    public bool IsTestMode => Mode == "test";
}

/// <summary>
/// 访问单个服务端的 HTTP 客户端。有凭据时请求自动带 HMAC 认证头；
/// 配对时记录过 TLS 指纹的服务端会校验指纹，防止被替换。
/// </summary>
public sealed class ServerApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _serverUrl;
    private readonly string? _clientId;
    private readonly string? _secret;
    private readonly string? _pinnedTlsThumbprint;
    private bool _tlsMismatch;

    /// <summary>最近一次连接看到的服务端 TLS 证书指纹</summary>
    public string? LastTlsThumbprint { get; private set; }

    public bool HasCredentials => _clientId != null && _secret != null;

    /// <summary>请求超时的默认值；配对等交互操作也用它，用户不会对着「正在连接」等很久</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public ServerApi(string serverUrl, string? clientId = null, string? secret = null, string? pinnedTlsThumbprint = null,
        TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException(Strings.Api_HttpsRequired, nameof(serverUrl));
        if (clientId != null && secret != null && string.IsNullOrWhiteSpace(pinnedTlsThumbprint))
            throw new InvalidOperationException(Strings.Api_NoTlsThumbprint);
        _serverUrl = serverUrl.TrimEnd('/');
        _clientId = clientId;
        _secret = secret;
        _pinnedTlsThumbprint = string.IsNullOrEmpty(pinnedTlsThumbprint) ? null : Protocol.NormalizeThumbprint(pinnedTlsThumbprint);

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            // 和 native KSP（WINHTTP_ACCESS_TYPE_NO_PROXY）一致直连：界面里能连通的路径就是签名走的路径，
            // 不会因为系统或 HTTPS_PROXY 代理而出现「界面正常、签名失败」或反过来
            UseProxy = false,
            // 服务端用自签名 TLS 证书：配对前靠验证码防中间人，配对后按记录的指纹校验
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert == null)
                    return false;
                LastTlsThumbprint = Protocol.NormalizeThumbprint(cert.GetCertHashString());
                _tlsMismatch = _pinnedTlsThumbprint != null && LastTlsThumbprint != _pinnedTlsThumbprint;
                return !_tlsMismatch;
            }
        };
        _http = new HttpClient(handler) { Timeout = timeout ?? DefaultTimeout };
        // 服务端按这个语言返回错误说明
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd(RemoteKSP.Shared.Localization.UiLanguage.Current);
    }

    public static ServerApi For(ServerEntry server) =>
        new(server.ServerUrl, server.ClientId, server.Secret, server.TlsThumbprint);

    /// <summary>
    /// GET /info（无需认证），同时确认对方确实是 RemoteKSP 服务端：端口被别的程序占用或地址填错时，
    /// 抛 <see cref="NotRemoteKspException"/> 并说明对方是什么，而不是 JSON 解析错误或 HTTP 405
    /// </summary>
    public Task<ServerInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Run(async () =>
    {
        using var response = await _http.GetAsync($"{_serverUrl}/info", cancellationToken);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        ServerInfo? info = null;
        if (response.IsSuccessStatusCode && mediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try { info = await response.Content.ReadFromJsonAsync<ServerInfo>(cancellationToken); }
            catch (JsonException) { }
        }
        if (info?.Service != Protocol.ServiceName)
            throw new NotRemoteKspException(Describe(response));
        return info;
    });

    /// <summary>POST JSON 并读取 JSON 响应（配对用，不带认证头）</summary>
    public Task<T> PostJsonAsync<T>(string path, object body, CancellationToken cancellationToken = default) => Run(async () =>
    {
        using var response = await _http.PostAsJsonAsync(_serverUrl + path, body, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    });

    /// <summary>GET 并读取 JSON 响应（配对状态轮询用，不带认证头）</summary>
    public Task<T> GetJsonAsync<T>(string path, CancellationToken cancellationToken = default) => Run(async () =>
    {
        using var response = await _http.GetAsync(_serverUrl + path, cancellationToken);
        return await ReadJsonAsync<T>(response, cancellationToken);
    });

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
                ?? throw new NotRemoteKspException(Describe(response));
        }
        catch (JsonException)
        {
            throw new NotRemoteKspException(Describe(response));
        }
    }

    /// <summary>对方响应的特征，用于「不是 RemoteKSP」的说明：状态码、内容类型、Server 头</summary>
    private static string Describe(HttpResponseMessage response)
    {
        var parts = new List<string> { $"HTTP {(int)response.StatusCode}" };
        if (response.Content.Headers.ContentType?.MediaType is { } type)
            parts.Add(type);
        if (response.Headers.Server.ToString() is { Length: > 0 } server)
            parts.Add(server);
        return string.Join(", ", parts);
    }

    /// <summary>GET /certs：服务端允许本客户端使用的证书（需要服务端支持 multi-cert）</summary>
    public Task<List<RemoteCertificateInfo>> GetCertificatesAsync() => Run(async () =>
    {
        using var response = await SendAsync(HttpMethod.Get, "/certs");
        await EnsureSuccessAsync(response);
        var list = await response.Content.ReadFromJsonAsync<RemoteCertificateList>();
        return list?.Certificates ?? new List<RemoteCertificateInfo>();
    });

    /// <summary>下载证书公钥（DER）。有凭据时带认证头，服务端据此检查权限</summary>
    public Task<byte[]> DownloadCertificateAsync(string thumbprint) => Run(async () =>
    {
        using var response = await SendAsync(HttpMethod.Get, $"/cert/{Protocol.NormalizeThumbprint(thumbprint)}");
        await EnsureSuccessAsync(response);
        return await response.Content.ReadAsByteArrayAsync();
    });

    /// <summary>发送请求；有凭据时按协议签名</summary>
    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string body = "", string hashAlg = "SHA256") =>
        Run(() =>
        {
            var request = new HttpRequestMessage(method, _serverUrl + path);
            if (method != HttpMethod.Get || body.Length > 0)
                request.Content = new StringContent(body, Encoding.UTF8, "text/plain");

            if (HasCredentials)
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                var canonical = Protocol.Canonical(method.Method, path, timestamp, hashAlg, _clientId!, body, nonce);
                request.Headers.Add(Protocol.HeaderClientId, _clientId);
                request.Headers.Add(Protocol.HeaderTimestamp, timestamp);
                request.Headers.Add(Protocol.HeaderNonce, nonce);
                request.Headers.Add(Protocol.HeaderHashAlgorithm, hashAlg);
                request.Headers.Add("Authorization", Protocol.AuthScheme + Protocol.ComputeSignature(_secret!, canonical));
            }
            return _http.SendAsync(request);
        });

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedException(Strings.Api_Unauthorized);
        // 只取服务端 Problem Details 里的说明；不把响应正文拼进消息（对方可能返回整页 HTML）
        throw new ServerHttpException(response.StatusCode, await ReadProblemDetailAsync(response));
    }

    /// <summary>RemoteKSP 服务端错误响应（Problem Details）里的 detail；不是 JSON 时返回 null</summary>
    public static async Task<string?> ReadProblemDetailAsync(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) != true)
            return null;
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            return problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (HttpRequestException ex) when (_tlsMismatch)
        {
            throw new TlsMismatchException(string.Format(Strings.Api_TlsMismatch, LastTlsThumbprint), ex);
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>服务端 TLS 证书与配对时记录的指纹不一致</summary>
public class TlsMismatchException(string message, Exception inner) : InvalidOperationException(message, inner);

/// <summary>服务端返回 401 Unauthorized，凭据已被撤销</summary>
public class UnauthorizedException : InvalidOperationException
{
    public UnauthorizedException(string message) : base(message) { }
}
