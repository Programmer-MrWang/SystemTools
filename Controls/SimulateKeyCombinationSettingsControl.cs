using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Controls;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SystemTools.Helpers;
using SystemTools.Settings;
using SystemTools.Shared;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SystemTools.Controls;

public class SimulateKeyCombinationSettingsControl : ActionSettingsControlBase<KeyCombinationSettings>
{
    private const int MinKeyRows = 2;
    private const int MaxKeyRows = 5;
    private const uint WmKeyDown = 0x0100;
    private const uint WmSysKeyDown = 0x0104;

    private readonly StackPanel _keysPanel;
    private readonly Button _addButton;
    private readonly CheckBox _notifyCheckBox;
    private readonly List<KeyCombinationKey> _keySlots = [];
    private bool _isRecording;
    private int? _recordingIndex;
    private LowLevelInputHook? _keyboardHook;
    private int _recordingSessionId;
    private AppBase? _subscribedApp;

    public SimulateKeyCombinationSettingsControl()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(10) };
        panel.Children.Add(new TextBlock
        {
            Text = "设置要同时按下的按键。点击“录入”后按下一个键即可保存。"
        });

        _keysPanel = new StackPanel { Spacing = 8 };
        panel.Children.Add(_keysPanel);

        _addButton = new Button { Content = "添加更多键" };
        _addButton.Click += (_, _) => AddKeySlot();
        panel.Children.Add(_addButton);

        _notifyCheckBox = new CheckBox { Content = "当执行时发出提醒" };
        _notifyCheckBox.IsCheckedChanged += (_, _) => { Settings.NotifyOnExecute = _notifyCheckBox.IsChecked ?? false; };
        panel.Children.Add(_notifyCheckBox);

        Content = panel;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _notifyCheckBox.IsChecked = Settings.NotifyOnExecute;
        _keySlots.Clear();
        _keySlots.AddRange(Settings.Keys);
        NormalizeKeySlots();
        SaveKeys();
        RenderRows();
    }

    private void AddKeySlot()
    {
        if (_keySlots.Count >= MaxKeyRows)
        {
            return;
        }

        _keySlots.Add(new KeyCombinationKey());
        SaveKeys();
        RenderRows();
    }

    private void DeleteKeySlot(int index)
    {
        if (index < MinKeyRows || index >= _keySlots.Count)
        {
            return;
        }

        if (_recordingIndex == index)
        {
            StopRecording();
        }

        _keySlots.RemoveAt(index);
        NormalizeKeySlots();
        SaveKeys();
        RenderRows();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopRecording(renderRows: false);
        base.OnDetachedFromVisualTree(e);
    }

    private void StartRecording(int index)
    {
        if (index < 0 || index >= _keySlots.Count || !this.IsAttachedToVisualTree())
        {
            return;
        }

        StopRecording(renderRows: false);
        var sessionId = Interlocked.Increment(ref _recordingSessionId);
        var hook = LowLevelInputHook.TryInstall(
            WINDOWS_HOOK_ID.WH_KEYBOARD_LL,
            (wParam, lParam) => OnKeyboardHookEvent(sessionId, wParam, lParam),
            out var win32Error);
        if (hook == null)
        {
            GlobalConstants.HostInterfaces.PluginLogger?.LogWarning(
                "安装模拟组合键录制钩子失败，Win32 错误码：{ErrorCode}", win32Error);
            _isRecording = false;
            _recordingIndex = null;
            RenderRows();
            return;
        }

        _keyboardHook = hook;
        _isRecording = true;
        _recordingIndex = index;
        SubscribeAppStopping();
        RenderRows();
    }

    private void StopRecording(bool renderRows = true)
    {
        if (!_isRecording && _recordingIndex == null && _keyboardHook == null)
        {
            return;
        }

        Interlocked.Increment(ref _recordingSessionId);
        _isRecording = false;
        _recordingIndex = null;
        UnsubscribeAppStopping();
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();
        if (renderRows && this.IsAttachedToVisualTree())
        {
            RenderRows();
        }
    }

    private void OnKeyboardHookEvent(int sessionId, WPARAM wParam, LPARAM lParam)
    {
        if (!_isRecording || sessionId != Volatile.Read(ref _recordingSessionId) || lParam == IntPtr.Zero ||
            (wParam != WmKeyDown && wParam != WmSysKeyDown) || _recordingIndex is not { } index)
        {
            return;
        }

        var hookStruct = Marshal.PtrToStructure<Kbdllhookstruct>(lParam);
        if (hookStruct.VkCode <= byte.MaxValue)
        {
            _isRecording = false;
            var keyCode = (byte)hookStruct.VkCode;
            var keyName = GetKeyName(hookStruct.VkCode);
            Dispatcher.UIThread.Post(() => CompleteRecording(sessionId, index, keyCode, keyName));
        }
    }

    private void CompleteRecording(int sessionId, int index, byte keyCode, string keyName)
    {
        if (sessionId != Volatile.Read(ref _recordingSessionId))
        {
            return;
        }

        if (index >= 0 && index < _keySlots.Count)
        {
            _keySlots[index] = new KeyCombinationKey
            {
                KeyCode = keyCode,
                KeyName = keyName
            };
            SaveKeys();
        }

        StopRecording(renderRows: this.IsAttachedToVisualTree());
    }

    private void SubscribeAppStopping()
    {
        if (_subscribedApp != null)
        {
            return;
        }

        if (Avalonia.Application.Current is AppBase app)
        {
            _subscribedApp = app;
            app.AppStopping += OnAppStopping;
        }
    }

    private void UnsubscribeAppStopping()
    {
        var app = Interlocked.Exchange(ref _subscribedApp, null);
        if (app != null)
        {
            app.AppStopping -= OnAppStopping;
        }
    }

    private void OnAppStopping(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            StopRecording(renderRows: false);
            return;
        }

        UnsubscribeAppStopping();
        Interlocked.Increment(ref _recordingSessionId);
        _isRecording = false;
        _recordingIndex = null;
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();
    }

    private void NormalizeKeySlots()
    {
        while (_keySlots.Count < MinKeyRows)
        {
            _keySlots.Add(new KeyCombinationKey());
        }

        if (_keySlots.Count > MaxKeyRows)
        {
            _keySlots.RemoveRange(MaxKeyRows, _keySlots.Count - MaxKeyRows);
        }
    }

    private void SaveKeys()
    {
        Settings.Keys = [.. _keySlots];
    }

    private void RenderRows()
    {
        _keysPanel.Children.Clear();
        for (var i = 0; i < _keySlots.Count; i++)
        {
            var index = i;
            var key = _keySlots[index];
            var row = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8
            };

            row.Children.Add(new TextBlock
            {
                Text = $"按键 {index + 1}",
                Width = 60,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            row.Children.Add(new TextBox
            {
                Text = string.IsNullOrWhiteSpace(key.KeyName) ? string.Empty : $"{key.KeyName} ({key.KeyCode})",
                PlaceholderText = "未录入",
                Width = 180,
                IsReadOnly = true
            });

            var recordButton = new Button
            {
                Content = _recordingIndex == index ? "录入中…" : "录入",
                IsEnabled = !_isRecording || _recordingIndex == index
            };
            recordButton.Click += (_, _) =>
            {
                if (_isRecording && _recordingIndex == index) StopRecording();
                else StartRecording(index);
            };
            row.Children.Add(recordButton);

            if (index >= MinKeyRows)
            {
                var deleteButton = new Button { Content = "删除", IsEnabled = !_isRecording };
                deleteButton.Click += (_, _) => DeleteKeySlot(index);
                row.Children.Add(deleteButton);
            }

            _keysPanel.Children.Add(row);
        }

        _addButton.IsEnabled = _keySlots.Count < MaxKeyRows && !_isRecording;
    }

    private static string GetKeyName(uint vkCode)
    {
        return vkCode switch
        {
            0x10 or 0xA0 or 0xA1 => "Shift",
            0x11 or 0xA2 or 0xA3 => "Ctrl",
            0x12 or 0xA4 or 0xA5 => "Alt",
            0x5B or 0x5C => "Win",
            _ => ((System.Windows.Forms.Keys)vkCode).ToString()
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Kbdllhookstruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }
}