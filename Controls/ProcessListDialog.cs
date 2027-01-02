using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace SystemTools.Controls;

internal static class ProcessListDialog
{
    internal static string GetProcessList()
    {
        var rows = new List<string>();
        var all = Process.GetProcesses();
        try
        {
            foreach (var process in all)
            {
                try { rows.Add($"{process.Id,7}   {process.ProcessName}.exe"); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally { foreach (var process in all) process.Dispose(); }
        return "    PID   进程名" + Environment.NewLine +
            string.Join(Environment.NewLine, rows.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
    }

    internal static async Task ShowAsync(Control source)
    {
        try
        {
            var listing = await Task.Run(GetProcessList);
            if (TopLevel.GetTopLevel(source) is not Window { IsVisible: true } owner) return;
            var text = new TextBox
            {
                Text = listing, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas, monospace"), FontSize = 12
            };
            ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(text, ScrollBarVisibility.Auto);
            var copy = new Button { Content = "复制全部", Margin = new(10) };
            copy.Click += async (_, _) =>
            {
                try
                {
                    if (owner.Clipboard != null) await owner.Clipboard.SetTextAsync(listing);
                }
                catch (Exception ex) { copy.Content = $"复制失败，点击重试（{ex.Message}）"; }
            };
            DockPanel.SetDock(copy, Dock.Top);
            var window = new Window
            {
                Title = "正在运行的进程", Width = 720, Height = 550,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new DockPanel { Children = { copy, text } }
            };
            await window.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            if (TopLevel.GetTopLevel(source) is not Window { IsVisible: true } owner) return;
            var close = new Button { Content = "确定", HorizontalAlignment = HorizontalAlignment.Center };
            var error = new Window
            {
                Title = "获取进程列表失败", Width = 400, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Spacing = 12, Margin = new(16),
                    Children = { new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap }, close }
                }
            };
            close.Click += (_, _) => error.Close();
            try { await error.ShowDialog(owner); }
            catch (InvalidOperationException) { Debug.WriteLine(ex.Message); }
        }
    }
}
