using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Settings;
using SystemTools.Services;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.EnableDevice", "启用硬件设备", "\uE0AD", false)]
public class EnableDeviceAction(ILogger<EnableDeviceAction> logger) : ActionBase<EnableDeviceSettings>
{
    private readonly ILogger<EnableDeviceAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("EnableDeviceAction OnInvoke 开始");

        if (string.IsNullOrWhiteSpace(Settings.DeviceId))
        {
            _logger.LogWarning("设备ID为空");
            return;
        }

        try
        {
            await DeviceOperations.SetDeviceAsync(Settings.DeviceId, true, InterruptCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启用设备失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已自动启用硬件设备");


        await base.OnInvoke();
        _logger.LogDebug("EnableDeviceAction OnInvoke 完成");
    }
}