using Avalonia;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using SystemTools.Services;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.HotkeyTrigger", "按下自定义热键时", "\uEA0B")]
public class HotkeyTrigger : TriggerBase<HotkeyTriggerConfig>
{
    private const long DebounceMilliseconds = 500;

    private readonly ILogger<HotkeyTrigger> _logger;
    private readonly IHotkeyService _hotkeyService;
    private int _hotkeyId = -1;
    private int _registeredModifierKeys;
    private uint _registeredVirtualKey;
    private long _lastTriggeredTick = long.MinValue;
    private bool _isLoaded;

    public HotkeyTrigger(ILogger<HotkeyTrigger> logger, IHotkeyService hotkeyService)
    {
        _logger = logger;
        _hotkeyService = hotkeyService;
    }

    public override void Loaded()
    {
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _hotkeyService.HotkeyRegistrationStateChanged += OnHotkeyRegistrationStateChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.HotkeyChanged += OnSettingsHotkeyChanged;

        RegisterHotkey();
    }

    public override void UnLoaded()
    {
        if (!_isLoaded)
        {
            return;
        }

        _isLoaded = false;
        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyService.HotkeyRegistrationStateChanged -= OnHotkeyRegistrationStateChanged;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.HotkeyChanged -= OnSettingsHotkeyChanged;

        UnregisterHotkey();
        Settings.UpdateRegistrationState(succeeded: true, errorMessage: null);

        _logger.LogDebug("热键触发器已卸载");
    }

    private void RegisterHotkey()
    {
        UnregisterHotkey();

        if (!_isLoaded)
        {
            return;
        }

        var modifiers = Settings.ModifierKeys;
        var vk = Settings.VirtualKey;

        if (vk == 0)
        {
            const string message = "未配置有效按键，请重新录制热键";
            _logger.LogWarning("热键触发器配置无效：{Message}", message);
            Settings.UpdateRegistrationState(succeeded: false, message);
            return;
        }

        var result = _hotkeyService.TryRegisterHotkey(modifiers, vk);
        if (!result.Succeeded)
        {
            var errorMessage = result.ErrorMessage ?? $"注册热键 {_hotkeyService.GetHotkeyDisplay(modifiers, vk)} 失败";
            _logger.LogWarning("热键触发器注册失败：{Reason}", errorMessage);
            Settings.UpdateRegistrationState(succeeded: false, errorMessage);
            return;
        }

        _hotkeyId = result.HotkeyId;
        _registeredModifierKeys = modifiers;
        _registeredVirtualKey = vk;
        Settings.UpdateRegistrationState(succeeded: true, errorMessage: null);

        _logger.LogInformation("热键触发器已加载，监听: {Hotkey}（挂起后延迟注册: {Deferred}）",
            _hotkeyService.GetHotkeyDisplay(modifiers, vk), result.DeferredWhileSuspended);
    }

    private void UnregisterHotkey()
    {
        if (_hotkeyId >= 0)
        {
            _hotkeyService.UnregisterHotkey(_hotkeyId);
            _hotkeyId = -1;
        }

        _registeredModifierKeys = 0;
        _registeredVirtualKey = 0;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isLoaded || Settings.IsBatchUpdating)
        {
            return;
        }

        // 仅在外部直接单独修改属性时兜底重新注册；批量更新由 HotkeyChanged 统一触发。
        if (e.PropertyName == nameof(HotkeyTriggerConfig.ModifierKeys) ||
            e.PropertyName == nameof(HotkeyTriggerConfig.VirtualKey))
        {
            _logger.LogInformation("热键配置属性 {PropertyName} 已变更，重新注册热键", e.PropertyName);
            RegisterHotkey();
        }
    }

    private void OnSettingsHotkeyChanged(object? sender, EventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        _logger.LogInformation("热键配置已更新，重新注册热键");
        RegisterHotkey();
    }

    private void OnHotkeyRegistrationStateChanged(object? sender, HotkeyRegistrationStateChangedEventArgs e)
    {
        if (!_isLoaded || _hotkeyId < 0 || e.HotkeyId != _hotkeyId)
        {
            return;
        }

        Settings.UpdateRegistrationState(e.Succeeded, e.ErrorMessage);
    }

    private void OnHotkeyPressed(object? sender, HotkeyEventArgs e)
    {
        if (!_isLoaded || _hotkeyId < 0)
        {
            return;
        }

        if (e.HotkeyId != _hotkeyId ||
            e.ModifierKeys != _registeredModifierKeys ||
            e.VirtualKey != _registeredVirtualKey)
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        if (_lastTriggeredTick != long.MinValue && nowTick - _lastTriggeredTick < DebounceMilliseconds)
        {
            return;
        }

        _lastTriggeredTick = nowTick;
        Settings.LastTriggered = DateTime.Now;
        _logger.LogInformation("热键 {Hotkey} 按下，触发自动化", Settings.HotkeyDisplay);

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            Trigger();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_isLoaded)
            {
                Trigger();
            }
        });
    }
}
