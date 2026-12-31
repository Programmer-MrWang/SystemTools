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

public class SimulateMouseSettingsControl : ActionSettingsControlBase<MouseInputSettings>
{
    private CheckBox _notifyCheckBox;
    private Avalonia.Controls.Button _startButton;
    private Avalonia.Controls.ListBox _actionsListBox;
    private Avalonia.Controls.CheckBox _disableMouseCheckBox;
    private Avalonia.Controls.ComboBox _typeBox;
    private Avalonia.Controls.TextBox _xBox;
    private Avalonia.Controls.TextBox _yBox;
    private Avalonia.Controls.TextBox _scrollBox;
    private Avalonia.Controls.TextBox _intervalBox;
    private Avalonia.Controls.CheckBox _dragEndBox;
    private bool _isRecording;
    private LowLevelInputHook? _mouseHook;
    private LowLevelInputHook? _keyboardHook;
    private int _recordingSessionId;
    private AppBase? _subscribedApp;
    private readonly List<MouseAction> _recordedActions = [];
    private readonly Stopwatch _stopwatch = new();
    private long _lastActionTime = 0;
    private bool _isDragging = false;
    private int _dragStartX = 0;
    private int _dragStartY = 0;
    private MouseAction? _lastDragAction = null;

    public SimulateMouseSettingsControl()
    {
        var panel = new Avalonia.Controls.StackPanel { Spacing = 10, Margin = new(10) };

        panel.Children.Add(new Avalonia.Controls.TextBlock
        {
            Text = "模拟鼠标操作（支持左键/右键/拖动/滚轮）",
            FontWeight = Avalonia.Media.FontWeight.Bold,
            FontSize = 14
        });

        _startButton = new Avalonia.Controls.Button
        {
            Content = "开始录制鼠标行为",
            Width = 200,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
        };
        _startButton.Click += (s, e) => ToggleRecording();

        panel.Children.Add(_startButton);

        _actionsListBox = new Avalonia.Controls.ListBox
        {
            Height = 200,
            Margin = new(0, 10, 0, 0)
        };
        _actionsListBox.SelectionChanged += (s, e) => LoadSelectedAction();
        panel.Children.Add(_actionsListBox);

        var editor = new Avalonia.Controls.StackPanel { Spacing = 6 };
        var row = new Avalonia.Controls.StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        _typeBox = new Avalonia.Controls.ComboBox { ItemsSource = Enum.GetValues<MouseAction.ActionType>(), SelectedIndex = 0, MinWidth = 120 };
        _xBox = new Avalonia.Controls.TextBox { Watermark = "X", Width = 70 };
        _yBox = new Avalonia.Controls.TextBox { Watermark = "Y", Width = 70 };
        _scrollBox = new Avalonia.Controls.TextBox { Watermark = "滚动", Width = 70 };
        _intervalBox = new Avalonia.Controls.TextBox { Watermark = "延迟(ms)", Width = 90 };
        _dragEndBox = new Avalonia.Controls.CheckBox { Content = "拖动结束" };
        row.Children.Add(new Avalonia.Controls.TextBlock { Text = "操作", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_typeBox);
        row.Children.Add(new Avalonia.Controls.TextBlock { Text = "坐标", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_xBox);
        row.Children.Add(_yBox);
        row.Children.Add(new Avalonia.Controls.TextBlock { Text = "滚动", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_scrollBox);
        row.Children.Add(new Avalonia.Controls.TextBlock { Text = "延迟", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        row.Children.Add(_intervalBox);
        row.Children.Add(_dragEndBox);
        editor.Children.Add(row);
        var editButtons = new Avalonia.Controls.StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        AddEditorButton(editButtons, "应用修改", ApplySelectedAction);
        AddEditorButton(editButtons, "新增", AddActionFromEditor);
        AddEditorButton(editButtons, "删除", DeleteSelectedAction);
        editor.Children.Add(editButtons);
        panel.Children.Add(editor);

        _disableMouseCheckBox = new Avalonia.Controls.CheckBox
        {
            Content = "运行期间禁用鼠标",
            Margin = new(0, 10, 0, 0)
        };
        _disableMouseCheckBox.IsCheckedChanged += (s, e) =>
        {
            Settings.DisableMouseDuringExecution = _disableMouseCheckBox.IsChecked ?? false;
        };
        panel.Children.Add(_disableMouseCheckBox);

        _notifyCheckBox = new CheckBox { Content = "当执行时发出提醒" };
        _notifyCheckBox.IsCheckedChanged += (s, e) => { Settings.NotifyOnExecute = _notifyCheckBox.IsChecked ?? false; };
        panel.Children.Add(_notifyCheckBox);

        Content = panel;
    }

    private static void AddEditorButton(Avalonia.Controls.StackPanel panel, string text, Action action)
    {
        var button = new Avalonia.Controls.Button { Content = text };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _notifyCheckBox.IsChecked = Settings.NotifyOnExecute;
        if (Settings.Actions != null)
        {
            _recordedActions.Clear();
            _recordedActions.AddRange(Settings.Actions);
            UpdateListBox();
        }

        _disableMouseCheckBox.IsChecked = Settings.DisableMouseDuringExecution;
    }

    private void ToggleRecording()
    {
        if (!_isRecording)
        {
            StartRecording();
        }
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
        var mouseHook = LowLevelInputHook.TryInstall(
            WINDOWS_HOOK_ID.WH_MOUSE_LL,
            (wParam, lParam) => OnMouseHookEvent(sessionId, wParam, lParam),
            out var mouseError);
        if (mouseHook == null)
        {
            GlobalConstants.HostInterfaces.PluginLogger?.LogWarning(
                "安装模拟鼠标录制钩子失败，Win32 错误码：{ErrorCode}", mouseError);
            return;
        }

        var keyboardHook = LowLevelInputHook.TryInstall(
            WINDOWS_HOOK_ID.WH_KEYBOARD_LL,
            (wParam, lParam) => OnKeyboardHookEvent(sessionId, wParam, lParam),
            out var keyboardError);
        if (keyboardHook == null)
        {
            mouseHook.Dispose();
            GlobalConstants.HostInterfaces.PluginLogger?.LogWarning(
                "安装模拟鼠标录制键盘（Esc）钩子失败，已回滚鼠标钩子，Win32 错误码：{ErrorCode}", keyboardError);
            return;
        }

        _mouseHook = mouseHook;
        _keyboardHook = keyboardHook;
        _isRecording = true;
        _isDragging = false;
        _recordedActions.Clear();
        _lastActionTime = 0;
        _lastDragAction = null;
        _stopwatch.Restart();
        SubscribeAppStopping();
        UpdateListBox();

        _startButton.Content = "正在录制...按下 Esc 停止";
        _startButton.IsEnabled = false;
    }

    private void StopRecording(bool saveActions = true)
    {
        if (!_isRecording && _mouseHook == null && _keyboardHook == null)
        {
            return;
        }

        Interlocked.Increment(ref _recordingSessionId);
        _isRecording = false;
        _isDragging = false;
        _stopwatch.Stop();
        if (_lastDragAction != null)
        {
            _lastDragAction.IsDragEnd = true;
            _lastDragAction = null;
        }

        UnsubscribeAppStopping();
        Interlocked.Exchange(ref _mouseHook, null)?.Dispose();
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();

        _startButton.Content = "开始录制鼠标行为";
        _startButton.IsEnabled = true;

        if (saveActions)
        {
            SaveActions();
            if (this.IsAttachedToVisualTree())
            {
                UpdateListBox();
            }
        }
    }

    private void OnMouseHookEvent(int sessionId, WPARAM wParam, LPARAM lParam)
    {
        if (!_isRecording || sessionId != Volatile.Read(ref _recordingSessionId) || lParam == IntPtr.Zero)
        {
            return;
        }

        var hookStruct = Marshal.PtrToStructure<Msllhookstruct>(lParam);
        var currentTime = _stopwatch.ElapsedMilliseconds;
        var interval = _lastActionTime == 0 ? 0 : currentTime - _lastActionTime;

        switch ((uint)wParam)
        {
            case WM_LBUTTONDOWN:
                _isDragging = true;
                _dragStartX = hookStruct.Pt.X;
                _dragStartY = hookStruct.Pt.Y;
                if (_lastDragAction != null)
                {
                    _lastDragAction.IsDragEnd = true;
                }
                _lastDragAction = null;
                break;

            case WM_LBUTTONUP:
                if (_isDragging && (Math.Abs(hookStruct.Pt.X - _dragStartX) > 5 ||
                                    Math.Abs(hookStruct.Pt.Y - _dragStartY) > 5))
                {
                    AddAction(sessionId, MouseAction.ActionType.DragMove, hookStruct.Pt.X, hookStruct.Pt.Y, 0, interval, true);
                    _lastDragAction = null;
                }
                else
                {
                    AddAction(sessionId, MouseAction.ActionType.LeftClick, hookStruct.Pt.X, hookStruct.Pt.Y, 0, interval);
                }

                _isDragging = false;
                _lastActionTime = currentTime;
                break;

            case WM_RBUTTONDOWN:
                AddAction(sessionId, MouseAction.ActionType.RightClick, hookStruct.Pt.X, hookStruct.Pt.Y, 0, interval);
                _lastActionTime = currentTime;
                break;

            case WM_MBUTTONDOWN:
                AddAction(sessionId, MouseAction.ActionType.MiddleClick, hookStruct.Pt.X, hookStruct.Pt.Y, 0, interval);
                _lastActionTime = currentTime;
                break;

            case WM_MOUSEWHEEL:
                int delta = (short)((hookStruct.MouseData >> 16) & 0xFFFF);
                AddAction(sessionId, MouseAction.ActionType.Scroll, hookStruct.Pt.X, hookStruct.Pt.Y, delta, interval);
                _lastActionTime = currentTime;
                break;

            case WM_MOUSEMOVE:
                if (_isDragging && interval > 50)
                {
                    var action = AddAction(sessionId, MouseAction.ActionType.DragMove, hookStruct.Pt.X, hookStruct.Pt.Y, 0,
                        interval);
                    _lastDragAction = action;
                    _lastActionTime = currentTime;
                }

                break;
        }
    }

    private void OnKeyboardHookEvent(int sessionId, WPARAM wParam, LPARAM lParam)
    {
        if (!_isRecording || sessionId != Volatile.Read(ref _recordingSessionId) || lParam == IntPtr.Zero)
        {
            return;
        }

        var hookStruct = Marshal.PtrToStructure<Kbdllhookstruct>(lParam);
        if (hookStruct.VkCode == VkEscape && wParam == WmKeyDown)
        {
            _isRecording = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (sessionId == Volatile.Read(ref _recordingSessionId))
                {
                    StopRecording();
                }
            });
        }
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
        _isDragging = false;
        Interlocked.Exchange(ref _mouseHook, null)?.Dispose();
        Interlocked.Exchange(ref _keyboardHook, null)?.Dispose();
    }

    private MouseAction AddAction(int sessionId, MouseAction.ActionType type, int x, int y, int scrollDelta, long interval)
    {
        return AddAction(sessionId, type, x, y, scrollDelta, interval, false);
    }

    private MouseAction AddAction(int sessionId, MouseAction.ActionType type, int x, int y, int scrollDelta, long interval,
        bool isDragEnd)
    {
        var action = new MouseAction
        {
            Type = type,
            X = x,
            Y = y,
            ScrollDelta = scrollDelta,
            Interval = interval,
            IsDragEnd = isDragEnd
        };

        _recordedActions.Add(action);
        _lastDragAction = isDragEnd ? null : _lastDragAction;

        Dispatcher.UIThread.Post(() =>
        {
            if (sessionId == Volatile.Read(ref _recordingSessionId) && this.IsAttachedToVisualTree())
            {
                UpdateListBox();
            }
        });

        return action;
    }


    private void LoadSelectedAction()
    {
        if (_actionsListBox.SelectedIndex < 0 || _actionsListBox.SelectedIndex >= _recordedActions.Count) return;
        var action = _recordedActions[_actionsListBox.SelectedIndex];
        _typeBox.SelectedItem = action.Type;
        _xBox.Text = action.X.ToString();
        _yBox.Text = action.Y.ToString();
        _scrollBox.Text = action.ScrollDelta.ToString();
        _intervalBox.Text = action.Interval.ToString();
        _dragEndBox.IsChecked = action.IsDragEnd;
    }

    private MouseAction? ReadEditor()
    {
        if (!int.TryParse(_xBox.Text, out var x) || !int.TryParse(_yBox.Text, out var y) ||
            !int.TryParse(_scrollBox.Text, out var scroll) || !long.TryParse(_intervalBox.Text, out var interval))
        {
            return null;
        }

        return new MouseAction
        {
            Type = (MouseAction.ActionType)(_typeBox.SelectedItem ?? MouseAction.ActionType.LeftClick),
            X = x,
            Y = y,
            ScrollDelta = scroll,
            Interval = Math.Max(0, interval),
            IsDragEnd = _dragEndBox.IsChecked ?? false
        };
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
        _recordedActions.Add(ReadEditor() ?? new MouseAction());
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
    }

    private void UpdateListBox()
    {
        var items = new List<string>();
        for (int i = 0; i < _recordedActions.Count; i++)
        {
            var action = _recordedActions[i];
            string actionText = $"{i + 1}. [{action.Interval}ms] ";

            switch (action.Type)
            {
                case MouseAction.ActionType.LeftClick:
                    actionText += $"左键点击 ({action.X}, {action.Y})";
                    break;
                case MouseAction.ActionType.RightClick:
                    actionText += $"右键点击 ({action.X}, {action.Y})";
                    break;
                case MouseAction.ActionType.MiddleClick:
                    actionText += $"中键点击 ({action.X}, {action.Y})";
                    break;
                case MouseAction.ActionType.Scroll:
                    actionText += $"滚动 {action.ScrollDelta} ({action.X}, {action.Y})";
                    break;
                case MouseAction.ActionType.DragMove:
                    actionText += $"拖动 ({action.X}, {action.Y})" + (action.IsDragEnd ? " [结束]" : "");
                    break;
            }

            items.Add(actionText);
        }

        _actionsListBox.ItemsSource = items;
    }

    private const uint WmKeyDown = 0x0100;
    private const uint VkEscape = 27;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSEMOVE = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct Msllhookstruct
    {
        public Point Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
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
