using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using FluentAvalonia.UI.Controls;
using SystemTools.ConfigHandlers;
using SystemTools.Shared;
using SystemTools.Services;
using ClassIsland.Core.Abstractions;
using ClassIsland.Shared;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Shared.Enums;

namespace SystemTools;

[HidePageTitle]
[SettingsPageInfo("systemtools.settings.main", "主设置", "", "")]
public partial class SystemToolsSettingsPage : SettingsPageBase
{
    public bool IsMainConfigReadOnly => GlobalConstants.MainConfig?.IsReadOnly == true;
    public MainConfigData Config => GlobalConstants.MainConfig!.Data;
    public ObservableCollection<string> AvailableAiModels { get; } = [];
    public IReadOnlyList<SpeechRecognitionDownloadOption> SpeechRecognitionModels =>
        SystemToolsSettingsViewModel.SpeechRecognitionModels;

    public SystemToolsSettingsPage()
    {
        if (GlobalConstants.MainConfig == null)
            GlobalConstants.MainConfig = new MainConfigHandler(GlobalConstants.PluginConfigFolder
                                                               ?? Path.Combine(
                                                                   Environment.GetFolderPath(Environment.SpecialFolder
                                                                       .LocalApplicationData), "ClassIsland", "Plugins",
                                                                   "SystemTools"));

        ViewModel = new SystemToolsSettingsViewModel(GlobalConstants.MainConfig,
            IAppHost.GetService<FloatingWindowService>());
        DataContext = this;
        InitializeComponent();

        // 初始化时更新下载按钮状态与默认摄像头列表
        UpdateDownloadButtonStates();
        ViewModel.RefreshFaceCameras();

        ViewModel.InitializeFeatureItems();

        if (!string.IsNullOrWhiteSpace(Config.AiModel))
        {
            AvailableAiModels.Add(Config.AiModel);
        }
    }

    private bool _isAuthProviderMutationInProgress;
    private bool _isEventsAttached;
    private CancellationTokenSource? _aiRequest;
    private FAContentDialog? _activeAiDialog;
    private int _suppressRestartPromptDepth;

    public SystemToolsSettingsViewModel ViewModel { get; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachEventListeners();
        ViewModel.ActivateVoskWorkerUpdateSync();

        UpdateDownloadButtonStates();
        if (!string.IsNullOrWhiteSpace(Config.AiModel) && !AvailableAiModels.Contains(Config.AiModel))
            AvailableAiModels.Add(Config.AiModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachEventListeners();
        CancelAiRequest();
        ViewModel.DeactivateVoskWorkerUpdateSync();
        ViewModel.IsFeatureDrawerOpen = false;
        ViewModel.FeatureDrawerContent = null;
        ViewModel.DeactivateFloatingWindowSync();
        base.OnDetachedFromVisualTree(e);
    }

    internal void AttachEventListeners()
    {
        if (_isEventsAttached)
        {
            return;
        }

        ViewModel.Settings.RestartPropertyChanged += OnRestartPropertyChanged;
        _isEventsAttached = true;
    }

    internal void DetachEventListeners()
    {
        if (!_isEventsAttached)
        {
            return;
        }

        ViewModel.Settings.RestartPropertyChanged -= OnRestartPropertyChanged;
        _isEventsAttached = false;
    }

    private void UpdateDownloadButtonStates()
    {
        ViewModel.RefreshDownloadButtonStates();
    }

    private void OnRestartPropertyChanged(object? sender, EventArgs e)
    {
        if (!_isEventsAttached || _suppressRestartPromptDepth > 0)
        {
            return;
        }

        RequestRestart();
    }

    private void RunWithoutRestartPrompt(Action mutation)
    {
        _suppressRestartPromptDepth++;
        try
        {
            mutation();
        }
        finally
        {
            _suppressRestartPromptDepth--;
        }
    }


    private void CancelAiRequest()
    {
        _aiRequest?.Cancel();
        try { _activeAiDialog?.Hide(); }
        catch (InvalidOperationException) { }
    }

    private async void AiServiceToggle_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;
        toggle.IsEnabled = false;
        try
        {
            var enabled = toggle.IsChecked == true;
            if (!enabled) CancelAiRequest();
            if (enabled && !await ShowAiServiceAgreementAsync()) return;
            if (!_isEventsAttached) return;
            RunWithoutRestartPrompt(() => Config.EnableAiService = enabled);
            GlobalConstants.MainConfig?.Save();
            RequestRestart();
        }
        catch (Exception ex) { await ShowAiMessageAsync("无法更改 AI 服务设置", ex.Message); }
        finally
        {
            toggle.SetCurrentValue(ToggleSwitch.IsCheckedProperty, Config.EnableAiService);
            toggle.ClearValue(IsEnabledProperty);
        }
    }

    private async void VoiceWakeAiToggle_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggleSwitch)
        {
            return;
        }

        if (toggleSwitch.IsChecked != true)
        {
            Config.EnableVoiceWakeAi = false;
            GlobalConstants.MainConfig?.Save();
            IAppHost.TryGetService<AiVoiceConversationService>()?.ApplyConfig();
            return;
        }

        if (!Config.EnableAiService)
        {
            toggleSwitch.IsChecked = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(Config.AiModel))
        {
            toggleSwitch.IsChecked = false;
            await ShowAiMessageAsync("无法启用语音唤醒", "请先在上方获取并选择一个 AI 模型。");
            return;
        }

        var dependencyCheck = DependencyPaths.CheckSpeechRecognitionDependencies();
        if (!dependencyCheck.IsAvailable)
        {
            toggleSwitch.IsChecked = false;
            await ShowAiMessageAsync("无法启用语音唤醒", dependencyCheck.Message);
            return;
        }

        toggleSwitch.IsEnabled = false;
        try
        {
            Config.EnableVoiceWakeAi = true;
            GlobalConstants.MainConfig?.Save();
            var service = IAppHost.TryGetService<AiVoiceConversationService>();
            if (service == null)
            {
                Config.EnableVoiceWakeAi = false;
                GlobalConstants.MainConfig?.Save();
                toggleSwitch.IsChecked = false;
                await ShowAiMessageAsync("需要重启 ClassIsland", "AI 服务尚未在本次运行中加载，请重启 ClassIsland 后再启用语音唤醒。");
                return;
            }

            service.ApplyConfig();
            if (!service.IsWakeWordEnabled)
            {
                Config.EnableVoiceWakeAi = false;
                GlobalConstants.MainConfig?.Save();
                toggleSwitch.IsChecked = false;
                await ShowAiMessageAsync("无法启用语音唤醒", service.LastError ?? "语音唤醒服务未能启动。");
            }
        }
        finally
        {
            toggleSwitch.IsEnabled = true;
        }
    }

    private void CheckCurrentVoskModelButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        button.Content = "重新检查";
        UpdateCurrentVoskModelText();
        CurrentVoskModelText.IsVisible = true;
    }

    private void UpdateCurrentVoskModelText()
    {
        try
        {
            var modelDirectory = DependencyPaths.FindSpeechRecognitionModelDirectory();
            if (modelDirectory is null)
            {
                CurrentVoskModelText.Text = "未找到可用的语音识别模型。";
            }
            else
            {
                var model = DependencyPaths.GetSpeechRecognitionModelInfo(modelDirectory);
                CurrentVoskModelText.Text = string.IsNullOrWhiteSpace(model?.Name)
                    ? "已找到当前模型，但 copyright.txt 中未提供模型名称。"
                    : $"当前正在使用 {model.Name} 模型";
            }
        }
        catch (Exception ex)
        {
            CurrentVoskModelText.Text = $"检查当前模型失败：{ex.Message}";
        }
    }

    private async Task<bool> ShowAiServiceAgreementAsync()
    {
        var agreementCheckBox = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "我已阅读本协议，自愿承担使用AI带来的不确定风险",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 520
            }
        };
        var dialog = new FAContentDialog
        {
            Title = "AI 服务使用协议",
            Content = new StackPanel
            {
                Spacing = 16,
                MaxWidth = 540,
                Children =
                {
                    new TextBlock
                    {
                        Text = "此“AI 服务”是由SystemTools插件提供的外接 API Key 的AI辅助功能，与ClassIsland软件无关；\n" +
                               "AI的回复和相关服务由对应提供商提供，与本插件及开发者无关；\n" +
                               "使用课表问答或修改功能时，当前档案中的课表、时间表、科目、任课教师及扩展配置会发送给您配置的 AI 服务提供商；\n" +
                               "须知应当正确使用AI，合理规避不确定性风险，明辨AI提供的相关回复。",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    agreementCheckBox
                }
            },
            CloseButtonText = "取消",
            PrimaryButtonText = "确定",
            DefaultButton = FAContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };

        agreementCheckBox.IsCheckedChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = agreementCheckBox.IsChecked == true;

        return await ShowOwnedAiDialogAsync(dialog);
    }

    private async void HttpConsent_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_aiRequest != null) return;
        try { await ConfirmHttpIfNeededAsync(); }
        catch (Exception ex) { await ShowAiMessageAsync("无法确认请求地址", ex.Message); }
    }

    private async Task<bool> ConfirmHttpIfNeededAsync()
    {
        if (!Config.AiHttpConfirmationRequired) return true;
        var shown = AiEndpoint.NormalizeBaseApiUri(Config.AiApiUrl);
        var dialog = new FAContentDialog
        {
            Title = "允许向此地址发送未加密的请求？",
            Content = new TextBlock
            {
                Text = $"{shown.AbsoluteUri}\n\n此地址使用明文 HTTP。网络中的其他人可能读取或改写 API Key、对话、课表档案和附件。建议改用 HTTPS。确认仅适用于当前地址。",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 480
            },
            DefaultButton = FAContentDialogButton.Close,
            CloseButtonText = "取消",
            PrimaryButtonText = "我已了解风险，允许此地址"
        };
        if (!await ShowOwnedAiDialogAsync(dialog) || !_isEventsAttached || !Config.ConfirmHttpEndpoint(shown))
            return false;
        GlobalConstants.MainConfig?.Save();
        return true;
    }

    private async void GetAiModelsButton_OnClick(object? sender, RoutedEventArgs e) =>
        await RunAiRequestAsync(fetchModels: true);

    private async void TestAiConnectionButton_OnClick(object? sender, RoutedEventArgs e) =>
        await RunAiRequestAsync(fetchModels: false);

    private async Task RunAiRequestAsync(bool fetchModels)
    {
        if (_aiRequest != null || _activeAiDialog != null || !_isEventsAttached || !Config.EnableAiService) return;
        using var request = new CancellationTokenSource();
        _aiRequest = request;
        var button = fetchModels ? GetModelsButton : TestModelButton;
        var label = button.Content;
        GetModelsButton.IsEnabled = TestModelButton.IsEnabled = false;
        try
        {
            if (!fetchModels && string.IsNullOrWhiteSpace(Config.AiModel))
            {
                await ShowAiMessageAsync("无法测试连接", "请先选择或手动输入模型 ID。");
                return;
            }
            if (!await ConfirmHttpIfNeededAsync()) return;
            request.Token.ThrowIfCancellationRequested();
            var endpoint = Config.AiApiUrl;
            var selected = Config.AiModel;
            button.Content = fetchModels ? "正在获取…" : "测试中…";
            var service = IAppHost.GetService<IOpenAiCompatibleService>();
            if (fetchModels)
            {
                var models = await service.GetModelsAsync(request.Token);
                if (request.IsCancellationRequested || !_isEventsAttached || endpoint != Config.AiApiUrl) return;
                if (models.Count == 0)
                {
                    await ShowAiMessageAsync("未找到模型", "供应商返回了空的模型列表。");
                    return;
                }
                var current = Config.AiModel;
                AvailableAiModels.Clear();
                foreach (var model in models) AvailableAiModels.Add(model);
                Config.AiModel = current != selected || models.Contains(current, StringComparer.Ordinal) ? current : models[0];
                GlobalConstants.MainConfig?.Save();
                await ShowAiMessageAsync("获取成功", $"已获取 {models.Count} 个可用模型。");
            }
            else
            {
                GlobalConstants.MainConfig?.Save();
                var result = await service.TestConnectionAsync(selected, request.Token);
                if (request.IsCancellationRequested || !_isEventsAttached || endpoint != Config.AiApiUrl) return;
                await ShowAiMessageAsync("连接成功",
                    $"模型：{result.Model}\n耗时：{result.ElapsedMilliseconds} ms\n回复预览：{result.ReplyPreview}");
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                await ShowAiMessageAsync(fetchModels ? "获取模型失败" : "连接失败", ex.Message);
        }
        finally
        {
            button.Content = label;
            GetModelsButton.ClearValue(IsEnabledProperty);
            TestModelButton.ClearValue(IsEnabledProperty);
            _aiRequest = null;
        }
    }

    private Task<bool> ShowAiMessageAsync(string title, string message) =>
        ShowOwnedAiDialogAsync(new FAContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock { Text = message, MaxWidth = 520, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
            },
            PrimaryButtonText = "确定",
            DefaultButton = FAContentDialogButton.Primary
        });

    private async Task<bool> ShowOwnedAiDialogAsync(FAContentDialog dialog)
    {
        if (!_isEventsAttached || _activeAiDialog != null || TopLevel.GetTopLevel(this) is not { } owner) return false;
        _activeAiDialog = dialog;
        try { return await dialog.ShowAsync(owner) == FAContentDialogResult.Primary && _isEventsAttached; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 无法显示设置提示：{ex.GetType().Name}");
            return false;
        }
        finally { _activeAiDialog = null; }
    }

    private async void OnFfmpegToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;

        if (toggle.IsChecked == true)
        {
            if (!ViewModel.CheckFfmpegExists())
            {
                toggle.IsChecked = false;
                await ShowFfmpegNotFoundDialogAsync();
            }
            else
            {
                RunWithoutRestartPrompt(() => ViewModel.Settings.EnableFfmpegFeatures = true);

                // 关闭功能时，允许重新下载（按钮启用状态由文件存在决定）
                UpdateDownloadButtonStates();

                RequestRestart();
            }
        }
        else
        {
            RunWithoutRestartPrompt(() => ViewModel.Settings.EnableFfmpegFeatures = false);

            // 关闭功能时，允许重新下载（按钮启用状态由文件存在决定）
            UpdateDownloadButtonStates();

            RequestRestart();
        }
    }

    private async Task ShowFfmpegNotFoundDialogAsync()
    {
        var dialog = new FAContentDialog
        {
            Title = "提示",
            Content = "请您先下载本插件专用的ffmpeg模块！",
            PrimaryButtonText = "确定",
            DefaultButton = FAContentDialogButton.Primary
        };

        await dialog.ShowAsync();
    }

    private async Task<bool> AuthorizeBeforeAuthProviderMutationAsync(string providerId, string actionDescription)
    {
        var requiredLevel = FaceRecognitionCredentialCleanup.GetRequiredAuthorizeLevelForProvider(
            providerId,
            out _);
        if (requiredLevel == AuthorizeLevel.None)
        {
            return true;
        }

        var managementService = IAppHost.TryGetService<IManagementService>();
        if (managementService == null)
        {
            await ShowErrorDetailDialogAsync($"无法验证权限，已取消{actionDescription}。");
            return false;
        }

        var authorized = await managementService.AuthorizeByLevel(requiredLevel);
        if (!authorized)
        {
            await ShowAiMessageAsync("权限验证未通过", $"未通过 ClassIsland 身份验证，已取消{actionDescription}。");
            return false;
        }

        return true;
    }

    private async void OnFaceRecognitionToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;

        if (_isAuthProviderMutationInProgress)
        {
            toggle.IsChecked = Config.EnableFaceRecognition;
            return;
        }

        if (toggle.IsChecked == true)
        {
            if (!ViewModel.CheckFaceModelsExists())
            {
                SetFaceRecognitionEnabledWithoutRestart(false);
                toggle.IsChecked = false;
                var dialog = new FAContentDialog
                {
                    Title = "提示",
                    Content = "请先下载或导入新版 YuNet + SFace 人脸识别模型及运行时依赖！",
                    PrimaryButtonText = "确定",
                    DefaultButton = FAContentDialogButton.Primary
                };
                await dialog.ShowAsync(TopLevel.GetTopLevel(this));
            }
            else
            {
                SetFaceRecognitionEnabledWithoutRestart(true);
                RequestRestart();
            }
        }
        else
        {
            _isAuthProviderMutationInProgress = true;
            toggle.IsEnabled = false;
            try
            {
                var isServerManaged = IAppHost.TryGetService<IManagementService>()?.IsManagementEnabled == true;
                if (FaceRecognitionCredentialCleanup.HasFaceRecognitionCredentials())
                {
                    var confirmText = isServerManaged
                        ? "当前处于集控模式。关闭本机开关不会修改服务器下发的凭据。ClassIsland 将按当前策略验证身份。确定继续吗？"
                        : "关闭后将移除已保存的本地人脸识别凭据。如果人脸识别是某项凭据的唯一验证方式，该凭据将被清空以避免无法进入设置。确定继续吗？";
                    var confirmDialog = new FAContentDialog
                    {
                        Title = "确认关闭人脸识别验证？",
                        Content = new TextBlock
                        {
                            Text = confirmText,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                            MaxWidth = 520
                        },
                        PrimaryButtonText = isServerManaged ? "确认关闭" : "确认关闭并清理",
                        CloseButtonText = "取消",
                        DefaultButton = FAContentDialogButton.Close
                    };

                    var result = await confirmDialog.ShowAsync(TopLevel.GetTopLevel(this));
                    if (result != FAContentDialogResult.Primary)
                    {
                        toggle.IsChecked = true;
                        return;
                    }
                }

                if (!await AuthorizeBeforeAuthProviderMutationAsync(
                        FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                        "关闭人脸识别验证"))
                {
                    toggle.IsChecked = true;
                    return;
                }

                SetFaceRecognitionEnabledWithoutRestart(false);
                GlobalConstants.MainConfig!.Save();
                FaceRecognitionCredentialCleanup.RemoveFaceRecognitionProviderFromManagementCredentials();
                RequestRestart();
            }
            finally
            {
                _isAuthProviderMutationInProgress = false;
                toggle.IsEnabled = true;
            }
        }
    }

    private void SetFaceRecognitionEnabledWithoutRestart(bool enabled)
    {
        RunWithoutRestartPrompt(() => ViewModel.Settings.EnableFaceRecognition = enabled);
    }

    private async void OnDownloadFaceModelsClick(object? sender, RoutedEventArgs e)
    {
        var success = await ViewModel.DownloadFaceModelsAsync(ShowErrorDetailDialogAsync, ShowMd5ErrorDialogAsync);

        if (success)
        {
            UpdateDownloadButtonStates();
        }
    }

    private async void OnImportFaceModelsClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 FaceModels-v2.zip 人脸识别依赖包",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("ZIP 压缩包") { Patterns = ["*.zip"] }
            ]
        });

        var selected = files?.FirstOrDefault();
        var path = selected?.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var success = await ViewModel.ImportFaceModelsArchiveAsync(path, ShowErrorDetailDialogAsync);
        if (success)
        {
            UpdateDownloadButtonStates();
            await ShowAiMessageAsync("导入成功", "已成功安装新版 YuNet + SFace 人脸识别依赖，可以开启开关并重启 ClassIsland 使用。");
        }
    }

    private async void OnDeleteFaceModelsClick(object? sender, RoutedEventArgs e)
    {
        if (_isAuthProviderMutationInProgress)
        {
            return;
        }

        _isAuthProviderMutationInProgress = true;
        try
        {
            var isServerManaged = IAppHost.TryGetService<IManagementService>()?.IsManagementEnabled == true;
            var confirmText = isServerManaged
                ? "将仅删除人脸识别模型与 OpenCvSharp 运行时（不会影响 FFmpeg、语音识别或主题缓存，也不会修改集控服务器凭据）。若当前凭据包含人脸识别，需通过身份验证。确定继续吗？"
                : "将仅删除人脸识别模型与 OpenCvSharp 运行时（不会影响 FFmpeg、语音识别或主题缓存）。若人脸识别功能当前已开启，也将同步关闭并清理本地人脸凭据。";
            var confirmDialog = new FAContentDialog
            {
                Title = "确认删除人脸识别依赖？",
                Content = new TextBlock
                {
                    Text = confirmText,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    MaxWidth = 520
                },
                PrimaryButtonText = "确认删除",
                CloseButtonText = "取消",
                DefaultButton = FAContentDialogButton.Close
            };

            if (await confirmDialog.ShowAsync(TopLevel.GetTopLevel(this)) != FAContentDialogResult.Primary)
            {
                return;
            }

            if (!await AuthorizeBeforeAuthProviderMutationAsync(
                    FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                    "删除人脸识别依赖"))
            {
                return;
            }

            var (success, requiresRestart) = await ViewModel.DeleteFaceModelsAsync(ShowErrorDetailDialogAsync);
            UpdateDownloadButtonStates();
            if (!success)
            {
                return;
            }

            var needRestart = requiresRestart;
            if (Config.EnableFaceRecognition)
            {
                SetFaceRecognitionEnabledWithoutRestart(false);
                GlobalConstants.MainConfig!.Save();
                FaceRecognitionCredentialCleanup.RemoveFaceRecognitionProviderFromManagementCredentials();
                needRestart = true;
            }

            if (requiresRestart)
            {
                await ShowAiMessageAsync(
                    "部分运行库将在重启后清理",
                    "模型文件已删除；由于部分原生 DLL 已被当前进程加载，已标记在下次启动 ClassIsland 时自动清理。");
            }

            if (needRestart)
            {
                RequestRestart();
            }
        }
        finally
        {
            _isAuthProviderMutationInProgress = false;
        }
    }

    private void OnRefreshFaceCamerasClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.RefreshFaceCameras();
    }

    private void OnCancelDownloadClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.CancelCurrentDownload();
    }

    private async Task ShowErrorDetailDialogAsync(string detail)
    {
        var dialog = new FAContentDialog
        {
            Title = "错误",
            Content = new TextBlock
            {
                Text = detail,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 520
            },
            PrimaryButtonText = "确定",
            DefaultButton = FAContentDialogButton.Primary
        };
        await dialog.ShowAsync(TopLevel.GetTopLevel(this));
    }

    private async void OnWindowsHelloToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (_isAuthProviderMutationInProgress)
        {
            toggle.IsChecked = Config.EnableWindowsHello;
            return;
        }

        _isAuthProviderMutationInProgress = true;
        try
        {
            if (toggle.IsChecked != true)
            {
                toggle.IsEnabled = false;
                var isServerManaged = IAppHost.TryGetService<IManagementService>()?.IsManagementEnabled == true;
                if (FaceRecognitionCredentialCleanup.HasWindowsHelloCredentials())
                {
                    var confirmText = isServerManaged
                        ? "当前处于集控模式。关闭本机开关不会修改服务器下发的凭据。ClassIsland 将按当前策略验证身份。确定继续吗？"
                        : "关闭后将移除已保存的本地 Windows Hello 凭据。如果 Windows Hello 是某项凭据的唯一验证方式，该凭据将被清空以避免无法进入设置。确定继续吗？";
                    var confirmDialog = new FAContentDialog
                    {
                        Title = "确认关闭 Windows Hello 验证器？",
                        Content = new TextBlock
                        {
                            Text = confirmText,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                            MaxWidth = 520
                        },
                        PrimaryButtonText = isServerManaged ? "确认关闭" : "确认关闭并清理",
                        CloseButtonText = "取消",
                        DefaultButton = FAContentDialogButton.Close
                    };

                    var confirmResult = await confirmDialog.ShowAsync(TopLevel.GetTopLevel(this));
                    if (confirmResult != FAContentDialogResult.Primary)
                    {
                        toggle.IsChecked = true;
                        return;
                    }
                }

                if (!await AuthorizeBeforeAuthProviderMutationAsync(
                        FaceRecognitionCredentialCleanup.WindowsHelloProviderId,
                        "关闭 Windows Hello 验证器"))
                {
                    toggle.IsChecked = true;
                    return;
                }

                SetWindowsHelloEnabledWithoutRestart(false);
                GlobalConstants.MainConfig!.Save();
                FaceRecognitionCredentialCleanup.RemoveWindowsHelloProviderFromManagementCredentials();
                RequestRestart();
                return;
            }

            toggle.IsEnabled = false;
            var support = await WindowsHelloService.CheckSupportAsync();
            if (!support.IsAvailable)
            {
                SetWindowsHelloEnabledWithoutRestart(false);
                toggle.IsChecked = false;

                var dialog = new FAContentDialog
                {
                    Title = "无法启用 Windows Hello 验证器",
                    Content = new TextBlock
                    {
                        Text = support.Message,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        MaxWidth = 520
                    },
                    PrimaryButtonText = support.Status is WindowsHelloSupportStatus.FaceNotEnrolled or
                        WindowsHelloSupportStatus.HelloNotConfigured
                        ? "打开系统设置"
                        : "确定",
                    CloseButtonText = support.Status is WindowsHelloSupportStatus.FaceNotEnrolled or
                        WindowsHelloSupportStatus.HelloNotConfigured
                        ? "取消"
                        : null,
                    DefaultButton = FAContentDialogButton.Primary
                };

                var result = await dialog.ShowAsync(TopLevel.GetTopLevel(this));
                if (result == FAContentDialogResult.Primary &&
                    support.Status is WindowsHelloSupportStatus.FaceNotEnrolled or
                        WindowsHelloSupportStatus.HelloNotConfigured)
                {
                    WindowsHelloService.OpenWindowsHelloSettings();
                }
                return;
            }

            SetWindowsHelloEnabledWithoutRestart(true);
            RequestRestart();
        }
        finally
        {
            _isAuthProviderMutationInProgress = false;
            toggle.IsEnabled = true;
        }
    }

    private void SetWindowsHelloEnabledWithoutRestart(bool enabled)
    {
        RunWithoutRestartPrompt(() => ViewModel.Settings.EnableWindowsHello = enabled);
    }

    private async void OnDownloadFfmpegClick(object? sender, RoutedEventArgs e)
    {
        var success = await ViewModel.DownloadFfmpegAsync(ShowErrorDetailDialogAsync, ShowMd5ErrorDialogAsync);

        if (success)
        {
            UpdateDownloadButtonStates();
        }
    }

    private async Task ShowMd5ErrorDialogAsync()
    {
        var dialog = new FAContentDialog
        {
            Title = "错误",
            Content = "下载文件 SHA-256 校验失败，请重新下载。",
            PrimaryButtonText = "确定",
            DefaultButton = FAContentDialogButton.Primary
        };
        await dialog.ShowAsync();
    }

    private void OnManageFeaturesClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.UpdateFeatureSearchResults(null);
        ViewModel.FeatureDrawerContent = new object();
        ViewModel.IsFeatureDrawerOpen = true;
    }

    private void OnFeatureSearchTextBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox textBox)
        {
            return;
        }

        ViewModel.UpdateFeatureSearchResults(textBox.Text);
    }

    private void OnOpenMoreFeaturesClick(object? sender, RoutedEventArgs e)
    {
        IAppHost.GetService<IUriNavigationService>()
            .NavigateWrapped(new Uri("classisland://app/settings/systemtools.settings.more?ci_keepHistory=true"));
    }

    private void OnCloseDrawerClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.IsFeatureDrawerOpen = false;
    }

    private void OnSaveFromDrawerClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.SaveFeatureSettings();
        ViewModel.IsFeatureDrawerOpen = false;
        RequestRestart();
    }


    private async void OnSpeechRecognitionModelActionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsSelectedSpeechRecognitionModelInstalled())
        {
            var selectedModel = ViewModel.SelectedSpeechRecognitionModel;
            if (selectedModel is not null && !await ConfirmSpeechRecognitionModelDeleteAsync(selectedModel))
            {
                return;
            }

            await ViewModel.DeleteSelectedSpeechRecognitionModelAsync(ShowErrorDetailDialogAsync);
        }
        else
        {
            var selectedModel = ViewModel.SelectedSpeechRecognitionModel;
            if (selectedModel is not null && !await ConfirmSpeechRecognitionModelDownloadAsync(selectedModel))
            {
                return;
            }

            await ViewModel.DownloadSpeechRecognitionModelAsync(ShowErrorDetailDialogAsync, ShowMd5ErrorDialogAsync);
        }

        UpdateDownloadButtonStates();
        if (CurrentVoskModelText.IsVisible)
        {
            UpdateCurrentVoskModelText();
        }
    }

    private async Task<bool> ConfirmSpeechRecognitionModelDeleteAsync(SpeechRecognitionDownloadOption model)
    {
        var hint = Config.EnableVoiceWakeAi
            ? $"确定删除语音识别模型「{model.DisplayName}」吗？删除前将自动停止语音服务；若删除后无其他可用模型，语音唤醒 AI 开关也将同步关闭。"
            : $"确定删除语音识别模型「{model.DisplayName}」吗？删除前将自动停止正在运行的语音识别服务。";

        var dialog = new FAContentDialog
        {
            Title = "确认删除语音识别模型？",
            Content = new TextBlock
            {
                Text = hint,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 520
            },
            PrimaryButtonText = "确认删除",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };

        var owner = TopLevel.GetTopLevel(this);
        var result = owner is null
            ? await dialog.ShowAsync()
            : await dialog.ShowAsync(owner);
        return result == FAContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmSpeechRecognitionModelDownloadAsync(SpeechRecognitionDownloadOption model)
    {
        var warning = model.ModelName switch
        {
            "vosk-model-en-us" or "vosk-model-cn" =>
                "使用此模型会占用大量内存与性能。推荐使用 SenseVoiceSmall ONNX (INT8 Quantized) 模型，高准确率同时实现低占用。",
            "vosk-model-small-en-us" =>
                "此模型仅支持英文识别且准确率有限。推荐使用 SenseVoiceSmall ONNX (INT8 Quantized) 兼顾准确率、性能与中英识别。",
            "vosk-model-small-cn" =>
                "此模型准确率十分受限。建议选择 SenseVoiceSmall ONNX (INT8 Quantized) 在极高准确率同时实现低内存占用。",
            _ => null
        };

        if (warning is null)
        {
            return true;
        }

        var dialog = new FAContentDialog
        {
            Title = "语音识别模型提示",
            Content = new TextBlock
            {
                Text = warning,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 560
            },
            PrimaryButtonText = "继续下载",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Close
        };

        var owner = TopLevel.GetTopLevel(this);
        var result = owner is null
            ? await dialog.ShowAsync()
            : await dialog.ShowAsync(owner);
        return result == FAContentDialogResult.Primary;
    }

    private async void OnDownloadVoskWorkerClick(object? sender, RoutedEventArgs e)
    {
        await ViewModel.DownloadVoskWorkerAsync(ShowErrorDetailDialogAsync, ShowMd5ErrorDialogAsync);
        UpdateDownloadButtonStates();
    }
}
