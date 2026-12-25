using System;
using System.ComponentModel;
using System.Threading;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.KeywordTrigger", "关键词触发", "\uED53")]
public class KeywordTrigger : TriggerBase<KeywordTriggerConfig>
{
    private readonly ILogger<KeywordTrigger> _logger;
    private readonly KeywordSpeechService _speechService;
    private IDisposable? _registration;
    private int _isLoaded;
    private int _registrationVersion;

    public KeywordTrigger(ILogger<KeywordTrigger> logger, KeywordSpeechService speechService)
    {
        _logger = logger;
        _speechService = speechService;
    }

    public override void Loaded()
    {
        Interlocked.Exchange(ref _isLoaded, 1);
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        RegisterWithSpeechService();
    }

    public override void UnLoaded()
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        UnregisterFromSpeechService();
    }

    private bool IsRegistrationActive(int version) =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _registrationVersion) == version;

    private void RegisterWithSpeechService()
    {
        UnregisterFromSpeechService();
        if (Volatile.Read(ref _isLoaded) == 0) return;
        var keyword = Settings.Keyword;
        if (string.IsNullOrWhiteSpace(keyword)) return;
        var version = Volatile.Read(ref _registrationVersion);
        _registration = _speechService.Register(keyword, Settings.Threshold, () => OnKeywordMatched(version));
        _logger.LogInformation("关键词触发器已注册: \"{Keyword}\" (阈值: {Threshold:F2})", keyword, Settings.Threshold);
    }

    private void UnregisterFromSpeechService()
    {
        Interlocked.Increment(ref _registrationVersion);
        _registration?.Dispose();
        _registration = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(KeywordTriggerConfig.Keyword) or nameof(KeywordTriggerConfig.Threshold))
            RegisterWithSpeechService();
    }

    private void OnKeywordMatched(int version)
    {
        TriggerUiThreadHelper.RunOnUiThread(
            () => IsRegistrationActive(version),
            () =>
            {
                var now = DateTime.Now;
                if (now - Settings.LastTriggered < TimeSpan.FromMilliseconds(500))
                {
                    return;
                }

                Settings.LastTriggered = now;
                _logger.LogInformation("关键词 \"{Keyword}\" 被识别，触发自动化", Settings.Keyword);
                Trigger();
            },
            _logger,
            "在 UI 线程触发关键词触发器时发生错误");
    }
}
