using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Logging;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Timers;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.LongIdleTrigger", "长时间未操作电脑时", "\uE639")]
public partial class LongIdleTrigger(ILogger<LongIdleTrigger> logger) : TriggerBase<LongIdleTriggerConfig>
{
    private readonly ILogger<LongIdleTrigger> _logger = logger;
    private System.Timers.Timer? _timer;
    private ElapsedEventHandler? _timerElapsedHandler;
    private int _hasTriggered;
    private int _isLoaded;
    private int _lifecycleVersion;

    public override void Loaded()
    {
        StopAndDisposeTimer();
        Interlocked.Exchange(ref _hasTriggered, 0);
        var version = Interlocked.Increment(ref _lifecycleVersion);
        Interlocked.Exchange(ref _isLoaded, 1);

        var timer = new System.Timers.Timer(1000);
        ElapsedEventHandler handler = (_, _) => OnTimerElapsed(version);
        timer.Elapsed += handler;
        _timer = timer;
        _timerElapsedHandler = handler;
        timer.Start();
    }

    public override void UnLoaded()
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Increment(ref _lifecycleVersion);
        StopAndDisposeTimer();
    }

    private bool IsActive(int version) =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _lifecycleVersion) == version;

    private void StopAndDisposeTimer()
    {
        var timer = Interlocked.Exchange(ref _timer, null);
        var handler = Interlocked.Exchange(ref _timerElapsedHandler, null);
        if (timer == null)
        {
            return;
        }

        if (handler != null)
        {
            timer.Elapsed -= handler;
        }

        timer.Stop();
        timer.Dispose();
    }

    private void OnTimerElapsed(int version)
    {
        try
        {
            if (!IsActive(version))
            {
                return;
            }

            var idle = GetIdleTime();
            var threshold = TimeSpan.FromMinutes(Math.Max(1, Settings.IdleMinutes));

            if (idle >= threshold)
            {
                if (Interlocked.CompareExchange(ref _hasTriggered, 1, 0) != 0)
                {
                    return;
                }

                TriggerUiThreadHelper.RunOnUiThread(
                    () => IsActive(version) && Volatile.Read(ref _hasTriggered) == 1,
                    () =>
                    {
                        _logger.LogInformation("超过未操作阈值，触发自动化。Idle={Idle}, Threshold={Threshold}", idle, threshold);
                        Trigger();
                    },
                    _logger,
                    "在 UI 线程触发长时间未操作触发器时发生错误");
                return;
            }

            if (Interlocked.CompareExchange(ref _hasTriggered, 0, 1) == 0)
            {
                return;
            }

            TriggerUiThreadHelper.RunOnUiThread(
                () => IsActive(version),
                () =>
                {
                    if (AssociatedWorkflow?.ActionSet?.IsRevertEnabled == true &&
                        AssociatedWorkflow.ActionSet.Status == ActionSetStatus.IsOn)
                    {
                        _logger.LogInformation("检测到用户恢复操作，触发恢复。Idle={Idle}", idle);
                        TriggerRevert();
                    }
                },
                _logger,
                "在 UI 线程恢复长时间未操作触发器时发生错误");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检测用户空闲状态时出错");
        }
    }

    private static TimeSpan GetIdleTime()
    {
        var info = new LASTINPUTINFO();
        info.cbSize = (uint)Marshal.SizeOf(info);

        if (!GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }

        var lastInputTick = info.dwTime;
        var currentTick = (uint)Environment.TickCount;
        var elapsed = currentTick >= lastInputTick
            ? currentTick - lastInputTick
            : uint.MaxValue - lastInputTick + currentTick;

        return TimeSpan.FromMilliseconds(elapsed);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
