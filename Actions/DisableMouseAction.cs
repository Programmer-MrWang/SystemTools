using System;
using SystemTools.Services;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.DisableMouse", "禁用鼠标", "\uE5C7", false)]
public class DisableMouseAction(ILogger<DisableMouseAction> logger) : ActionBase
{
    private readonly ILogger<DisableMouseAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("DisableMouseAction OnInvoke 开始");

        try
        {
            await DeviceOperations.SetMouseAsync(false, InterruptCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "禁用鼠标失败");
            throw;
        }

        await base.OnInvoke();
        _logger.LogDebug("DisableMouseAction OnInvoke 完成");
    }
}