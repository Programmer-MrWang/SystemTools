using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using SystemTools.Services;

namespace SystemTools.Helpers;

internal static class AiApprovalDialogHelper
{
    public static Task<bool> ConfirmProfileModificationAsync(
        Func<TopLevel?> getTopLevel,
        Func<bool> isDisposed,
        ProfileModificationPreview preview)
    {
        return AiUiOperation.RunAsync(token => ShowProfileModificationDialogAsync(getTopLevel, isDisposed, preview, token),
            preview.CancellationToken);
    }

    public static Task<bool> ConfirmActionExecutionAsync(
        Func<TopLevel?> getTopLevel,
        Func<bool> isDisposed,
        ActionExecutionPreview preview)
    {
        return AiUiOperation.RunAsync(token => ShowActionExecutionDialogAsync(getTopLevel, isDisposed, preview, token),
            preview.CancellationToken);
    }

    private static async Task<bool> ShowAsync(FAContentDialog dialog, TopLevel owner, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        void Closed(object? sender, EventArgs args) => lifetime.Cancel();
        void Hide()
        {
            try { dialog.Hide(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }

        var window = owner as Window;
        if (window != null)
        {
            window.Closing += Closed;
            window.Closed += Closed;
        }
        try
        {
            using var registration = lifetime.Token.Register(() =>
            {
                if (Dispatcher.UIThread.CheckAccess()) Hide();
                else Dispatcher.UIThread.Post(Hide);
            });
            lifetime.Token.ThrowIfCancellationRequested();
            var result = await dialog.ShowAsync(owner).WaitAsync(lifetime.Token);
            return !lifetime.IsCancellationRequested && result == FAContentDialogResult.Primary;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        finally
        {
            if (window != null)
            {
                window.Closing -= Closed;
                window.Closed -= Closed;
            }
        }
    }

    private static async Task<bool> ShowProfileModificationDialogAsync(
        Func<TopLevel?> getTopLevel,
        Func<bool> isDisposed,
        ProfileModificationPreview preview,
        CancellationToken token)
    {
        var topLevel = getTopLevel();
        if (topLevel is null || isDisposed())
        {
            return false;
        }

        var operationText = preview.ScheduledActionDetails + string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Operations.Select(operation =>
                operation.Operation switch
                {
                    "add" => $"ADD {operation.Path}\n  新值：{operation.After}",
                    "remove" => $"REMOVE {operation.Path}\n  原值：{operation.Before}",
                    _ => $"REPLACE {operation.Path}\n  原值：{operation.Before}\n  新值：{operation.After}"
                }));
        var warningText =
            "风险：AI 可能误解指令；课表、时间表或教师信息的错误修改可能立即影响显示、提醒和自动化。保存过程并非事务性，也不保证本次修改可由 .bak 完整撤销。请确认上方路径和值准确后再允许。";
        if (preview.RequiresHostAuthorization)
        {
            warningText +=
                $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }

        var dialog = new FAContentDialog
        {
            Title = "允许 AI 修改 ClassIsland 档案？",
            Content = new StackPanel
            {
                Spacing = 12,
                MaxWidth = 620,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"档案文件：{preview.ProfileFilePath}\n修改说明：{preview.Summary}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 260,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = operationText,
                            FontFamily = new FontFamily("Consolas"),
                            TextWrapping = TextWrapping.NoWrap
                        }
                    },
                    new TextBlock
                    {
                        Text = warningText,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            },
            PrimaryButtonText = "允许并保存",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };

        return await ShowAsync(dialog, topLevel, token) && !isDisposed();
    }

    private static async Task<bool> ShowActionExecutionDialogAsync(
        Func<TopLevel?> getTopLevel,
        Func<bool> isDisposed,
        ActionExecutionPreview preview,
        CancellationToken token)
    {
        var topLevel = getTopLevel();
        if (topLevel is null || isDisposed())
        {
            return false;
        }

        var actionText = string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Items.Select(item =>
                $"{item.Index}. {item.Name}\nID: {item.Id}\n参数: {item.SettingsJson}"));
        var warningText =
            "这些行动可能启动程序、模拟输入、修改文件或系统状态。允许后将按上方顺序立即执行；请确认行动 ID 和参数符合你的要求。";
        if (preview.RequiresHostAuthorization)
        {
            warningText +=
                $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }

        var dialog = new FAContentDialog
        {
            Title = preview.Items.Count == 1
                ? "允许 AI 执行此行动？"
                : $"允许 AI 执行这 {preview.Items.Count} 项行动？",
            Content = new StackPanel
            {
                Spacing = 12,
                MaxWidth = 640,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"执行说明：{preview.Summary}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 320,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = actionText,
                            FontFamily = new FontFamily("Consolas"),
                            TextWrapping = TextWrapping.NoWrap
                        }
                    },
                    new TextBlock
                    {
                        Text = warningText,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            },
            PrimaryButtonText = "允许执行",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };

        return await ShowAsync(dialog, topLevel, token) && !isDisposed();
    }
}
