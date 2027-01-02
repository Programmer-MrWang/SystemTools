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
/// 复制屏幕
/// </summary>
[ActionInfo("SystemTools.CloneDisplay", "复制屏幕", "\uE635", false)]
public class CloneDisplayAction(ILogger<CloneDisplayAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<CloneDisplayAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        try
        {
            _logger.LogInformation("正在执行复制屏幕命令");

            var start = ExternalProcess.SystemTool("DisplaySwitch.exe", "/clone");
            var result = await ExternalProcess.RunAsync(start, TimeSpan.FromSeconds(30), InterruptCancellationToken);
            result.EnsureSuccess("复制屏幕");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "复制屏幕失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行复制屏幕操作");


        await base.OnInvoke();
    }
}