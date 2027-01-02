using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using System;
using System.Threading.Tasks;
using SystemTools.Rules;

namespace SystemTools.Controls;

public class ProcessRunningRuleSettingsControl : RuleSettingsControlBase<ProcessRunningRuleSettings>
{
    private readonly TextBox _processNameBox;

    public ProcessRunningRuleSettingsControl()
    {
        var panel = new StackPanel { Spacing = 6 };

        panel.Children.Add(new TextBlock
        {
            Text = "进程名:",
            FontWeight = FontWeight.Bold
        });

        _processNameBox = new TextBox
        {
            PlaceholderText = "输入进程名（如: notepad）"
        };
        _processNameBox.TextChanged += (_, _) =>
        {
            if (Settings == null) return;
            Settings.ProcessName = _processNameBox.Text ?? string.Empty;
        };
        panel.Children.Add(_processNameBox);

        var viewProcessesButton = new Button
        {
            Content = "查看正在运行的进程",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        viewProcessesButton.Click += async (_, _) => await ShowProcessList();
        panel.Children.Add(viewProcessesButton);

        Content = panel;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (Settings == null) return;
        _processNameBox.Text = Settings.ProcessName;
    }

    private Task ShowProcessList() => ProcessListDialog.ShowAsync(this);
}
