using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Timers;
using SystemTools.Utils;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.ActionInProgressTrigger", "行动进行时", "\uEAB7")]
public class ActionInProgressTrigger : TriggerBase<ActionInProgressTriggerConfig>
{
    private readonly ILogger<ActionInProgressTrigger> _logger;
    private readonly string _autoJsonPath;
    private readonly object _fileSyncRoot = new();
    private System.Timers.Timer? _checkTimer;
    private ElapsedEventHandler? _timerElapsedHandler;
    private int _isLoaded;
    private int _lifecycleVersion;

    public ActionInProgressTrigger(ILogger<ActionInProgressTrigger> logger)
    {
        _logger = logger;

        var configDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (string.IsNullOrEmpty(configDir))
        {
            _logger.LogError("无法获取程序运行位置");
            throw new FileNotFoundException($"无法获取程序运行位置");
        }

        _autoJsonPath = Path.Combine(configDir, "auto.json");
    }

    public override void Loaded()
    {
        StopAndDisposeTimer();
        var version = Interlocked.Increment(ref _lifecycleVersion);
        Interlocked.Exchange(ref _isLoaded, 1);

        var timer = new System.Timers.Timer(2000);
        ElapsedEventHandler handler = (_, _) => OnCheckTimer(version);
        timer.Elapsed += handler;
        _checkTimer = timer;
        _timerElapsedHandler = handler;
        timer.Start();
        _logger.LogDebug("行动进行时触发器已启动，每隔2秒检查 {Path}", _autoJsonPath);
    }

    public override void UnLoaded()
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Increment(ref _lifecycleVersion);
        StopAndDisposeTimer();

        _logger.LogDebug("行动进行时触发器已停止");
    }

    private bool IsActive(int version) =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _lifecycleVersion) == version;

    private void StopAndDisposeTimer()
    {
        var timer = Interlocked.Exchange(ref _checkTimer, null);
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

    private void OnCheckTimer(int version)
    {
        try
        {
            if (!IsActive(version))
                return;

            if (!File.Exists(_autoJsonPath))
                return;

            if (string.IsNullOrWhiteSpace(Settings.TriggerId))
                return;

            string jsonContent;
            lock (_fileSyncRoot)
            {
                if (!IsActive(version) || !File.Exists(_autoJsonPath))
                    return;

                jsonContent = File.ReadAllText(_autoJsonPath);
            }

            using var doc = JsonDocument.Parse(jsonContent);
            if (!doc.RootElement.TryGetProperty("TriggerId", out var triggerIdElement))
                return;

            var triggerId = triggerIdElement.GetString();
            if (triggerId != Settings.TriggerId)
                return;

            lock (_fileSyncRoot)
            {
                if (!IsActive(version) || !File.Exists(_autoJsonPath))
                    return;

                File.Delete(_autoJsonPath);
            }

            TriggerUiThreadHelper.RunOnUiThread(
                () => IsActive(version),
                () =>
                {
                    _logger.LogInformation("检测到匹配的行动ID: {TriggerId}，触发执行", triggerId);
                    Trigger();
                },
                _logger,
                "在 UI 线程触发行动进行时触发器时发生错误");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查auto.json时发生错误");
        }
    }
}