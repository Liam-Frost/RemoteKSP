using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using RemoteKSP.Client.Core;
using RemoteKSP.Shared.Services;

namespace RemoteKSP.Client.ViewModels;

/// <summary>"更新证书"在多个页面共用的交互：指纹冲突确认和结果提示</summary>
public static class SyncUi
{
    /// <summary>同一指纹已被另一台服务端绑定时询问用户；返回 true 表示改绑到新服务端</summary>
    public static Func<CertificateConflict, Task<bool>> ConflictResolver(NotificationService notificationService) =>
        conflict => notificationService.ConfirmAsync(
            Strings.Sync_ConflictTitle,
            string.Format(Strings.Sync_ConflictMessage, conflict.Name, conflict.ExistingServerName, conflict.NewServerName),
            Strings.Sync_SwitchServer,
            destructive: false,
            new DialogField(Strings.Sync_CertThumbprint, conflict.Thumbprint, Monospace: true));

    /// <summary>同步单个服务端的证书并显示结果</summary>
    public static async Task<bool> SyncAndReportAsync(ServerEntry server, NotificationService notificationService)
    {
        try
        {
            var result = await ServerManager.SyncCertificatesAsync(server, ConflictResolver(notificationService));

            // 成功 - 使用模态 Success Dialog
            await notificationService.ShowSyncSuccessAsync(server.ServerName, result.Added, result.Updated, result.Removed);
            return true;
        }
        catch (UnauthorizedException ex)
        {
            // 401 不一定是撤销：时钟偏差、服务端 clients.json 损坏等也会返回 401。由用户决定是否移除
            await HandleUnauthorizedAsync(server, ex, notificationService);
            return false;
        }
        catch (Exception ex)
        {
            await ShowSyncErrorAsync(server, ServerErrors.Describe(ex, server.ServerUrl), notificationService);
            return false;
        }
    }

    /// <summary>
    /// 服务端拒绝了凭据（401）。不自动删除：配对密钥删掉就找不回来，
    /// 而时钟偏差、服务端配置文件损坏后恢复等情况下原凭据其实还能用。让用户确认后再移除
    /// </summary>
    private static async Task HandleUnauthorizedAsync(ServerEntry server, UnauthorizedException error,
        NotificationService notificationService)
    {
        var certCount = ClientRegistry.LoadCertificates().Count(b => b.ServerId == server.Id);
        var remove = await notificationService.ConfirmAsync(
            Strings.Sync_RejectedTitle,
            string.Format(Strings.Sync_RejectedMessage, server.ServerName, certCount),
            Strings.Srv_RemoveTitle,
            destructive: true,
            new DialogField(Strings.Sync_ServerReturned, error.Message, Monospace: false));
        if (!remove)
            return;

        var (unbound, _) = await ServerManager.RemoveServerAsync(server);
        await notificationService.ShowWarningAsync(Strings.Sync_ServerRemovedTitle,
            string.Format(Strings.Sync_ServerRemoved, server.ServerName, unbound));
    }

    /// <summary>显示同步失败：结论、原因和处理建议，最后是技术详情</summary>
    private static Task ShowSyncErrorAsync(ServerEntry server, ServerError error, NotificationService notificationService)
    {
        var fields = new List<DialogField>
        {
            new(Strings.Common_Server, server.ServerName, Monospace: false),
            new(Strings.Sync_Error, error.Title, Monospace: false),
            new(Strings.Sync_Explanation, error.Message, Monospace: false)
        };
        if (!string.IsNullOrWhiteSpace(error.Detail))
            fields.Add(new DialogField(Strings.Sync_TechnicalDetail, error.Detail, Monospace: true));

        return notificationService.ShowErrorAsync(Strings.Sync_FailedTitle,
            string.Format(Strings.Sync_FailedMessage, server.ServerName), fields.ToArray());
    }
}
