using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Controls;
using ClassIsland.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SystemTools.Services;
using SystemTools.Settings;

namespace SystemTools.Controls;

internal sealed record CameraCaptureOption(
    string DeviceName,
    string DisplayName,
    bool IsLegacyPreserved = false);

public class CameraCaptureSettingsControl : ActionSettingsControlBase<CameraCaptureSettings>
{
    private readonly ComboBox _cameraComboBox;
    private readonly TextBox _deviceNameBox;
    private readonly TextBox _folderPathBox;
    private bool _suppressSelectionSync;
    private IReadOnlyList<CameraCaptureOption> _currentOptions = [];

    public CameraCaptureSettingsControl()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(10) };

        panel.Children.Add(new TextBlock
        {
            Text = "选择摄像头:",
            FontWeight = FontWeight.Bold
        });

        var cameraRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6
        };

        _cameraComboBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "选择摄像头（或下方手动输入）",
            ItemTemplate = new FuncDataTemplate<CameraCaptureOption>((option, _) => new TextBlock
            {
                Text = option?.DisplayName ?? string.Empty,
                TextTrimming = TextTrimming.CharacterEllipsis
            })
        };
        _cameraComboBox.SelectionChanged += OnCameraComboBoxSelectionChanged;
        Grid.SetColumn(_cameraComboBox, 0);
        cameraRow.Children.Add(_cameraComboBox);

        var refreshButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new(0),
            Content = new FluentIcon { Glyph = "\uE0B5", FontSize = 14 }
        };
        ToolTip.SetTip(refreshButton, "刷新摄像头列表");
        refreshButton.Click += (_, _) => RefreshCameraList();
        Grid.SetColumn(refreshButton, 1);
        cameraRow.Children.Add(refreshButton);

        panel.Children.Add(cameraRow);

        panel.Children.Add(new TextBlock
        {
            Text = "摄像头设备名:",
            FontWeight = FontWeight.Bold
        });

        _deviceNameBox = new TextBox
        {
            PlaceholderText = "也可手动输入摄像头设备名（兼容旧版配置）"
        };
        _deviceNameBox.TextChanged += OnDeviceNameTextChanged;
        panel.Children.Add(_deviceNameBox);

        panel.Children.Add(new TextBlock
        {
            Text = "保存文件夹:",
            FontWeight = FontWeight.Bold
        });

        _folderPathBox = new TextBox
        {
            PlaceholderText = "点击\"浏览...\"以选择保存文件夹",
            IsReadOnly = true
        };
        panel.Children.Add(_folderPathBox);

        var browseButton = new Button
        {
            Content = "浏览...",
            Width = 100,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(0, 5, 0, 0)
        };
        browseButton.Click += async (_, _) => await BrowseFolder_Click();
        panel.Children.Add(browseButton);

        Content = panel;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();

        _suppressSelectionSync = true;
        try
        {
            _deviceNameBox.Bind(
                TextBox.TextProperty,
                new Binding(nameof(Settings.DeviceName))
                {
                    Source = Settings,
                    Mode = BindingMode.TwoWay
                });

            _folderPathBox.Bind(
                TextBox.TextProperty,
                new Binding(nameof(Settings.SaveFolder))
                {
                    Source = Settings,
                    Mode = BindingMode.TwoWay
                });
        }
        finally
        {
            _suppressSelectionSync = false;
        }

        RefreshCameraList();
    }

    private void RefreshCameraList()
    {
        var currentName = Settings?.DeviceName;
        if (string.IsNullOrEmpty(currentName) && !string.IsNullOrEmpty(_deviceNameBox.Text))
        {
            currentName = _deviceNameBox.Text;
        }

        IReadOnlyList<CameraDeviceInfo> devices;
        try
        {
            devices = CameraDeviceService.EnumerateDirectShowCameras();
        }
        catch (Exception ex)
        {
            var logger = IAppHost.TryGetService<ILogger<CameraCaptureSettingsControl>>();
            logger?.LogWarning(ex, "枚举摄像头列表失败");
            devices = [];
        }

        var (options, selected) = BuildCameraOptions(devices, currentName);
        _suppressSelectionSync = true;
        try
        {
            _currentOptions = options;
            _cameraComboBox.ItemsSource = options;
            _cameraComboBox.SelectedItem = selected;
        }
        finally
        {
            _suppressSelectionSync = false;
        }
    }

    internal static (IReadOnlyList<CameraCaptureOption> Options, CameraCaptureOption? Selected) BuildCameraOptions(
        IReadOnlyList<CameraDeviceInfo> devices,
        string? currentDeviceName)
    {
        var options = new List<CameraCaptureOption>(devices.Count + 1);
        CameraCaptureOption? selected = null;

        foreach (var device in devices)
        {
            var option = new CameraCaptureOption(device.FriendlyName, device.DisplayName);
            options.Add(option);

            if (selected == null &&
                !string.IsNullOrWhiteSpace(currentDeviceName) &&
                string.Equals(device.FriendlyName, currentDeviceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                selected = option;
            }
        }

        if (!string.IsNullOrWhiteSpace(currentDeviceName) && selected == null)
        {
            var preserved = new CameraCaptureOption(
                currentDeviceName,
                $"{currentDeviceName}（当前配置，未检测到）",
                IsLegacyPreserved: true);
            options.Add(preserved);
            selected = preserved;
        }

        return (options, selected);
    }

    private void OnCameraComboBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionSync || _cameraComboBox.SelectedItem is not CameraCaptureOption option)
        {
            return;
        }

        if (option.IsLegacyPreserved)
        {
            return;
        }

        _suppressSelectionSync = true;
        try
        {
            Settings.DeviceName = option.DeviceName;
            _deviceNameBox.Text = option.DeviceName;
        }
        finally
        {
            _suppressSelectionSync = false;
        }
    }

    private void OnDeviceNameTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSelectionSync)
        {
            return;
        }

        var text = _deviceNameBox.Text;
        _suppressSelectionSync = true;
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                _cameraComboBox.SelectedItem = null;
                return;
            }

            var matched = _currentOptions.FirstOrDefault(o =>
                string.Equals(o.DeviceName, text.Trim(), StringComparison.OrdinalIgnoreCase));
            _cameraComboBox.SelectedItem = matched;
        }
        finally
        {
            _suppressSelectionSync = false;
        }
    }

    private async Task BrowseFolder_Click()
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null)
            {
                var logger = IAppHost.TryGetService<ILogger<CameraCaptureSettingsControl>>();
                logger?.LogWarning("无法获取 TopLevel");
                return;
            }

            var options = new FolderPickerOpenOptions
            {
                Title = "选择图片保存文件夹",
                AllowMultiple = false
            };

            var result = await topLevel.StorageProvider.OpenFolderPickerAsync(options);
            if (result != null && result.Count > 0)
            {
                Settings.SaveFolder = result[0].Path.LocalPath;
                _folderPathBox.Text = Settings.SaveFolder;
            }
        }
        catch (Exception ex)
        {
            var logger = IAppHost.TryGetService<ILogger<CameraCaptureSettingsControl>>();
            logger?.LogError(ex, "选择保存文件夹失败");
        }
    }
}
