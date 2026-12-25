using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Controls;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SystemTools.Helpers;
using SystemTools.Settings;
using SystemTools.Shared;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SystemTools.Controls;

public class SimulateKeyboardSettingsControl : ActionSettingsControlBase<KeyboardInputSettings>
{
    private const uint WmKeyDown = 0x0100;

    private CheckBox _notifyCheckBox;
    private readonly Button _startButton;
    private readonly Button _stopButton;
    private readonly ListBox _actionsListBox;
    private readonly ComboBox _typeBox;
    private readonly TextBox _keyCodeBox;
    private readonly TextBox _keyNameBox;
    private readonly TextBox _intervalBox;
    private bool _isRecording;
    private LowLevelInputHook? _keyboardHook;
    private int _recordingSessionId;
    private AppBase? _subscribedApp;
    private readonly List<KeyboardAction> _recordedActions = [];
    private readonly Stopwatch _stopwatch = new();
    private long _lastActionTime;

    public SimulateKeyboardSettingsControl()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(10) };
        var buttonPanel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };

        _startButton = new Button { Content = "开始录制键盘输入", Width = 150 };
        _startButton.Click += (_, _) => StartRecording();
        _stopButton = new Button { Content = "结束录制", Width = 100, IsVisible = false };
        _stopButton.Click += (_, _) => StopRecording();
        buttonPanel.Children.Add(_startButton);
        buttonPanel.Children.Add(_stopButton);
        panel.Children.Add(buttonPanel);

        _actionsListBox = new ListBox { Height = 160 };
        _actionsListBox.SelectionChanged += (_, _) => LoadSelectedAction();
        panel.Children.Add(_actionsListBox);

        var editor = new StackPanel { Spacing = 6 };
        _typeBox = new ComboBox { ItemsSource = Enum.GetValues<KeyboardAction.ActionType>(), SelectedIndex = 0, MinWidth = 120 };
        _keyCodeBox = new TextBox { PlaceholderText = "虚拟键码", Width = 90 };
        _keyNameBox = new TextBox { PlaceholderText = "按键名称", Width = 120 };
        _intervalBox = new TextBox { PlaceholderText = "延迟(ms)", Width = 90 };
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock { Text = "操作", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_typeBox);
        row.Children.Add(new TextBlock { Text = "键码", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_keyCodeBox);
        row.Children.Add(new TextBlock { Text = "名称", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_keyNameBox);
        row.Children.Add(new TextBlock { Text = "延迟", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_intervalBox);
        editor.Children.Add(row);

        var editButtons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        AddButton(editButtons, "应用修改", ApplySelectedAction);
        AddButton(editButtons, "新增", AddActionFromEditor);
        AddButton(editButtons, "删除", DeleteSelectedAction);
        editor.Children.Add(editButtons);
        panel.Children.Add(editor);
        _notifyCheckBox = new CheckBox { Content = "当执行时发出提醒" };
        _notifyCheckBox.IsCheckedChanged += (s, e) => { Settings.NotifyOnExecute = _notifyCheckBox.IsChecked ?? false; };
        panel.Children.Add(_notifyCheckBox);

        Content = panel;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _notifyCheckBox.IsChecked = Settings.NotifyOnExecute;
        _recordedActions.Clear();
        if (Settings.Actions.Count > 0)
        {
            _recordedActions.AddRange(Settings.Actions);
        }
        else
        {
            foreach (var key in Settings.Keys)
            {
                var parts = key.Split(':', 2);
                if (byte.TryParse(parts[0], out var keyCode))
                {
                    _recordedActions.Add(new KeyboardAction { KeyCode = keyCode, KeyName = parts.Length > 1 ? parts[1] : keyCode.ToString(), Interval = _recordedActions.Count == 0 ? 0 : 100 });
                }
            }
        }
        SaveActions();
        UpdateListBox();
    }

    private static void AddButton(StackPanel panel, string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopRecording();
        base.OnDetachedFromVisualTree(e);
    }

    private void StartRecording()
    {
        StopRecording(saveActions: false);
        if (!this.IsAttachedToVisualTree())
        {
            return;
        }

        var sessionId = Interlocked.Increment(ref _recordingSessionId);
        var hook = LowLevelInputHook.TryInstall(
            WINDOWS_HOOK_ID.WH_KEYBOARD_LL,
            (wParam, lParam) => OnKeyboardHookEvent(sessionId, wParam, lParam),
            out var win32Error);
        if (hook == null)
        {
            GlobalConstants.HostInterfaces.PluginLogger?.LogWarning(
                "安装模拟键盘录制钩子失败，Win32 错误码：{ErrorCode}", win32Error);
            return;
        }

        _keyboardHook = hook;
        _isRecording = true;
        _recordedActions.Clear();
        _lastActionTime = 0;
        _stopwatch.Restart();
        SubscribeAppStopping();
        UpdateListBox();
        _startButton.IsVisible = false;
        _stopButton.IsVisible = true;
    }

    private void StopRecording(bool saveActions = true)
    {
        if (!_isRecording && _keyboardHook == null)
        {
            return;
        }

        Interlocked.Increment(ref _recordingSessionId);
        _isRecording = false;
        _stopwatch.Stop();
        UnsubscribeAppStopping();
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();
        _startButton.IsVisible = true;
        _stopButton.IsVisible = false;
        if (saveActions)
        {
            SaveActions();
            if (this.IsAttachedToVisualTree())
            {
                UpdateListBox();
            }
        }
    }

    private void OnKeyboardHookEvent(int sessionId, WPARAM wParam, LPARAM lParam)
    {
        if (!_isRecording || sessionId != Volatile.Read(ref _recordingSessionId) || wParam != WmKeyDown || lParam == IntPtr.Zero)
        {
            return;
        }

        var hookStruct = Marshal.PtrToStructure<Kbdllhookstruct>(lParam);
        var currentTime = _stopwatch.ElapsedMilliseconds;
        var interval = _lastActionTime == 0 ? 0 : currentTime - _lastActionTime;
        _lastActionTime = currentTime;
        var keyName = ((System.Windows.Forms.Keys)hookStruct.VkCode).ToString();
        _recordedActions.Add(new KeyboardAction { Type = KeyboardAction.ActionType.Press, KeyCode = (byte)hookStruct.VkCode, KeyName = keyName, Interval = interval });
        Dispatcher.UIThread.Post(() =>
        {
            if (sessionId != Volatile.Read(ref _recordingSessionId) || !this.IsAttachedToVisualTree())
            {
                return;
            }

            SaveActions();
            UpdateListBox();
        });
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
            StopRecording(saveActions: false);
            return;
        }

        UnsubscribeAppStopping();
        Interlocked.Increment(ref _recordingSessionId);
        _isRecording = false;
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();
    }

    private void LoadSelectedAction()
    {
        if (_actionsListBox.SelectedIndex < 0 || _actionsListBox.SelectedIndex >= _recordedActions.Count) return;
        var action = _recordedActions[_actionsListBox.SelectedIndex];
        _typeBox.SelectedItem = action.Type;
        _keyCodeBox.Text = action.KeyCode.ToString();
        _keyNameBox.Text = action.KeyName;
        _intervalBox.Text = action.Interval.ToString();
    }

    private KeyboardAction? ReadEditor()
    {
        if (!byte.TryParse(_keyCodeBox.Text, out var keyCode) || !long.TryParse(_intervalBox.Text, out var interval)) return null;
        return new KeyboardAction { Type = (KeyboardAction.ActionType)(_typeBox.SelectedItem ?? KeyboardAction.ActionType.Press), KeyCode = keyCode, KeyName = string.IsNullOrWhiteSpace(_keyNameBox.Text) ? keyCode.ToString() : _keyNameBox.Text!, Interval = Math.Max(0, interval) };
    }

    private void ApplySelectedAction()
    {
        var action = ReadEditor();
        if (action == null || _actionsListBox.SelectedIndex < 0 || _actionsListBox.SelectedIndex >= _recordedActions.Count) return;
        _recordedActions[_actionsListBox.SelectedIndex] = action;
        SaveActions();
        UpdateListBox();
    }

    private void AddActionFromEditor()
    {
        var action = ReadEditor() ?? new KeyboardAction { Type = KeyboardAction.ActionType.Press, KeyCode = 13, KeyName = "Enter", Interval = 0 };
        _recordedActions.Add(action);
        SaveActions();
        UpdateListBox();
    }

    private void DeleteSelectedAction()
    {
        if (_actionsListBox.SelectedIndex < 0 || _actionsListBox.SelectedIndex >= _recordedActions.Count) return;
        _recordedActions.RemoveAt(_actionsListBox.SelectedIndex);
        SaveActions();
        UpdateListBox();
    }

    private void SaveActions()
    {
        Settings.Actions = [.. _recordedActions];
        Settings.Keys = _recordedActions.ConvertAll(x => $"{x.KeyCode}:{x.KeyName}");
    }

    private void UpdateListBox()
    {
        var items = new List<string>();
        for (var i = 0; i < _recordedActions.Count; i++)
        {
            var a = _recordedActions[i];
            items.Add($"{i + 1}. [{a.Interval}ms] {a.Type} {a.KeyName} ({a.KeyCode})");
        }
        _actionsListBox.ItemsSource = items;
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
