using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.EnterKey", "按下 Enter 键", "\uEA0B", false)]
public class EnterKeyAction(ILogger<EnterKeyAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<EnterKeyAction> _logger = logger;

    private const byte VK_RETURN = 0x0D; // Enter 键的虚拟键码

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_RETURN], InterruptCancellationToken);
        _logger.LogDebug("已按下 Enter 键");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 Enter 键");
        await base.OnInvoke();
    }
}
