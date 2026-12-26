using System;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SystemTools.Triggers;

public partial class HotkeyTriggerConfig : ObservableRecipient
{
    public event EventHandler? HotkeyChanged;

    internal bool IsBatchUpdating { get; private set; }

    [JsonIgnore] public DateTime LastTriggered { get; set; } = DateTime.MinValue;

    /// <summary>
    /// 热键修饰键（Ctrl/Alt/Shift/Win）
    /// </summary>
    [ObservableProperty] private int _modifierKeys = 0; // Keys.Control | Keys.Alt 等

    /// <summary>
    /// 热键虚拟键码
    /// </summary>
    [ObservableProperty] private uint _virtualKey = 0x78; // 默认 F9

    /// <summary>
    /// 热键显示文本（如 "Ctrl+Alt+F9"）
    /// </summary>
    [ObservableProperty] private string _hotkeyDisplay = "F9";

    [JsonIgnore] [ObservableProperty] private bool _isRegistrationFailed;

    [JsonIgnore] [ObservableProperty] private string? _registrationError;

    /// <summary>
    /// 原子更新修饰键、虚拟键码与显示文本，避免分步写入触发中间组合键冲突
    /// </summary>
    public void SetHotkey(int modifierKeys, uint virtualKey, string hotkeyDisplay, bool forceNotify = false)
    {
        var keyChanged = ModifierKeys != modifierKeys || VirtualKey != virtualKey;
        var wasFailed = IsRegistrationFailed;

        IsBatchUpdating = true;
        try
        {
            ModifierKeys = modifierKeys;
            VirtualKey = virtualKey;
            HotkeyDisplay = hotkeyDisplay;
            UpdateRegistrationState(succeeded: true, errorMessage: null);
        }
        finally
        {
            IsBatchUpdating = false;
        }

        if (keyChanged || forceNotify || wasFailed)
        {
            HotkeyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void UpdateRegistrationState(bool succeeded, string? errorMessage)
    {
        IsRegistrationFailed = !succeeded;
        RegistrationError = succeeded ? null : errorMessage;
    }
}