using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using System;
using System.Threading.Tasks;
using SystemTools.Settings;

namespace SystemTools.Controls;

public class KillProcessSettingsControl : ActionSettingsControlBase<KillProcessSettings>
{
    private TextBox _processNameBox;
    private Button _viewProcessesButton;
    private CheckBox _notifyCheckBox;

    public KillProcessSettingsControl()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new(10) };

        panel.Children.Add(new TextBlock
        {
            Text = "退出进程",
            FontWeight = FontWeight.Bold,
            FontSize = 14
        });

        panel.Children.Add(new TextBlock
        {
            Text = "进程名:",
            Margin = new(0, 5, 0, 0)
        });

        _processNameBox = new TextBox
        {
            PlaceholderText = "输入进程名（如: notepad）"
        };
        panel.Children.Add(_processNameBox);

        var warningPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new(0, 10, 0, 0)
        };

        warningPanel.Children.Add(new TextBlock
        {
            Text = "\uEA39",
            FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
            FontSize = 16,
            Foreground = Brushes.Orange
        });

        warningPanel.Children.Add(new TextBlock
        {
            Text = "警告：请勿终止系统重要进程 如 explorer.exe、System 等",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Orange,
            FontWeight = FontWeight.Medium
        });

        panel.Children.Add(warningPanel);

        _viewProcessesButton = new Button
        {
            Content = "查看正在运行的进程",
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new(0, 10, 0, 0)
        };
        _viewProcessesButton.Click += async (s, e) => await ShowProcessList();
        panel.Children.Add(_viewProcessesButton);        _notifyCheckBox = new CheckBox { Content = "当执行时发出提醒" };
        _notifyCheckBox.IsCheckedChanged += (s, e) => { Settings.NotifyOnExecute = _notifyCheckBox.IsChecked ?? false; };
        panel.Children.Add(_notifyCheckBox);

        

        Content = panel;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _notifyCheckBox.IsChecked = Settings.NotifyOnExecute;
        _processNameBox.Bind(TextBox.TextProperty, new Avalonia.Data.Binding(nameof(Settings.ProcessName))
        {
            Source = Settings
        });
    }

    private Task ShowProcessList() => ProcessListDialog.ShowAsync(this);
}
