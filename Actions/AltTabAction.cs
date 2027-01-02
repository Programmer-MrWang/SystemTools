using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.AltTab", "按下 Alt+Tab", "\uEA0B", false)]
public class AltTabAction(ILogger<AltTabAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<AltTabAction> _logger = logger;

    private const byte VK_MENU = 0x12; // Alt 键
    private const byte VK_TAB = 0x09; // Tab 键

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_MENU, VK_TAB], InterruptCancellationToken);
        _logger.LogDebug("已按下 Alt+Tab");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 Alt+Tab");
        await base.OnInvoke();
    }
}
