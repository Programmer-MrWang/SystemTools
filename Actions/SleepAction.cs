using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.Sleep", "睡眠", "\uF44B", false)]
public class SleepAction(ILogger<SleepAction> logger) : ActionBase
{
    private readonly ILogger<SleepAction> _logger = logger;

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvents);

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("SleepAction OnInvoke 开始");

        try
        {
            await Task.Run(() =>
            {
                if (!SetSuspendState(false, false, false))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }, InterruptCancellationToken);
            _logger.LogInformation("已执行睡眠命令");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "执行睡眠失败");
            throw;
        }

        await base.OnInvoke();
        _logger.LogDebug("SleepAction OnInvoke 完成");
    }
}
