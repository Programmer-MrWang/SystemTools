using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using System;
using System.ComponentModel;
using SystemTools.Controls;
using SystemTools.Services;

namespace SystemTools.Triggers;

public class HotkeyTriggerSettings : TriggerSettingsControlBase<HotkeyTriggerConfig>
{
    private HotkeyRecorderControl? _recorder;
    private readonly IHotkeyService _hotkeyService;
    private TextBlock? _currentHotkeyText;
    private TextBlock? _statusErrorText;
    private HotkeyTriggerConfig? _subscribedSettings;
    private bool _isSuspendingHotkeys;

    public HotkeyTriggerSettings(IHotkeyService hotkeyService)
    {
        _hotkeyService = hotkeyService;
        BuildUI();
    }

    private void BuildUI()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(10) };

        // 提示
        var tipPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
            Opacity = 0.7
        };

        var tipIcon = new TextBlock
        {
            Text = "\uE946",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.Parse("#666666")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };

        var tipText = new TextBlock
        {
            Text = "点击上方按钮录制自定义热键组合                            \n支持 Ctrl/Alt/Shift/Win + 按键\n或除功能键外 任何单独按键",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#666666")),
            VerticalAlignment = VerticalAlignment.Center
        };

        tipPanel.Children.Add(tipIcon);
        tipPanel.Children.Add(tipText);

        // 热键录制控件容器
        var recorderContainer = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 10),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 2,
                Blur = 8,
                Color = Color.Parse("#20000000")
            })
        };

        var recorderPanel = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };

        var iconText = new TextBlock
        {
            Text = "\uE765",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 20,
            Foreground = new SolidColorBrush(Color.Parse("#666666")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };

        // 热键录制控件
        _recorder = new HotkeyRecorderControl
        {
            Height = 40,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 录制状态指示器
        var statusBorder = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.Parse("#4CAF50")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 0,
                Blur = 4,
                Color = Color.Parse("#404CAF50")
            })
        };

        _recorder.PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(HotkeyRecorderControl.IsRecording))
            {
                statusBorder.Background = _recorder.IsRecording
                    ? new SolidColorBrush(Color.Parse("#FF5722"))
                    : new SolidColorBrush(Color.Parse("#4CAF50"));
            }
        };

        _recorder.RecordingStarted += OnRecordingStarted;
        _recorder.RecordingEnded += OnRecordingEnded;
        _recorder.HotkeyRecorded += OnHotkeyRecorded;

        // 组装 Grid
        recorderPanel.Children.Add(iconText);
        Grid.SetColumn(iconText, 0);

        recorderPanel.Children.Add(_recorder);
        Grid.SetColumn(_recorder, 1);

        recorderPanel.Children.Add(statusBorder);
        Grid.SetColumn(statusBorder, 2);

        recorderContainer.Child = recorderPanel;

        var recorderWrapper = new StackPanel();
        recorderWrapper.Children.Add(recorderContainer);
        recorderWrapper.Children.Add(tipPanel);

        panel.Children.Add(recorderWrapper);

        _currentHotkeyText = new TextBlock
        {
            Text = "当前热键: 未设置",
            Margin = new(0, 5)
        };
        panel.Children.Add(_currentHotkeyText);

        _statusErrorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#D32F2F")),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Thickness(0, 2, 0, 0)
        };
        panel.Children.Add(_statusErrorText);

        Content = panel;
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        AttachSettingsSubscription();
        LoadSettings();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachSettingsSubscription();
        LoadSettings();
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        DetachSettingsSubscription();
        EndRecordingAndResumeHotkeys();
        base.OnDetachedFromLogicalTree(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachSettingsSubscription();
        EndRecordingAndResumeHotkeys();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachSettingsSubscription()
    {
        if (Settings == null || ReferenceEquals(_subscribedSettings, Settings))
        {
            return;
        }

        DetachSettingsSubscription();
        _subscribedSettings = Settings;
        _subscribedSettings.PropertyChanged += OnSettingsPropertyChanged;
    }

    private void DetachSettingsSubscription()
    {
        if (_subscribedSettings == null)
        {
            return;
        }

        _subscribedSettings.PropertyChanged -= OnSettingsPropertyChanged;
        _subscribedSettings = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HotkeyTriggerConfig.IsRegistrationFailed) or
            nameof(HotkeyTriggerConfig.RegistrationError) or
            nameof(HotkeyTriggerConfig.HotkeyDisplay))
        {
            UpdateHotkeyDisplay();
            UpdateRegistrationErrorDisplay();
        }
    }

    private void OnRecordingStarted(object? sender, EventArgs e)
    {
        if (_isSuspendingHotkeys)
        {
            return;
        }

        _isSuspendingHotkeys = true;
        _hotkeyService.SuspendAllHotkeys();
    }

    private void OnRecordingEnded(object? sender, EventArgs e)
    {
        if (!_isSuspendingHotkeys)
        {
            return;
        }

        _isSuspendingHotkeys = false;
        _hotkeyService.ResumeAllHotkeys();
    }

    private void EndRecordingAndResumeHotkeys()
    {
        if (_recorder?.IsRecording == true)
        {
            _recorder.CancelRecording();
        }

        if (_isSuspendingHotkeys)
        {
            _isSuspendingHotkeys = false;
            _hotkeyService.ResumeAllHotkeys();
        }
    }

    private void LoadSettings()
    {
        if (_recorder == null || Settings == null) return;

        // 加载已保存的热键
        if (Settings.ModifierKeys != 0 || Settings.VirtualKey != 0)
        {
            var display = _hotkeyService.GetHotkeyDisplay(Settings.ModifierKeys, Settings.VirtualKey);
            _recorder.SetHotkey(Settings.ModifierKeys, Settings.VirtualKey, display);
        }

        UpdateHotkeyDisplay();
        UpdateRegistrationErrorDisplay();
    }

    private void UpdateHotkeyDisplay()
    {
        if (_currentHotkeyText != null && Settings != null)
        {
            _currentHotkeyText.Text = $"当前热键: {Settings.HotkeyDisplay}";
        }
    }

    private void UpdateRegistrationErrorDisplay()
    {
        if (_statusErrorText == null || Settings == null)
        {
            return;
        }

        var hasError = Settings.IsRegistrationFailed && !string.IsNullOrWhiteSpace(Settings.RegistrationError);
        _statusErrorText.Text = hasError ? Settings.RegistrationError! : string.Empty;
        _statusErrorText.IsVisible = hasError;
    }

    private void OnHotkeyRecorded(object? sender, HotkeyRecordedEventArgs e)
    {
        if (Settings == null) return;

        var display = _hotkeyService.GetHotkeyDisplay(e.ModifierKeys, e.VirtualKey);
        Settings.SetHotkey(e.ModifierKeys, e.VirtualKey, display, forceNotify: true);

        if (_recorder != null)
        {
            _recorder.SetHotkey(e.ModifierKeys, e.VirtualKey, $"已设置: {display}");
        }

        UpdateHotkeyDisplay();
        UpdateRegistrationErrorDisplay();
    }
}
