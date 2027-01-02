using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using SystemTools.Settings;
using SystemTools.Shared;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.Copy", "复制", "\uE6AB", false)]
public class CopyAction(ILogger<CopyAction> logger) : ActionBase<CopySettings>
{
    private readonly ILogger<CopyAction> _logger = logger;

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
                move: false, token), token);
            _logger.LogInformation("复制成功 {Source} -> {Destination}", source, destination);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "复制失败");
            throw;
        }
        await base.OnInvoke();
    }
}
