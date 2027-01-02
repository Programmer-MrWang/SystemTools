using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using SystemTools.Settings;
using SystemTools.Services;
using ClassIsland.Shared;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.Shutdown", "计时关机", "\uE4C4", false)]
public class ShutdownAction(ILogger<ShutdownAction> logger) : ActionBase<ShutdownSettings>
{
    private readonly ILogger<ShutdownAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("ShutdownAction OnInvoke 开始");

        if (Settings == null) return;

        if (Settings.Seconds < 0) return;

        try
        {
            var command = ExternalProcess.SystemTool("shutdown.exe", "/s", "/t",
                Settings.Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var result = await ExternalProcess.RunAsync(command, TimeSpan.FromSeconds(15), InterruptCancellationToken);
            result.EnsureSuccess("计时关机");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "执行关机失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行计时关机");


        await base.OnInvoke();
    }
}