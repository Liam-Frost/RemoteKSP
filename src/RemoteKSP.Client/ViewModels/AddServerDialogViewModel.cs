using System;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteKSP.Client.Core;
using Wpf.Ui.Controls;
using ValidationResult = System.ComponentModel.DataAnnotations.ValidationResult;

namespace RemoteKSP.Client.ViewModels;

/// <summary>
/// 配对对话框的阶段。状态条是否显示、颜色和文字都由它推导；结束状态（成功、失败、超时、取消）
/// 一直显示到用户修改地址或重新配对，不会随「正在进行」结束而消失
/// </summary>
public enum PairingPhase
{
    Idle,
    Connecting,
    AwaitingApproval,
    Succeeded,
    Failed,
    TimedOut,
    Cancelled
}

/// <summary>添加服务端对话框的 ViewModel</summary>
public partial class AddServerDialogViewModel : ObservableValidator
{
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessageResourceType = typeof(Strings), ErrorMessageResourceName = nameof(Strings.Add_EnterAddress))]
    [CustomValidation(typeof(AddServerDialogViewModel), nameof(ValidateServerAddress))]
    private string _serverAddress = "";

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessageResourceType = typeof(Strings), ErrorMessageResourceName = nameof(Strings.Add_EnterPort))]
    [Range(1, 65535, ErrorMessageResourceType = typeof(Strings), ErrorMessageResourceName = nameof(Strings.Add_PortRange))]
    private string _port = "8443";

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPairing), nameof(IsStatusVisible), nameof(ShowVerificationCode), nameof(StatusSeverity))]
    private PairingPhase _phase;

    [ObservableProperty]
    private string _statusTitle = "";

    [ObservableProperty]
    private string _statusMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorDetail))]
    private string? _errorDetail;

    [ObservableProperty]
    private string _verificationCode = "";

    private CancellationTokenSource? _cancellation;

    /// <summary>成功保存的配对，供对话框关闭后自动同步证书。</summary>
    public ServerEntry? PairedServer { get; private set; }

    public bool IsPairing => Phase is PairingPhase.Connecting or PairingPhase.AwaitingApproval;
    public bool IsStatusVisible => Phase != PairingPhase.Idle;
    public bool ShowVerificationCode => Phase == PairingPhase.AwaitingApproval;
    public bool HasErrorDetail => !string.IsNullOrEmpty(ErrorDetail);

    public InfoBarSeverity StatusSeverity => Phase switch
    {
        PairingPhase.Succeeded => InfoBarSeverity.Success,
        PairingPhase.Failed => InfoBarSeverity.Error,
        PairingPhase.TimedOut or PairingPhase.Cancelled => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Informational
    };

    /// <summary>轮询间隔、等待管理员批准的上限和单个请求的超时；测试里缩短</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan? RequestTimeout { get; init; }

    public static ValidationResult? ValidateServerAddress(string? address, ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(address))
            return new ValidationResult(Strings.Add_EnterAddress);

        // IPv4、IPv6 或主机名
        if (Uri.CheckHostName(address.Trim().Trim('[', ']')) == UriHostNameType.Unknown)
            return new ValidationResult(Strings.Add_InvalidAddress);

        return ValidationResult.Success;
    }

    public int PortNumber => int.TryParse(Port, out var port) ? port : 8443;

    /// <summary>服务端 URL；IPv6 地址加方括号</summary>
    public string ServerUrl
    {
        get
        {
            var host = ServerAddress.Trim().Trim('[', ']');
            if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                host = $"[{host}]";
            return $"https://{host}:{PortNumber}";
        }
    }

    partial void OnServerAddressChanged(string value)
    {
        ValidateProperty(value, nameof(ServerAddress));
        ClearResult();
    }

    partial void OnPortChanged(string value)
    {
        ValidateProperty(value, nameof(Port));
        ClearResult();
    }

    /// <summary>用户改了地址或端口：上一次的结果不再对应当前输入</summary>
    private void ClearResult()
    {
        if (!IsPairing && PairedServer == null)
            Show(PairingPhase.Idle, "", "");
    }

    private void Show(PairingPhase phase, string title, string message, string? detail = null)
    {
        StatusTitle = title;
        StatusMessage = message;
        ErrorDetail = detail;
        Phase = phase;
    }

    /// <summary>取消正在进行的配对（关闭对话框时调用）；不会在取消后登记服务端</summary>
    public void Cancel() => _cancellation?.Cancel();

    /// <summary>开始配对流程；返回是否成功。结果留在 Phase / StatusTitle / StatusMessage 上</summary>
    public async Task<bool> StartPairingAsync()
    {
        if (PairedServer != null)
            return true;
        if (IsPairing)
            return false;

        ValidateAllProperties();
        if (HasErrors)
            return false;

        var serverUrl = ServerUrl;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            Show(PairingPhase.Connecting, Strings.Pair_Connecting, serverUrl);
            using var client = new PairingClient(serverUrl, RequestTimeout);
            var response = await client.StartPairingAsync(Environment.MachineName, token);

            VerificationCode = RemoteKSP.Shared.Protocol.VerificationCode(
                client.LastServerTlsThumbprint!, response.ClientNonce, response.ServerNonce);
            // 比对验证码的说明在验证码卡片里
            Show(PairingPhase.AwaitingApproval, Strings.Pair_WaitingApproval, "");

            var deadline = DateTime.UtcNow + ApprovalTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(PollInterval, token);
                var result = await client.CheckPairingStatusAsync(response.RequestId, token);
                if (result == null)
                    continue;

                token.ThrowIfCancellationRequested();
                var serverName = string.IsNullOrWhiteSpace(Name) ? $"{ServerAddress.Trim()}:{PortNumber}" : Name.Trim();
                PairedServer = ServerManager.RegisterServer(serverUrl, serverName, result.ClientId, result.Secret,
                    client.LastServerTlsThumbprint);
                Show(PairingPhase.Succeeded, Strings.Pair_Succeeded, "");
                return true;
            }

            Show(PairingPhase.TimedOut, Strings.Pair_TimedOut, Strings.Pair_TimedOutMessage);
            return false;
        }
        catch (Exception ex)
        {
            var error = ServerErrors.Describe(ex, serverUrl);
            Show(error.Kind == ServerErrorKind.Cancelled ? PairingPhase.Cancelled : PairingPhase.Failed,
                error.Title, error.Message, error.Detail);
            return false;
        }
        finally
        {
            _cancellation = null;
        }
    }
}
