using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared;
using FluentAvalonia.UI.Controls;
using SystemTools.ConfigHandlers;
using SystemTools.Helpers;
using SystemTools.Models;
using SystemTools.Services;
using SystemTools.Shared;

namespace SystemTools;

[HidePageTitle]
[SettingsPageInfo("systemtools.settings.aiChat", "AI 对话", "\uEFFF", "\uEFFF")]
public partial class AiChatSettingsPage : SettingsPageBase
{
    private bool _isDisposed;

    public AiChatSettingsPage()
    {
        if (GlobalConstants.MainConfig is null)
        {
            GlobalConstants.MainConfig = new MainConfigHandler(GlobalConstants.PluginConfigFolder
                                                               ?? Path.Combine(
                                                                   Environment.GetFolderPath(Environment.SpecialFolder
                                                                       .LocalApplicationData),
                                                                   "ClassIsland",
                                                                   "Plugins",
                                                                   "SystemTools"));
        }

        ViewModel = CreateViewModel();
        DataContext = ViewModel;
        InitializeComponent();
    }

    public AiChatSettingsViewModel ViewModel { get; private set; }

    private void ToggleHistoryButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.IsHistoryOpen = !ViewModel.IsHistoryOpen;
    }

    private void NewConversationButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.CreateNewConversation();
        ChatWorkspace.ScrollToConversationBottom();
    }

    private async void DeleteConversationButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: AiConversation conversation })
        {
            return;
        }

        var dialog = new FAContentDialog
        {
            Title = "删除对话",
            Content = $"确定要删除“{conversation.Title}”吗？此操作无法撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };

        var current = ViewModel;
        if (_isDisposed || TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var result = await dialog.ShowAsync(owner);
            if (result == FAContentDialogResult.Primary && !_isDisposed && ReferenceEquals(current, ViewModel))
                await current.DeleteConversationAsync(conversation);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isDisposed && ReferenceEquals(current, ViewModel)) current.ReportError($"无法删除对话：{ex.Message}");
        }
    }

    private void ConversationTitle_OnLostFocus(object? sender, RoutedEventArgs e)
    {
        ViewModel.SaveConversationTitle();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_isDisposed)
        {
            return;
        }

        ViewModel.StopGeneration();
        ViewModel.Dispose();
        _isDisposed = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_isDisposed)
        {
            return;
        }

        ViewModel = CreateViewModel();
        DataContext = ViewModel;
        _isDisposed = false;
        ChatWorkspace.ScrollToConversationBottom();
    }

    private AiChatSettingsViewModel CreateViewModel()
    {
        return new AiChatSettingsViewModel(
            IAppHost.GetService<AiConversationStore>(),
            IAppHost.GetService<IOpenAiCompatibleService>(),
            IAppHost.GetService<AiPromptService>(),
            IAppHost.GetService<AiChatOperationGate>(),
            IAppHost.GetService<VoskSpeechService>(),
            GlobalConstants.MainConfig!,
            IAppHost.GetService<SystemToolsNotificationProvider>(),
            IAppHost.GetService<ClassIslandProfileAiService>(),
            IAppHost.GetService<ClassIslandActionAiService>(),
            preview => AiApprovalDialogHelper.ConfirmProfileModificationAsync(
                () => TopLevel.GetTopLevel(this),
                () => _isDisposed,
                preview),
            preview => AiApprovalDialogHelper.ConfirmActionExecutionAsync(
                () => TopLevel.GetTopLevel(this),
                () => _isDisposed,
                preview));
    }
}
