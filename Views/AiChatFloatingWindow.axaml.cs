using System;
using System.Collections.Generic;
// using System.ComponentModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
// using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Shared;
using FluentAvalonia.UI.Controls;
using SystemTools.ConfigHandlers;
using SystemTools.Helpers;
using SystemTools.Models;
using SystemTools.Services;
using SystemTools.Shared;
// using SystemTools.Controls.Glass;

namespace SystemTools.Views;

public partial class AiChatFloatingWindow : Window
{
    private const double BottomTolerance = 12;

    private bool _isDisposed;
    private bool _isAtConversationBottom = true;
    private AiConversation? _displayedConversation;
    private readonly IDisposable _windowStateSubscription;
    /*
    private readonly MainConfigHandler _configHandler;
    private readonly GlassCapture _glassCapture;

    public static readonly DirectProperty<AiChatFloatingWindow, bool> IsLiquidGlassContentVisibleProperty =
        AvaloniaProperty.RegisterDirect<AiChatFloatingWindow, bool>(
            nameof(IsLiquidGlassContentVisible),
            window => window._isLiquidGlassContentVisible);

    public static readonly DirectProperty<AiChatFloatingWindow, bool> IsClassicConversationSurfaceVisibleProperty =
        AvaloniaProperty.RegisterDirect<AiChatFloatingWindow, bool>(
            nameof(IsClassicConversationSurfaceVisible),
            window => window._isClassicConversationSurfaceVisible);

    private bool _isLiquidGlassContentVisible;
    private bool _isClassicConversationSurfaceVisible = true;

    public bool IsLiquidGlassContentVisible
    {
        get => _isLiquidGlassContentVisible;
        private set => SetAndRaise(IsLiquidGlassContentVisibleProperty, ref _isLiquidGlassContentVisible, value);
    }

    public bool IsClassicConversationSurfaceVisible
    {
        get => _isClassicConversationSurfaceVisible;
        private set => SetAndRaise(
            IsClassicConversationSurfaceVisibleProperty,
            ref _isClassicConversationSurfaceVisible,
            value);
    }
    */

    public AiChatFloatingWindow()
        : this(
            IAppHost.GetService<AiConversationStore>(),
            IAppHost.GetService<IOpenAiCompatibleService>(),
            IAppHost.GetService<AiPromptService>(),
            IAppHost.GetService<AiChatOperationGate>(),
            IAppHost.GetService<VoskSpeechService>(),
            IAppHost.GetService<MainConfigHandler>(),
            IAppHost.GetService<SystemToolsNotificationProvider>(),
            IAppHost.GetService<ClassIslandProfileAiService>(),
            /*
            IAppHost.GetService<ClassIslandActionAiService>(),
            IAppHost.GetService<MainWindowBackgroundCaptureService>())
            */
            IAppHost.GetService<ClassIslandActionAiService>())
    {
    }

    public AiChatFloatingWindow(
        AiConversationStore store,
        IOpenAiCompatibleService aiService,
        AiPromptService promptService,
        AiChatOperationGate operationGate,
        VoskSpeechService speechService,
        MainConfigHandler configHandler,
        SystemToolsNotificationProvider notificationProvider,
        ClassIslandProfileAiService profileAiService,
        /*
        ClassIslandActionAiService actionAiService,
        MainWindowBackgroundCaptureService backgroundCaptureService)
        */
        ClassIslandActionAiService actionAiService)
    {
        /*
        _configHandler = configHandler;
        _glassCapture = new GlassCapture(backgroundCaptureService, light =>
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark);
        */
        ViewModel = new AiChatSettingsViewModel(
            store,
            aiService,
            promptService,
            operationGate,
            speechService,
            configHandler,
            notificationProvider,
            profileAiService,
            actionAiService,
            ConfirmProfileModificationAsync,
            ConfirmActionExecutionAsync);
        DataContext = ViewModel;
        InitializeComponent();
        _displayedConversation = ViewModel.SelectedConversation;
        ViewModel.ConversationContentChanged += ViewModel_OnConversationContentChanged;
        /*
        _configHandler.Data.PropertyChanged += Config_OnPropertyChanged;
        ActualThemeVariantChanged += OnThemeChanged;
        ApplyLiquidGlassAppearance();
        */
        _windowStateSubscription = this.GetPropertyChangedObservable(WindowStateProperty).Subscribe(_ =>
        {
            if (WindowState == WindowState.Normal)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                WindowState = WindowState.Normal;
                Activate();
            }, DispatcherPriority.MaxValue);
        });
    }

    public AiChatSettingsViewModel ViewModel { get; }

    public void BringToFront()
    {
        Topmost = true;
        WindowState = WindowState.Normal;
        if (!IsVisible)
        {
            Show();
        }
        Activate();
    }

    /*
    private void OnThemeChanged(object? sender, EventArgs e) => ApplyLiquidGlassAppearance();

    private void Config_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainConfigData.AiConversationFloatingWindowStyle) or
            nameof(MainConfigData.AiConversationLiquidGlass))
            Dispatcher.UIThread.Post(ApplyLiquidGlassAppearance);
    }

    private void ApplyLiquidGlassAppearance()
    {
        if (_isDisposed) return;
        var config = _configHandler.Data;
        var glass = config.AiConversationFloatingWindowStyle == GlassStyle.Optical;
        IsLiquidGlassContentVisible = glass;
        IsClassicConversationSurfaceVisible = !glass;
        var radius = glass ? config.AiConversationLiquidGlass.CornerRadius : 12;
        RootBorder.CornerRadius = new CornerRadius(radius);
        FrostedBackgroundBorder.IsVisible = !glass;
        LiquidGlassSurface.IsVisible = glass;
        LiquidGlassSurface.SetMaterial(ActualThemeVariant != ThemeVariant.Dark, radius);
        if (glass)
            _glassCapture.Configure(this, LiquidGlassSurface, config.AiConversationLiquidGlass, radius, panel: true);
        else
        {
            _glassCapture.Stop();
            RequestedThemeVariant = ThemeVariant.Default;
        }
        var hint = glass ? WindowTransparencyLevel.Transparent : WindowTransparencyLevel.AcrylicBlur;
        if (TransparencyLevelHint.Count != 1 || TransparencyLevelHint[0] != hint)
            TransparencyLevelHint = new[] { hint };
    }
    */

    private async void SendButton_OnClick(object? sender, RoutedEventArgs e)
    {
        await SendCurrentMessageAsync();
    }

    private async void VoiceInputButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsVoiceInputActive &&
            !await SpeechRecognitionDependencyPrompt.EnsureAvailableAsync(this))
        {
            return;
        }

        await ViewModel.ToggleVoiceInputAsync();
        MessageInput.Focus();
        MessageInput.CaretIndex = MessageInput.Text?.Length ?? 0;
    }

    private async void MessageInput_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (await TryPasteBitmapAsync())
            {
                e.Handled = true;
            }

            return;
        }

        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        e.Handled = true;
        await SendCurrentMessageAsync();
    }

    private async void AddAttachmentButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.TryBeginAttachmentUpdate())
        {
            return;
        }

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(
                AiAttachmentService.CreateFilePickerOptions());

            await AddFilesAsync(files.OfType<IStorageFile>().ToArray());
        }
        catch (Exception ex)
        {
            ViewModel.ReportError($"无法添加附件：{ex.Message}");
        }
        finally
        {
            ViewModel.EndAttachmentUpdate();
        }
    }

    private void RemovePendingAttachmentButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: AiAttachment attachment })
        {
            ViewModel.RemovePendingAttachment(attachment);
        }
    }

    private async Task<bool> TryPasteBitmapAsync()
    {
        if (!ViewModel.TryBeginAttachmentUpdate())
        {
            return false;
        }

        try
        {
            var clipboard = Clipboard;
            if (clipboard is null)
            {
                return false;
            }

            // Text keeps the TextBox's normal paste behavior even if another format is also present.
            if (await AvaloniaClipboardCompat.TryGetTextAsync(clipboard) is not null)
            {
                return false;
            }

            using var bitmap = await AvaloniaClipboardCompat.TryGetBitmapAsync(clipboard);
            if (bitmap is null)
            {
                return false;
            }

            if (AiAttachmentService.TryCreatePastedBitmap(
                    bitmap,
                    ViewModel.PendingAttachments.Count,
                    ViewModel.PendingAttachmentBytes,
                    out var attachment,
                    out var error))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ViewModel.AddPendingAttachments([attachment!]);
                    ViewModel.ReportError(string.Empty);
                });
                return true;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ViewModel.ReportError(error!));
            return true;
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                ViewModel.ReportError($"无法粘贴图片：{ex.Message}"));
            return true;
        }
        finally
        {
            ViewModel.EndAttachmentUpdate();
        }
    }

    private async Task AddFilesAsync(IReadOnlyList<IStorageFile> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        var result = await AiAttachmentService.LoadFilesAsync(
            files,
            ViewModel.PendingAttachments.Count,
            ViewModel.PendingAttachmentBytes);
        ViewModel.AddPendingAttachments(result.Accepted);
        ViewModel.ReportError(result.Rejected.Count == 0
            ? string.Empty
            : "以下项目未添加：" + string.Join("；", result.Rejected));
    }

    private void ChatWindow_OnDragEnter(object? sender, DragEventArgs e)
    {
        var files = GetDroppedFiles(e);
        var availableSlots = Math.Max(
            0,
            AiAttachmentService.MaximumAttachmentCount - ViewModel.PendingAttachments.Count);
        var canAccept = AttachmentDropOverlay.ShowForFiles(
            files.Count,
            availableSlots,
            ViewModel.CanModifyAttachments);
        e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void ChatWindow_OnDragLeave(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.Hide();
    }

    private async void ChatWindow_OnDrop(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.Hide();
        var files = GetDroppedFiles(e);
        if (files.Count == 0 || !ViewModel.TryBeginAttachmentUpdate())
        {
            return;
        }

        try
        {
            var result = await AiAttachmentDropService.LoadAndConfirmAsync(
                this,
                files,
                ViewModel.PendingAttachments.Count,
                ViewModel.PendingAttachmentBytes);
            if (result is null)
            {
                return;
            }

            ViewModel.AddPendingAttachments(result.Accepted);
            ViewModel.ReportError(result.Rejected.Count == 0
                ? string.Empty
                : "以下项目未添加：" + string.Join("；", result.Rejected));
        }
        catch (Exception ex)
        {
            ViewModel.ReportError($"无法添加拖入的附件：{ex.Message}");
        }
        finally
        {
            ViewModel.EndAttachmentUpdate();
        }
    }

    private static IReadOnlyList<IStorageFile> GetDroppedFiles(DragEventArgs e)
    {
        return e.Data.GetFiles()?.OfType<IStorageFile>().ToArray() ?? [];
    }

    private async void CopyMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: AiConversationMessage message })
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                            ?? throw new InvalidOperationException("无法访问系统剪贴板");
            await clipboard.SetTextAsync(message.Content);
        }
        catch (Exception ex)
        {
            ViewModel.ReportError($"复制失败：{ex.Message}");
        }
    }

    private async void RetryMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: AiConversationMessage message })
        {
            var generationTask = ViewModel.RetryAssistantMessageAsync(message);
            ScrollToConversationBottom();
            await generationTask;
        }
    }

    private void EditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: AiConversationMessage message })
        {
            ViewModel.BeginEditUserMessage(message);
        }
    }

    private async void ConfirmEditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: AiConversationMessage message })
        {
            var generationTask = ViewModel.CommitEditedUserMessageAsync(message);
            ScrollToConversationBottom();
            await generationTask;
        }
    }

    private void CancelEditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: AiConversationMessage message })
        {
            ViewModel.CancelEditUserMessage(message);
        }
    }

    private async void EditedMessageInput_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Alt) ||
            sender is not TextBox { DataContext: AiConversationMessage message })
        {
            return;
        }

        e.Handled = true;
        var generationTask = ViewModel.CommitEditedUserMessageAsync(message);
        ScrollToConversationBottom();
        await generationTask;
    }

    private void StopButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.StopGeneration();
    }

    private void ReturnToBottomButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ScrollToConversationBottom();
    }

    private void MessageScrollViewer_OnLoaded(object? sender, RoutedEventArgs e)
    {
        ScrollToConversationBottom();
    }

    private void MessageScrollViewer_OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        UpdateConversationBottomState();
    }

    private void WindowTitleBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            e.Source is not Button &&
            (e.Source as Visual)?.FindAncestorOfType<Button>() is null)
        {
            BeginMoveDrag(e);
        }
    }

    private void CloseButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void NewConversationButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.CreateNewConversation();
        ScrollToConversationBottom();
    }

    private async Task SendCurrentMessageAsync()
    {
        var generationTask = ViewModel.SendAsync();
        ScrollToConversationBottom();
        await generationTask;
    }

    private Task<bool> ConfirmProfileModificationAsync(ProfileModificationPreview preview)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return ShowProfileModificationDialogAsync(preview);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await ShowProfileModificationDialogAsync(preview));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private async Task<bool> ShowProfileModificationDialogAsync(ProfileModificationPreview preview)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null || _isDisposed)
        {
            return false;
        }

        var operationText = string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Operations.Select(operation =>
                operation.Operation switch
                {
                    "add" => $"ADD {operation.Path}\n  新值：{operation.After}",
                    "remove" => $"REMOVE {operation.Path}\n  原值：{operation.Before}",
                    _ => $"REPLACE {operation.Path}\n  原值：{operation.Before}\n  新值：{operation.After}"
                }));
        var warningText = "风险：AI 可能误解指令；课表、时间表或教师信息的错误修改可能立即影响显示、提醒和自动化。保存过程并非事务性，也不保证本次修改可由 .bak 完整撤销。请确认上方路径和值准确后再允许。";
        if (preview.RequiresHostAuthorization)
        {
            warningText += $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }

        var dialog = new ContentDialog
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
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 260,
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = operationText,
                            FontFamily = new Avalonia.Media.FontFamily("Consolas"),
                            TextWrapping = Avalonia.Media.TextWrapping.NoWrap
                        }
                    },
                    new TextBlock
                    {
                        Text = warningText,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                }
            },
            PrimaryButtonText = "允许并保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync(topLevel) == ContentDialogResult.Primary;
    }

    private Task<bool> ConfirmActionExecutionAsync(ActionExecutionPreview preview)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return ShowActionExecutionDialogAsync(preview);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await ShowActionExecutionDialogAsync(preview));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private async Task<bool> ShowActionExecutionDialogAsync(ActionExecutionPreview preview)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null || _isDisposed)
        {
            return false;
        }

        var actionText = string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Items.Select(item =>
                $"{item.Index}. {item.Name}\nID: {item.Id}\n参数: {item.SettingsJson}"));
        var warningText = "这些行动可能启动程序、模拟输入、修改文件或系统状态。允许后将按上方顺序立即执行；请确认行动 ID 和参数符合你的要求。";
        if (preview.RequiresHostAuthorization)
        {
            warningText += $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }

        var dialog = new ContentDialog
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
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new ScrollViewer
                    {
                        MaxHeight = 320,
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = actionText,
                            FontFamily = new Avalonia.Media.FontFamily("Consolas"),
                            TextWrapping = Avalonia.Media.TextWrapping.NoWrap
                        }
                    },
                    new TextBlock
                    {
                        Text = warningText,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                }
            },
            PrimaryButtonText = "允许执行",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync(topLevel) == ContentDialogResult.Primary;
    }

    private void ViewModel_OnConversationContentChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(_displayedConversation, ViewModel.SelectedConversation))
        {
            _displayedConversation = ViewModel.SelectedConversation;
            ScrollToConversationBottom();
            return;
        }

        if (_isAtConversationBottom)
        {
            ScrollToConversationBottom();
            return;
        }

        Dispatcher.UIThread.Post(UpdateConversationBottomState, DispatcherPriority.Background);
    }

    private void ScrollToConversationBottom()
    {
        _isAtConversationBottom = true;
        ReturnToBottomButton.IsVisible = false;
        Dispatcher.UIThread.Post(() =>
        {
            MessageScrollViewer.ScrollToEnd();
            UpdateConversationBottomState();
        }, DispatcherPriority.Background);
    }

    private void UpdateConversationBottomState()
    {
        var maximumOffset = Math.Max(
            0,
            MessageScrollViewer.Extent.Height - MessageScrollViewer.Viewport.Height);
        _isAtConversationBottom = maximumOffset <= BottomTolerance ||
                                  MessageScrollViewer.Offset.Y >= maximumOffset - BottomTolerance;
        ReturnToBottomButton.IsVisible = !_isAtConversationBottom;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            /*
            _glassCapture.Stop();
            _configHandler.Data.PropertyChanged -= Config_OnPropertyChanged;
            ActualThemeVariantChanged -= OnThemeChanged;
            */
            ViewModel.ConversationContentChanged -= ViewModel_OnConversationContentChanged;
            ViewModel.StopGeneration();
            ViewModel.Dispose();
            _windowStateSubscription.Dispose();
        }

        base.OnClosed(e);
    }
}
