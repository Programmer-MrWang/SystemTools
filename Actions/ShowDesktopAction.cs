using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.ShowDesktop", "显示桌面", "\uE62F", false)]
public class ShowDesktopAction(ILogger<ShowDesktopAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<ShowDesktopAction> _logger = logger;

    private const byte VK_LWIN = 0x5B;
    private const byte VK_D = 0x44;

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_LWIN, VK_D], InterruptCancellationToken);
        _logger.LogDebug("已显示桌面");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已显示桌面");
        await base.OnInvoke();
    }
}
