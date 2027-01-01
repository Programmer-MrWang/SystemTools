using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SystemTools.Helpers;
using SystemTools.Models;
using SystemTools.Services;

namespace SystemTools.Controls;

public partial class AiChatWorkspaceControl : UserControl
{
    private const double BottomTolerance = 12;

    private AiChatSettingsViewModel? _subscribedViewModel;
    private AiConversation? _displayedConversation;
    private bool _isAtConversationBottom = true;

    public AiChatWorkspaceControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private AiChatSettingsViewModel? ViewModel => DataContext as AiChatSettingsViewModel;

    public void ScrollToConversationBottom()
    {
        _isAtConversationBottom = true;
        ReturnToBottomButton.IsVisible = false;
        Dispatcher.UIThread.Post(() =>
        {
            MessageScrollViewer.ScrollToEnd();
            UpdateConversationBottomState();
        }, DispatcherPriority.Background);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncViewModelSubscription();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachViewModel();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        SyncViewModelSubscription();
    }

    private void SyncViewModelSubscription()
    {
        var current = ViewModel;
        if (ReferenceEquals(_subscribedViewModel, current))
        {
            return;
        }

        DetachViewModel();
        if (current is null)
        {
            return;
        }

        _subscribedViewModel = current;
        _displayedConversation = current.SelectedConversation;
        current.ConversationContentChanged += ViewModel_OnConversationContentChanged;
        ScrollToConversationBottom();
    }

    private void DetachViewModel()
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        _subscribedViewModel.ConversationContentChanged -= ViewModel_OnConversationContentChanged;
        _subscribedViewModel = null;
    }

    private async void SendButton_OnClick(object? sender, RoutedEventArgs e)
    {
        await SendCurrentMessageAsync();
    }

    private async void VoiceInputButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        if (!viewModel.IsVoiceInputActive &&
            !await SpeechRecognitionDependencyPrompt.EnsureAvailableAsync(
                TopLevel.GetTopLevel(this)))
        {
            return;
        }

        await viewModel.ToggleVoiceInputAsync();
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
        if (ViewModel is not { } viewModel || !viewModel.TryBeginAttachmentUpdate())
        {
            return;
        }

        try
        {
            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider
                                  ?? throw new InvalidOperationException("无法访问文件选择器");
            var files = await storageProvider.OpenFilePickerAsync(
                AiAttachmentService.CreateFilePickerOptions());
            await AddFilesAsync(viewModel, files.OfType<IStorageFile>().ToArray());
        }
        catch (Exception ex)
        {
            viewModel.ReportError($"无法添加附件：{ex.Message}");
        }
        finally
        {
            viewModel.EndAttachmentUpdate();
        }
    }

    private void RemovePendingAttachmentButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && sender is Button { CommandParameter: AiAttachment attachment })
        {
            viewModel.RemovePendingAttachment(attachment);
        }
    }

    private async Task<bool> TryPasteBitmapAsync()
    {
        if (ViewModel is not { } viewModel || !viewModel.TryBeginAttachmentUpdate())
        {
            return false;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null || await AvaloniaClipboardCompat.TryGetTextAsync(clipboard) is not null)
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
                    viewModel.PendingAttachments.Count,
                    viewModel.PendingAttachmentBytes,
                    out var attachment,
                    out var error))
            {
                viewModel.AddPendingAttachments([attachment!]);
                viewModel.ReportError(string.Empty);
                return true;
            }

            viewModel.ReportError(error!);
            return true;
        }
        catch (Exception ex)
        {
            viewModel.ReportError($"无法粘贴图片：{ex.Message}");
            return true;
        }
        finally
        {
            viewModel.EndAttachmentUpdate();
        }
    }

    private static async Task AddFilesAsync(
        AiChatSettingsViewModel viewModel,
        IReadOnlyList<IStorageFile> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        var result = await AiAttachmentService.LoadFilesAsync(
            files,
            viewModel.PendingAttachments.Count,
            viewModel.PendingAttachmentBytes);
        viewModel.AddPendingAttachments(result.Accepted);
        viewModel.ReportError(result.Rejected.Count == 0
            ? string.Empty
            : "以下项目未添加：" + string.Join("；", result.Rejected));
    }

    private void Workspace_OnDragEnter(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var files = GetDroppedFiles(e);
        var availableSlots = Math.Max(
            0,
            AiAttachmentService.MaximumAttachmentCount - viewModel.PendingAttachments.Count);
        var canAccept = AttachmentDropOverlay.ShowForFiles(
            files.Count,
            availableSlots,
            viewModel.CanModifyAttachments);
        e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void Workspace_OnDragLeave(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.Hide();
    }

    private async void Workspace_OnDrop(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.Hide();
        var files = GetDroppedFiles(e);
        if (ViewModel is not { } viewModel || files.Count == 0 || !viewModel.TryBeginAttachmentUpdate())
        {
            return;
        }

        try
        {
            var topLevel = TopLevel.GetTopLevel(this)
                           ?? throw new InvalidOperationException("无法访问当前窗口");
            var result = await AiAttachmentDropService.LoadAndConfirmAsync(
                topLevel,
                files,
                viewModel.PendingAttachments.Count,
                viewModel.PendingAttachmentBytes);
            if (result is null)
            {
                return;
            }

            viewModel.AddPendingAttachments(result.Accepted);
            viewModel.ReportError(result.Rejected.Count == 0
                ? string.Empty
                : "以下项目未添加：" + string.Join("；", result.Rejected));
        }
        catch (Exception ex)
        {
            viewModel.ReportError($"无法添加拖入的附件：{ex.Message}");
        }
        finally
        {
            viewModel.EndAttachmentUpdate();
        }
    }

    private static IReadOnlyList<IStorageFile> GetDroppedFiles(DragEventArgs e)
    {
        return e.Data.GetFiles()?.OfType<IStorageFile>().ToArray() ?? [];
    }

    private async void CopyMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel ||
            sender is not Button { CommandParameter: AiConversationMessage message })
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
            viewModel.ReportError($"复制失败：{ex.Message}");
        }
    }

    private async void RetryMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Button { CommandParameter: AiConversationMessage message })
        {
            var generationTask = viewModel.RetryAssistantMessageAsync(message);
            ScrollToConversationBottom();
            await generationTask;
        }
    }

    private void EditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Button { CommandParameter: AiConversationMessage message })
        {
            viewModel.BeginEditUserMessage(message);
        }
    }

    private async void ConfirmEditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Button { CommandParameter: AiConversationMessage message })
        {
            var generationTask = viewModel.CommitEditedUserMessageAsync(message);
            ScrollToConversationBottom();
            await generationTask;
        }
    }

    private void CancelEditMessageButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel &&
            sender is Button { CommandParameter: AiConversationMessage message })
        {
            viewModel.CancelEditUserMessage(message);
        }
    }

    private async void EditedMessageInput_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Alt) ||
            ViewModel is not { } viewModel ||
            sender is not TextBox { DataContext: AiConversationMessage message })
        {
            return;
        }

        e.Handled = true;
        var generationTask = viewModel.CommitEditedUserMessageAsync(message);
        ScrollToConversationBottom();
        await generationTask;
    }

    private void StopButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.StopGeneration();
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

    private async Task SendCurrentMessageAsync()
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        var generationTask = viewModel.SendAsync();
        ScrollToConversationBottom();
        await generationTask;
    }

    private void ViewModel_OnConversationContentChanged(object? sender, EventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        if (!ReferenceEquals(_displayedConversation, viewModel.SelectedConversation))
        {
            _displayedConversation = viewModel.SelectedConversation;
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

    private void UpdateConversationBottomState()
    {
        var maximumOffset = Math.Max(
            0,
            MessageScrollViewer.Extent.Height - MessageScrollViewer.Viewport.Height);
        _isAtConversationBottom = maximumOffset <= BottomTolerance ||
                                  MessageScrollViewer.Offset.Y >= maximumOffset - BottomTolerance;
        ReturnToBottomButton.IsVisible = !_isAtConversationBottom;
    }
}
