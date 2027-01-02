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
/// 扩展屏幕
/// </summary>
[ActionInfo("SystemTools.ExtendDisplay", "扩展屏幕", "\uE647", false)]
public class ExtendDisplayAction(ILogger<ExtendDisplayAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<ExtendDisplayAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        try
        {
            _logger.LogInformation("正在执行扩展屏幕命令");

            var start = ExternalProcess.SystemTool("DisplaySwitch.exe", "/extend");
            var result = await ExternalProcess.RunAsync(start, TimeSpan.FromSeconds(30), InterruptCancellationToken);
            result.EnsureSuccess("扩展屏幕");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "扩展屏幕失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行扩展屏幕操作");


        await base.OnInvoke();
    }
}