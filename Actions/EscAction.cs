using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.EscKey", "按下 Esc 键", "\uEA0B", false)]
public class EscAction(ILogger<EscAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<EscAction> _logger = logger;

    private const byte VK_ESCAPE = 0x1B;

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_ESCAPE], InterruptCancellationToken);
        _logger.LogDebug("已按下 Esc 键");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 Esc 键");
        await base.OnInvoke();
    }
}
