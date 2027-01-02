using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using SystemTools.Services;
using SystemTools.Settings;
using SystemTools.Views;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.AdvancedShutdown", "高级计时关机", "\uE4D2", false)]
public class AdvancedShutdownAction(ILogger<AdvancedShutdownAction> logger) : ActionBase<AdvancedShutdownSettings>
{
    private readonly ILogger<AdvancedShutdownAction> _logger = logger;
    private static readonly ShutdownCountdown Plan = new(() => Environment.TickCount64);
    private static AdvancedShutdownDialog? _activeDialog;
    private static Window? _floatingWindow;
    private static DispatcherTimer? _timer;
    private static bool _allowMainDialogClose;
    private static bool _allowFloatingWindowClose;

    public static bool CancelPlanOnAppStopping(bool isSessionEnding) => CancelPlan(stopping: true);

    internal static bool CancelPlan(bool stopping = false)
    {
        if (!Plan.Cancel(stopping)) return false;
        if (Dispatcher.UIThread.CheckAccess()) ClosePlanWindows();
        else Dispatcher.UIThread.Post(ClosePlanWindows);
        return true;
    }

    protected override async Task OnInvoke()
    {
        var token = InterruptCancellationToken;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!Plan.Start(Settings?.Minutes ?? 2)) return;
            try
            {
                if (_timer == null)
                {
                    _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                    _timer.Tick += (_, _) =>
                    {
                        if (Plan.TakeDue()) _ = ExecuteShutdownAsync();
                        else if (_activeDialog is { IsVisible: true } window && window.CountdownProgressBar is { } bar)
                            bar.Value = Plan.Read().Progress;
                    };
                    _timer.Start();
                }
                await ShowDialogAsync();
            }
            catch
            {
                CancelPlan();
                throw;
            }
        });
        await base.OnInvoke();
    }

    private static bool IsPlanActive() => Plan.IsActive;

    private static string BuildCountdownText()
    {
        var remaining = Plan.Read().Seconds;
        return $"距离关机还有{remaining / 60}分{remaining % 60:00}秒";
    }

    private async Task ExecuteShutdownAsync()
    {
        try
        {
            ClosePlanWindows();
            var command = ExternalProcess.SystemTool("shutdown.exe", "/s", "/t", "0");
            var result = await ExternalProcess.RunAsync(command, TimeSpan.FromSeconds(15), CancellationToken.None);
            result.EnsureSuccess("关机");
        }
        catch (Exception ex) { _logger.LogError(ex, "执行关机失败。"); }
    }

    private static void ClosePlanWindows()
    {
        if (Plan.IsActive) return;
        _timer?.Stop();
        _timer = null;
        CloseMainDialogProgrammatically();
        CloseFloatingWindowProgrammatically();
    }

    private async Task ShowDialogAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!IsPlanActive())
            {
                return;
            }

            CloseFloatingWindowProgrammatically();
            await ShowStyledDialogAsync();
        });
    }

    private async Task ShowStyledDialogAsync()
    {
        if (_activeDialog is { IsVisible: true })
        {
            _activeDialog.Activate();
            return;
        }

        var dialog = new AdvancedShutdownDialog
        {
            CanResize = false
        };
        _activeDialog = dialog;

        dialog.Closing += (_, e) =>
        {
            if (!_allowMainDialogClose && IsPlanActive())
            {
                e.Cancel = true;
            }
        };

        var textBlock = dialog.CountdownTextBlock ?? throw new InvalidOperationException("CountdownTextBlockElement 未找到");
        var progressBar = dialog.CountdownProgressBar ?? throw new InvalidOperationException("CountdownProgressBarElement 未找到");
        var immediateShutdownButton = dialog.ImmediateShutdownButton ?? throw new InvalidOperationException("ImmediateShutdownButtonElement 未找到");
        var readButton = dialog.ReadButton ?? throw new InvalidOperationException("ReadButtonElement 未找到");
        var cancelPlanButton = dialog.CancelPlanButton ?? throw new InvalidOperationException("CancelPlanButtonElement 未找到");
        var extendButton = dialog.ExtendButton ?? throw new InvalidOperationException("ExtendButtonElement 未找到");

        textBlock.Text = BuildCountdownText();
        progressBar.Value = Plan.Read().Progress;

        var countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        countdownTimer.Tick += (_, _) =>
        {
            textBlock.Text = BuildCountdownText();

            if (!IsPlanActive())
            {
                CloseMainDialogProgrammatically();
            }
        };

        dialog.Closed += (_, _) =>
        {
            countdownTimer.Stop();
            if (ReferenceEquals(_activeDialog, dialog))
            {
                _activeDialog = null;
            }

            if (IsPlanActive())
            {
                ShowOrUpdateFloatingWindow();
            }
        };

        readButton.Click += (_, _) =>
        {
            CloseMainDialogProgrammatically();
            ShowOrUpdateFloatingWindow();
        };

        immediateShutdownButton.Click += async (_, _) =>
        {
            if (ReferenceEquals(_activeDialog, dialog) && Plan.TakeDue(immediate: true))
                await ExecuteShutdownAsync();
        };
        cancelPlanButton.Click += (_, _) => CancelPlan();

        extendButton.Click += async (_, _) =>
        {
            extendButton.IsEnabled = false;
            try
            {
                var minutes = await ShowExtendInputDialogAsync(dialog);
                if (minutes.HasValue && ReferenceEquals(_activeDialog, dialog) && Plan.Extend(minutes.Value))
                    CloseMainDialogProgrammatically();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "无法延长计时关机。"); }
            finally { extendButton.IsEnabled = true; }
        };

        dialog.Show();
        countdownTimer.Start();
        dialog.Activate();
        await Task.CompletedTask;
    }

    private void ShowOrUpdateFloatingWindow()
    {
        if (!IsPlanActive())
        {
            CloseFloatingWindowProgrammatically();
            return;
        }

        if (_floatingWindow is { IsVisible: true })
        {
            return;
        }

        var tipButton = new Button
        {
            Content = BuildCountdownText() + "  点此返回设置",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Avalonia.Media.Brushes.Transparent,
            Foreground = Avalonia.Media.Brushes.White
        };

        tipButton.Click += async (_, _) => await ShowDialogAsync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (!IsPlanActive())
            {
                CloseFloatingWindowProgrammatically();
                return;
            }

            tipButton.Content = BuildCountdownText() + "  点此返回设置";
        };

        var floatWindow = new Window
        {
            Width = 320,
            Height = 56,
            CanResize = false,
            Topmost = true,
            ShowInTaskbar = false,
            WindowDecorations = WindowDecorations.None,
            Background = Brushes.Transparent, 
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 6),
                Background = new SolidColorBrush(Color.FromArgb(210, 20, 20, 20)),
                Opacity = 0.88,
                Child = tipButton
            }
        };

        floatWindow.Opened += (_, _) => PinFloatingWindowTopRight(floatWindow);
        floatWindow.PositionChanged += (_, _) => PinFloatingWindowTopRight(floatWindow);
        floatWindow.Closing += (_, e) =>
        {
            if (!_allowFloatingWindowClose && IsPlanActive())
            {
                e.Cancel = true;
                PinFloatingWindowTopRight(floatWindow);
            }
        };
        floatWindow.Closed += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_floatingWindow, floatWindow))
            {
                _floatingWindow = null;
            }
        };

        _floatingWindow = floatWindow;
        floatWindow.Show();
        timer.Start();
    }

    private static void PinFloatingWindowTopRight(Window window)
    {
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var scaling = Math.Max(0.5, window.RenderScaling);
        var widthDip = window.Bounds.Width > 0 ? window.Bounds.Width : window.Width;
        var marginPx = (int)Math.Round(12 * scaling);
        var widthPx = (int)Math.Round(widthDip * scaling);

        var x = area.X + area.Width - widthPx - marginPx;
        var y = area.Y + marginPx;
        var target = new PixelPoint(Math.Max(area.X, x), Math.Max(area.Y, y));

        if (window.Position != target)
        {
            window.Position = target;
        }
    }

    private static void CloseMainDialogProgrammatically()
    {
        if (_activeDialog is not { } dialog)
        {
            return;
        }

        _allowMainDialogClose = true;
        try { dialog.Close(); }
        finally
        {
            _allowMainDialogClose = false;
            if (ReferenceEquals(_activeDialog, dialog)) _activeDialog = null;
        }
    }

    private static void CloseFloatingWindowProgrammatically()
    {
        if (_floatingWindow is not { } window)
        {
            return;
        }

        _allowFloatingWindowClose = true;
        try { window.Close(); }
        finally
        {
            _allowFloatingWindowClose = false;
            if (ReferenceEquals(_floatingWindow, window)) _floatingWindow = null;
        }
    }

    private static async Task<int?> ShowExtendInputDialogAsync(Window owner)
    {
        var dialog = new ExtendShutdownDialog
        {
            Topmost = true,
            ShowInTaskbar = false
        };

        var previousTopmost = owner.Topmost;
        owner.Topmost = false;
        try
        {
            await dialog.ShowDialog(owner);
            return dialog.ResultMinutes;
        }
        finally
        {
            if (owner.IsVisible)
            {
                owner.Topmost = previousTopmost;
                owner.Activate();
            }
        }
    }
}
