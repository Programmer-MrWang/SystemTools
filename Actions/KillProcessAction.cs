using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using SystemTools.Settings;
using SystemTools.Services;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.KillProcess", "退出进程", "\uE0DE", false)]
public class KillProcessAction(ILogger<KillProcessAction> logger) : ActionBase<KillProcessSettings>
{
    private readonly ILogger<KillProcessAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("KillProcessAction OnInvoke 开始");

        if (Settings == null || string.IsNullOrWhiteSpace(Settings.ProcessName))
        {
            _logger.LogWarning("进程名为空");
            return;
        }


        var processName = Settings.ProcessName.Trim();
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            processName = processName[..^4]; //等价于processName.Remove(processName.Length - 4)
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        _logger.LogInformation("正在终止进程: {ProcessName}", processName);
        Process[] pses;
        try
        {
            pses = Process.GetProcessesByName(processName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取相关联的进程列表失败");
            throw;
        }
        try
        {
            var failed = 0;
            foreach (var process in pses)
            {
                InterruptCancellationToken.ThrowIfCancellationRequested();
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (Exception ex)
                {
                    failed++;
                    _logger.LogError(ex, "终止进程 {ProcessName} 失败", processName);
                }
            }
            if (failed > 0) throw new InvalidOperationException($"有 {failed} 个进程未能退出。");
        }
        finally
        {
            foreach (var process in pses) process.Dispose();
        }

        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行退出进程操作");


        await base.OnInvoke();
        _logger.LogDebug("KillProcessAction OnInvoke 完成");
    }
}