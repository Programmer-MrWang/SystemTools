using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using SystemTools.Settings;
using SystemTools.Shared;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.Move", "移动", "\uE6E7", false)]
public class MoveAction(ILogger<MoveAction> logger) : ActionBase<MoveSettings>
{
    private readonly ILogger<MoveAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        var source = Settings.SourcePath;
        var destination = Settings.DestinationPath;
        var type = Settings.OperationType;
        var policy = Settings.ConflictPolicy;
        var token = InterruptCancellationToken;
        try
        {
            await Task.Run(() => FileTransfer.ExecuteAsync(source, destination, type, policy,
                move: true, token), token);
            _logger.LogInformation("移动成功 {Source} -> {Destination}", source, destination);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "移动失败");
            throw;
        }
        await base.OnInvoke();
    }
}
