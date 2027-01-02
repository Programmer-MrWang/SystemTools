using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.ActionInProgressTrigger", "行动进行时", "\uEAB7")]
public class ActionInProgressTrigger : TriggerBase<ActionInProgressTriggerConfig>
{
    private readonly ILogger<ActionInProgressTrigger> _logger;
    private IDisposable? _subscription;
    private int _generation;

    public ActionInProgressTrigger(ILogger<ActionInProgressTrigger> logger) => _logger = logger;

    public override void Loaded()
    {
        UnLoaded();
        var generation = Volatile.Read(ref _generation);
        _subscription = CustomTriggerHub.Shared.Subscribe(() => Settings.TriggerId, id =>
            TriggerUiThreadHelper.RunOnUiThread(
                () => generation == Volatile.Read(ref _generation) && id == Settings.TriggerId,
                () => Trigger(), _logger, "触发自定义行动时发生错误"));
    }

    public override void UnLoaded()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _subscription, null)?.Dispose();
    }
}
