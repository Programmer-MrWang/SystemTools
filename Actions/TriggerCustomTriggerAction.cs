using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.TriggerCustomTrigger", "触发指定触发器", "\uEAB7", false)]
public class TriggerCustomTriggerAction(ILogger<TriggerCustomTriggerAction> logger)
    : ActionBase<TriggerCustomTriggerSettings>
{
    private readonly ILogger<TriggerCustomTriggerAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("TriggerCustomTriggerAction OnInvoke 开始");

        if (Settings == null || string.IsNullOrWhiteSpace(Settings.TriggerId))
        {
            _logger.LogWarning("触发器ID为空");
            return;
        }

        InterruptCancellationToken.ThrowIfCancellationRequested();
        SystemTools.Triggers.CustomTriggerHub.Shared.Publish(Settings.TriggerId);

        await base.OnInvoke();
        _logger.LogDebug("TriggerCustomTriggerAction OnInvoke 完成");
    }
}