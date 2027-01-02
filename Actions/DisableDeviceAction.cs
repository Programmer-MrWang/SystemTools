using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Settings;
using SystemTools.Services;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.DisableDevice", "禁用硬件设备", "\uE09F", false)]
public class DisableDeviceAction(ILogger<DisableDeviceAction> logger) : ActionBase<DisableDeviceSettings>
{
    private readonly ILogger<DisableDeviceAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("DisableDeviceAction OnInvoke 开始");

        if (string.IsNullOrWhiteSpace(Settings.DeviceId))
        {
            _logger.LogWarning("设备ID为空");
            return;
        }

        try
        {
            await DeviceOperations.SetDeviceAsync(Settings.DeviceId, false, InterruptCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "禁用设备失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已自动禁用硬件设备");


        await base.OnInvoke();
        _logger.LogDebug("DisableDeviceAction OnInvoke 完成");
    }
}