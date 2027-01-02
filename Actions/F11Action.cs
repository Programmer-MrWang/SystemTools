using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.F11Key", "按下 F11 键", "\uEA0B", false)]
public class F11Action(ILogger<F11Action> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<F11Action> _logger = logger;

    private const byte VK_F11 = 0x7A;

    protected override async Task OnInvoke()
    {
        await ShortcutKeys.PressAsync([VK_F11], InterruptCancellationToken);
        _logger.LogDebug("已按下 F11 键");
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已按下 F11 键");
        await base.OnInvoke();
    }
}
