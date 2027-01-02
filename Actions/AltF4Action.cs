using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.AltF4", "按下 Alt+F4", "\uEA0B", false)]
public class AltF4Action(ILogger<AltF4Action> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<AltF4Action> _logger = logger;

    private const byte VK_MENU = 0x12; // Alt 键
    private const byte VK_F4 = 0x73; // F4 键

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_MENU, VK_F4], InterruptCancellationToken);
        _logger.LogDebug("已按下 Alt+F4");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 Alt+F4");
        await base.OnInvoke();
    }
}
