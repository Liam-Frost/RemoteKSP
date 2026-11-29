using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteKSP.Client.Core;
using RemoteKSP.Client.ViewModels;
using RemoteKSP.Server.Core;
using RemoteKSP.Server.Host;
using RemoteKSP.Server.Services;
using Wpf.Ui.Controls;

/// <summary>
/// 配对和访问服务端失败时，每种情况都要归到对应的错误类别，配对对话框停在结束状态并显示原因：
/// 端口上是别的网页服务、连上但不响应、端口没开、明文 HTTP、管理员拒绝、用户取消
/// </summary>
static class PairingErrorTests
{
    public static async Task RunAsync(Action<bool, string> check, X509Certificate2 certificate)
    {
        // 真实的 RemoteKSP 配对接口，数据放在临时目录
        var dataDir = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            var pairing = new PairingManager();
            await using var remoteKsp = await StartAsync(certificate, null, app => app.MapSigningEndpoints(
                new ClientStore(dataDir), pairing, new KeySourceManager(new CertificateRegistry(dataDir)), new ActivityLogService()));
            await RunAsync(check, certificate, Address(remoteKsp), pairing);
        }
        finally
        {
            Directory.Delete(dataDir, true);
        }
    }

    private static async Task RunAsync(Action<bool, string> check, X509Certificate2 certificate,
        string remoteKspAddress, PairingManager pairing)
    {
        // 端口被网页服务占用（例如鼠标驱动带的 nginx）：GET 返回 HTML，其他方法 405
        await using var web = await StartAsync(certificate, async context =>
        {
            context.Response.Headers.Server = "nginx/1.31.8";
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.StatusCode = 405;
                return;
            }
            context.Response.ContentType = "text/html";
            await context.Response.WriteAsync("<!DOCTYPE html><title>Mouse Configuration Center</title>");
        });
        var webAddress = Address(web);
        using (var api = new ServerApi(webAddress))
        {
            var error = await Capture(() => api.GetInfoAsync());
            check(error is NotRemoteKspException n && n.RespondedWith.Contains("text/html") && n.RespondedWith.Contains("nginx"),
                "server identity: an HTML page on the port is reported as not RemoteKSP, naming what answered");
            check(ServerErrors.Describe(error, webAddress).Kind == ServerErrorKind.NotRemoteKsp,
                "server identity: classified as NotRemoteKsp");
        }

        var webPort = new Uri(webAddress).Port;
        var vm = new AddServerDialogViewModel { RequestTimeout = TimeSpan.FromSeconds(5) };
        vm.ServerAddress = "127.0.0.1";
        vm.Port = webPort.ToString();
        var paired = await vm.StartPairingAsync();
        check(!paired && vm.Phase == PairingPhase.Failed && vm.IsStatusVisible && !vm.IsPairing &&
              vm.StatusSeverity == InfoBarSeverity.Error && vm.StatusTitle == "Not a RemoteKSP server" &&
              vm.StatusMessage.Contains($"127.0.0.1:{webPort}") && vm.HasErrorDetail,
            "pairing dialog: failure against a non-RemoteKSP service stays visible with the reason");
        vm.Port = "1";
        check(vm.Phase == PairingPhase.Idle && !vm.IsStatusVisible, "pairing dialog: editing the address clears the old result");

        // 连上了但一直不响应（TLS 握手没有回音）
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            var silentAddress = $"https://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}";
            using var api = new ServerApi(silentAddress, timeout: TimeSpan.FromSeconds(1));
            check(Kind(await Capture(() => api.GetInfoAsync()), silentAddress) == ServerErrorKind.Timeout,
                "server errors: a port that accepts but never answers is reported as a timeout");
        }
        finally
        {
            silent.Stop();
        }

        // 端口上没有服务
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedAddress = $"https://127.0.0.1:{((IPEndPoint)closed.LocalEndpoint).Port}";
        closed.Stop();
        using (var api = new ServerApi(closedAddress, timeout: TimeSpan.FromSeconds(10)))
            check(Kind(await Capture(() => api.GetInfoAsync()), closedAddress) == ServerErrorKind.ConnectionRefused,
                "server errors: a closed port is reported as connection refused");

        // 明文 HTTP 服务：HTTPS 握手失败
        await using var plain = await StartAsync(null, context => context.Response.WriteAsync("hello"));
        var plainAddress = Address(plain).Replace("http:", "https:");
        using (var api = new ServerApi(plainAddress, timeout: TimeSpan.FromSeconds(5)))
            check(Kind(await Capture(() => api.GetInfoAsync()), plainAddress) == ServerErrorKind.TlsFailed,
                "server errors: a plain HTTP service is reported as a failed secure connection");

        // 真实的配对接口：管理员拒绝
        var remote = new Uri(remoteKspAddress);
        var rejectVm = new AddServerDialogViewModel { PollInterval = TimeSpan.FromMilliseconds(50) };
        rejectVm.ServerAddress = remote.Host;
        rejectVm.Port = remote.Port.ToString();
        var rejectTask = rejectVm.StartPairingAsync();
        var request = await WaitForRequestAsync(pairing, rejectVm);
        check(request != null && rejectVm.ShowVerificationCode && rejectVm.VerificationCode.Length > 0,
            "pairing dialog: a RemoteKSP server moves the dialog to awaiting approval with a verification code");
        pairing.Reject(request!.RequestId);
        check(!await rejectTask && rejectVm.Phase == PairingPhase.Failed && rejectVm.StatusTitle == "Pairing rejected",
            "pairing dialog: a rejected request ends in Failed with the rejection shown");

        // 用户关闭对话框：停止轮询，之后批准也不会登记服务端
        var cancelVm = new AddServerDialogViewModel { PollInterval = TimeSpan.FromMilliseconds(50) };
        cancelVm.ServerAddress = remote.Host;
        cancelVm.Port = remote.Port.ToString();
        var cancelTask = cancelVm.StartPairingAsync();
        var cancelRequest = await WaitForRequestAsync(pairing, cancelVm);
        cancelVm.Cancel();
        var cancelled = await cancelTask;
        pairing.Approve(cancelRequest!.RequestId, "synthetic-cancel-secret");
        await Task.Delay(200);
        check(!cancelled && cancelVm.Phase == PairingPhase.Cancelled && cancelVm.StatusSeverity == InfoBarSeverity.Warning &&
              cancelVm.PairedServer == null,
            "pairing dialog: cancelling stops pairing and registers nothing, even if approved later");

        // 分类规则本身
        check(ServerErrors.Describe(new ServerHttpException(HttpStatusCode.ServiceUnavailable, "PIN locked")) is
              { Kind: ServerErrorKind.KeySourceNotReady, Message: "PIN locked" },
            "server errors: 503 keeps the server's own explanation");
        check(ServerErrors.Describe(new ServerHttpException(HttpStatusCode.BadGateway, null)).Message.Contains("502"),
            "server errors: other HTTP errors name the status without dumping the response body");
        check(ServerErrors.Describe(new TaskCanceledException("t", new TimeoutException())).Kind == ServerErrorKind.Timeout &&
              ServerErrors.Describe(new OperationCanceledException()).Kind == ServerErrorKind.Cancelled,
            "server errors: HttpClient timeouts and user cancellation are told apart");
    }

    private static async Task<PairingRequest?> WaitForRequestAsync(PairingManager pairing, AddServerDialogViewModel vm)
    {
        for (var i = 0; i < 200; i++)
        {
            if (vm.Phase == PairingPhase.AwaitingApproval &&
                pairing.GetPendingRequests().FirstOrDefault(r => r.MachineName == Environment.MachineName) is { } request)
                return request;
            await Task.Delay(25);
        }
        return null;
    }

    private static async Task<WebApplication> StartAsync(X509Certificate2? certificate, RequestDelegate? handler,
        Action<WebApplication>? map = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Loopback, 0, o => { if (certificate != null) o.UseHttps(certificate); });
        });
        var app = builder.Build();
        map?.Invoke(app);
        if (handler != null)
            app.Run(handler);
        await app.StartAsync();
        return app;
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private static ServerErrorKind Kind(Exception error, string serverUrl) => ServerErrors.Describe(error, serverUrl).Kind;

    private static async Task<Exception> Capture(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { return ex; }
        throw new Exception("FAIL: expected the request to fail");
    }
}
