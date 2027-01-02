using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading.Tasks;
using SystemTools.Settings;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.Delete", "删除", "\uE61D", false)]
public class DeleteAction(ILogger<DeleteAction> logger) : ActionBase<DeleteSettings>
{
    private readonly ILogger<DeleteAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        var target = Settings.TargetPath;
        var type = Settings.OperationType;
        var token = InterruptCancellationToken;
        try
        {
            await Task.Run(() => Delete(target, type), token);
            _logger.LogInformation("已删除 {Target}", target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "删除失败");
            throw;
        }
        await base.OnInvoke();
    }

    internal static void Delete(string target, string type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (type == "文件")
        {
            if (!File.Exists(path)) throw new FileNotFoundException("文件不存在", path);
            File.Delete(path);
            return;
        }

        if (type != "文件夹" || new DirectoryInfo(path).Parent == null)
            throw new InvalidOperationException("请选择具体文件或文件夹，不能删除磁盘或共享根目录。");
        Directory.Delete(path, recursive: true);
    }
}
