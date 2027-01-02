using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.CtrlZ", "按下 Ctrl+Z", "\uEA0B", false)]
public class CtrlZAction(ILogger<CtrlZAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<CtrlZAction> _logger = logger;

    private const byte VK_CONTROL = 0x11; // Ctrl 键
    private const byte VK_Z = 0x5A; // Z 键

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_CONTROL, VK_Z], InterruptCancellationToken);
        _logger.LogDebug("已按下 Ctrl+Z");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 Ctrl+Z");
        await base.OnInvoke();
    }
}
