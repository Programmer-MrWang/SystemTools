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
/// 仅电脑屏幕
/// </summary>
[ActionInfo("SystemTools.InternalDisplay", "仅电脑屏幕", "\uE62F", false)]
public class InternalDisplayAction(ILogger<InternalDisplayAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<InternalDisplayAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        try
        {
            _logger.LogInformation("正在执行仅电脑屏幕命令");

            var start = ExternalProcess.SystemTool("DisplaySwitch.exe", "/internal");
            var result = await ExternalProcess.RunAsync(start, TimeSpan.FromSeconds(30), InterruptCancellationToken);
            result.EnsureSuccess("仅电脑屏幕");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "仅电脑屏幕失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行仅电脑屏幕操作");


        await base.OnInvoke();
    }
}