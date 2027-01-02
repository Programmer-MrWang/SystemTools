using System;
using SystemTools.Services;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.EnableMouse", "启用鼠标", "\uE5BF", false)]
public class EnableMouseAction(ILogger<EnableMouseAction> logger) : ActionBase
{
    private readonly ILogger<EnableMouseAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("EnableMouseAction OnInvoke 开始");

        try
        {
            await DeviceOperations.SetMouseAsync(true, InterruptCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启用鼠标失败");
            throw;
        }

        await base.OnInvoke();
        _logger.LogDebug("EnableMouseAction OnInvoke 完成");
    }
}