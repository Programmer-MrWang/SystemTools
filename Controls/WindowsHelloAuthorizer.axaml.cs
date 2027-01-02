using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Labs.Input;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using System;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Services;
using SystemTools.Settings;
using Windows.Security.Credentials.UI;

namespace SystemTools.Controls;

[AuthorizeProviderInfo("systemtools.authProviders.windowsHello", "Windows Hello 验证器", "\uEED5")]
public partial class WindowsHelloAuthorizer : AuthorizeProviderControlBase<WindowsHelloSettings>
{
    private int _verificationRunning;
    private int _isLoaded;
    private int _isSelected;
    private int _selectionGeneration;
    private IDisposable? _selectionSubscription;

    public WindowsHelloAuthorizer()
    {
        InitializeComponent();
    }

    protected override async void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _selectionSubscription?.Dispose();
        _selectionSubscription = null;
        Interlocked.Exchange(ref _isSelected, 0);
        Interlocked.Increment(ref _selectionGeneration);
        Interlocked.Exchange(ref _isLoaded, 1);

        if (IsEditingMode)
        {
            await CheckConfigurationAsync();
        }
        else
        {
            var listBoxItem = this.FindAncestorOfType<ListBoxItem>();
            if (listBoxItem == null)
            {
                Settings.HasError = true;
                Settings.StatusMessage = "无法确定当前认证项，请重新选择 Windows Hello。";
                return;
            }

            _selectionSubscription = listBoxItem.GetObservable(ListBoxItem.IsSelectedProperty)
                .Subscribe(isSelected =>
                {
                    Interlocked.Exchange(ref _isSelected, isSelected ? 1 : 0);
                    var selectionGeneration = Interlocked.Increment(ref _selectionGeneration);
                    if (isSelected && Volatile.Read(ref _isLoaded) != 0)
                    {
                        _ = VerifyAsync(selectionGeneration);
                    }
                });

            // GetObservable normally emits the current value immediately; this also covers custom hosts that do not.
            if (listBoxItem.IsSelected && Volatile.Read(ref _isSelected) == 0)
            {
                Interlocked.Exchange(ref _isSelected, 1);
                var selectionGeneration = Interlocked.Increment(ref _selectionGeneration);
                _ = VerifyAsync(selectionGeneration);
            }
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Exchange(ref _isSelected, 0);
        Interlocked.Increment(ref _selectionGeneration);
        _selectionSubscription?.Dispose();
        _selectionSubscription = null;
        base.OnUnloaded(e);
    }

    private async void OnCheckConfigurationClick(object? sender, RoutedEventArgs e)
    {
        await EnrollAsync();
    }

    private void OnOpenWindowsHelloSettingsClick(object? sender, RoutedEventArgs e)
    {
        WindowsHelloService.OpenWindowsHelloSettings();
    }

    private async void OnVerifyClick(object? sender, RoutedEventArgs e)
    {
        await VerifyAsync(Volatile.Read(ref _selectionGeneration));
    }

    private async Task CheckConfigurationAsync()
    {
        var generation = Volatile.Read(ref _selectionGeneration);
        Settings.Operating = true;
        Settings.HasError = false;
        Settings.StatusMessage = "正在检查 Windows Hello 配置…";

        try
        {
            var support = await WindowsHelloService.CheckSupportAsync();
            if (!IsCurrentLoad(generation))
            {
                return;
            }

            Settings.HasError = !support.IsAvailable;
            Settings.StatusMessage = support.Message;
        }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(generation)) return;
            Settings.HasError = true;
            Settings.StatusMessage = $"检查 Windows Hello 时发生错误：{ex.Message}";
        }
        finally
        {
            if (IsCurrentLoad(generation)) Settings.Operating = false;
        }
    }

    private async Task EnrollAsync()
    {
        if (Interlocked.CompareExchange(ref _verificationRunning, 1, 0) != 0)
        {
            return;
        }

        var generation = Volatile.Read(ref _selectionGeneration);
        Settings.Operating = true;
        Settings.HasError = false;
        Settings.StatusMessage = "正在检查 Windows Hello 配置…";

        try
        {
            var support = await WindowsHelloService.CheckSupportAsync();
            if (!IsCurrentLoad(generation))
            {
                return;
            }

            if (!support.IsAvailable)
            {
                Settings.HasError = true;
                Settings.StatusMessage = support.Message;
                return;
            }

            Settings.StatusMessage = "请在 Windows 安全窗口中完成一次验证…";
            var windowHandle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? 0;
            var result = await WindowsHelloService.RequestVerificationAsync(
                windowHandle,
                "请使用 Windows Hello 验证，以绑定 ClassIsland 认证方式");
            if (!IsCurrentLoad(generation))
            {
                return;
            }

            if (result == UserConsentVerificationResult.Verified)
            {
                Settings.IsConfigured = true;
                Settings.StatusMessage = "Windows Hello 验证器已配置。";
                return;
            }

            Settings.HasError = true;
            Settings.StatusMessage = GetVerificationFailureMessage(result);
        }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(generation)) return;
            Settings.HasError = true;
            Settings.StatusMessage = $"配置 Windows Hello 时发生错误：{ex.Message}";
        }
        finally
        {
            if (IsCurrentLoad(generation)) Settings.Operating = false;
            Interlocked.Exchange(ref _verificationRunning, 0);
        }
    }

    private async Task VerifyAsync(int selectionGeneration)
    {
        if (!IsCurrentSelection(selectionGeneration) ||
            Interlocked.CompareExchange(ref _verificationRunning, 1, 0) != 0) return;

        Settings.Operating = true;
        Settings.HasError = false;
        Settings.StatusMessage = "请在 Windows 安全窗口中完成验证…";
        try
        {
            var support = await WindowsHelloService.CheckSupportAsync();
            if (!IsCurrentSelection(selectionGeneration)) return;
            if (!support.IsAvailable)
            {
                Settings.HasError = true;
                Settings.StatusMessage = support.Message;
                return;
            }

            var windowHandle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? 0;
            var result = await WindowsHelloService.RequestVerificationAsync(
                windowHandle, "请使用 Windows Hello 验证，以继续 ClassIsland 操作");
            if (!IsCurrentSelection(selectionGeneration)) return;
            if (result != UserConsentVerificationResult.Verified)
            {
                Settings.HasError = true;
                Settings.StatusMessage = GetVerificationFailureMessage(result);
                return;
            }

            // The Windows dialog can outlive its original selection or window.
            if (AuthorizeProviderControlBase.CompleteAuthorizeCommand is RoutedCommand command &&
                command.CanExecute(null, this) && IsCurrentSelection(selectionGeneration))
            {
                command.Execute(null, this);
                return;
            }
            Settings.HasError = true;
            Settings.StatusMessage = "Windows Hello 已验证，但认证窗口未能完成放行，请重试。";
        }
        catch (Exception ex)
        {
            if (!IsCurrentSelection(selectionGeneration)) return;
            Settings.HasError = true;
            Settings.StatusMessage = $"调用 Windows Hello 时发生错误：{ex.Message}";
        }
        finally
        {
            Settings.Operating = false;
            Interlocked.Exchange(ref _verificationRunning, 0);
            var current = Volatile.Read(ref _selectionGeneration);
            if (current != selectionGeneration && IsCurrentSelection(current)) _ = VerifyAsync(current);
        }
    }

    private bool IsCurrentLoad(int generation) =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _selectionGeneration) == generation;

    private bool IsCurrentSelection(int selectionGeneration) =>
        Volatile.Read(ref _isLoaded) != 0 &&
        Volatile.Read(ref _isSelected) != 0 &&
        Volatile.Read(ref _selectionGeneration) == selectionGeneration;

    private static string GetVerificationFailureMessage(UserConsentVerificationResult result) => result switch
    {
        UserConsentVerificationResult.Canceled => "已取消 Windows Hello 验证。",
        UserConsentVerificationResult.RetriesExhausted => "验证尝试次数过多，请稍后重试。",
        UserConsentVerificationResult.DeviceBusy => "Windows Hello 设备正忙，请稍后重试。",
        UserConsentVerificationResult.DeviceNotPresent => "Windows Hello 设备当前不可用。",
        UserConsentVerificationResult.DisabledByPolicy => "Windows Hello 已被系统策略禁用。",
        UserConsentVerificationResult.NotConfiguredForUser => "当前用户尚未配置 Windows Hello。",
        _ => "Windows Hello 未能完成验证，请重试。"
    };

    public override bool ValidateAuthorizeSettings() => Settings.IsConfigured;
}
