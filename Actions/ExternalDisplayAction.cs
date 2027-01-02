using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;
using ClassIsland.Shared;

namespace SystemTools.Actions;

/// <summary>
/// 仅第二屏幕
/// </summary>
[ActionInfo("SystemTools.ExternalDisplay", "仅第二屏幕", "\uE641", false)]
public class ExternalDisplayAction(ILogger<ExternalDisplayAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<ExternalDisplayAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        try
        {
            _logger.LogInformation("正在执行仅第二屏幕命令");

            var start = ExternalProcess.SystemTool("DisplaySwitch.exe", "/external");
            var result = await ExternalProcess.RunAsync(start, TimeSpan.FromSeconds(30), InterruptCancellationToken);
            result.EnsureSuccess("仅第二屏幕");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "仅第二屏幕失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行仅第二屏幕操作");


        await base.OnInvoke();
    }
}