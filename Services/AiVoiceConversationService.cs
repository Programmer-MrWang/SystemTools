using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.SpeechService;
using ClassIsland.Core.Assists;
using Microsoft.Extensions.Logging;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SystemTools.ConfigHandlers;
using SystemTools.Models;
using SystemTools.Shared;
using SystemTools.Views;

namespace SystemTools.Services;

/// <summary>
/// Continuous voice conversation controller. AI replies are broadcast through
/// ClassIsland's configured speech service before the next listening turn starts.
/// </summary>
public sealed class AiVoiceConversationService(
    KeywordSpeechService keywordSpeechService,
    VoskSpeechService speechService,
    IOpenAiCompatibleService aiService,
    AiPromptService promptService,
    AiConversationStore conversationStore,
    AiChatOperationGate operationGate,
    SystemToolsNotificationProvider notificationProvider,
    ClassIslandProfileAiService profileAiService,
    ClassIslandActionAiService actionAiService,
    MainConfigHandler configHandler,
    ClassIslandSettingsService classIslandSettingsService,
    MainWindowAreaService mainWindowAreaService,
    // MainWindowBackgroundCaptureService backgroundCaptureService,
    MainWindowTextOcclusionService mainWindowTextOcclusionService,
    IHotkeyService hotkeyService,
    ILogger<AiVoiceConversationService> logger,
    ISpeechService classIslandSpeechService,
    IAudioService audioService) : IDisposable
{
    private const uint EscapeVirtualKey = 0x1B;
    private const string SystemSpeechProviderId = "classisland.speech.system";
    private const string DebugAutomaticRequest = "把今天最后一节课改成自习";
    private const double EstimatedSpeechCharactersPerSecond = 3.0;
    private const int MaxConsecutiveEmptyTurns = 3;
    private const int MaxErrorDetailLength = 120;
    private static readonly TimeSpan SilenceDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NoSpeechTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxTurnDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ErrorDisplayDuration = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ExitNoticeDisplayDuration = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan WakeWordDebounceDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OverlayExitTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SpeechPlaybackIdleThreshold = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SpeechPlaybackStartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SpeechPlaybackTotalTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EstimatedSpeechStartupOverhead = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan DebugAutomaticRequestDelayAfterModelLoad = TimeSpan.FromSeconds(1);
    private const double DefaultMainWindowCornerRadius = 8.0;
    private static readonly byte[] WakeChimeWavBytes = BuildWakeChimeWavBytes();
    private readonly object _syncRoot = new();
    private readonly object _wakeLock = new();
    private volatile IDisposable? _wakeRegistration;
    private CancellationTokenSource? _conversationCancellation;
    private Task? _conversationTask;
    private CancellationTokenSource? _wakeWordDebounceCts;
    private RefCounted<AudioPlaybackDevice>.Lease? _audioPlaybackLease;
    private AiVoiceConversationOverlayWindow? _overlay;
    private int _conversationRunning;
    private bool _started;
    private volatile bool _disposed;

    public bool IsWakeWordEnabled => _wakeRegistration is not null && configHandler.Data.EnableVoiceWakeAi;
    public string? LastError { get; private set; }

    public void Start()
    {
        lock (_wakeLock) StartCore();
    }

    private void StartCore()
    {
        if (_started || _disposed)
        {
            return;
        }

        _started = true;
        configHandler.Data.PropertyChanged += OnConfigPropertyChanged;
        ApplyConfig();
    }

    public void ApplyConfig()
    {
        lock (_wakeLock) ApplyConfigCore();
    }

    private void ApplyConfigCore()
    {
        if (_disposed || !_started)
        {
            return;
        }

        var config = configHandler.Data;
        if (!config.EnableVoiceWakeAi)
        {
            StopConversation();
            UnregisterWakeWord();
            LastError = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(config.AiModel))
        {
            LastError = "请先选择 AI 模型。";
            config.EnableVoiceWakeAi = false;
            configHandler.Save();
            UnregisterWakeWord();
            return;
        }

        var dependencyCheck = DependencyPaths.CheckSpeechRecognitionDependencies();
        if (!dependencyCheck.IsAvailable)
        {
            LastError = dependencyCheck.Message;
            config.EnableVoiceWakeAi = false;
            configHandler.Save();
            UnregisterWakeWord();
            logger.LogWarning("语音唤醒 AI 已关闭：{Reason}", LastError);
            return;
        }

        LastError = null;
        UnregisterWakeWord();
        var keyword = string.IsNullOrWhiteSpace(config.AiWakeWord) ? "你好ci" : config.AiWakeWord;
        var threshold = Math.Clamp(
            double.IsFinite(config.AiWakeWordConfidenceThreshold) ? config.AiWakeWordConfidenceThreshold : 0.2,
            0.1,
            0.9);
        _wakeRegistration = keywordSpeechService.RegisterWakeWord(keyword, threshold, OnWakeWordMatched);
        logger.LogInformation("语音唤醒 AI 已启用，唤醒词：{WakeWord}（阈值 {Threshold:F2}）", keyword, threshold);
    }

    private void OnConfigPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainConfigData.EnableVoiceWakeAi) or nameof(MainConfigData.AiModel))
        {
            CancelWakeWordDebounce();
            Dispatcher.UIThread.Post(ApplyConfig);
        }
        else if (e.PropertyName is nameof(MainConfigData.AiWakeWord) or
                 nameof(MainConfigData.AiWakeWordConfidenceThreshold))
        {
            ScheduleDebouncedApplyConfig();
        }

        /*
        if (e.PropertyName is nameof(MainConfigData.AiConversationFloatingWindowStyle) or
            nameof(MainConfigData.AiConversationLiquidGlass) or
            nameof(MainConfigData.AiConversationApprovalButtonGlass))
        {
            Dispatcher.UIThread.Post(() =>
            {
                var overlay = _overlay;
                if (overlay is null)
                {
                    return;
                }

                overlay.UpdateLiquidGlassAppearance(
                    configHandler.Data.AiConversationFloatingWindowStyle,
                    configHandler.Data.AiConversationApprovalButtonGlass,
                    configHandler.Data.AiConversationLiquidGlass);
            });
        }
        */
    }

    private static async Task PlayEntranceAndCompleteAsync(
        AiVoiceConversationOverlayWindow overlay,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            await overlay.PlayEntranceAsync();
            completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private void OnWakeWordMatched(IDisposable keywordSuspension)
    {
        if (TryStartConversation(keywordSuspension, allowWhenDisabled: false) &&
            configHandler.Data.EnableAiWakeTone)
        {
            PlayWakeChimeBestEffort();
        }
    }

    private void PlayWakeChimeBestEffort()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var stream = new MemoryStream(WakeChimeWavBytes, writable: false);
                await audioService.PlayAudioAsync(stream, 0.85f).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "播放语音唤醒提示音失败");
            }
        });
    }

    internal static byte[] BuildWakeChimeWavBytes()
    {
        const int sampleRate = 16000;
        const int totalMs = 220;
        const int sampleCount = sampleRate * totalMs / 1000;
        const int dataLength = sampleCount * sizeof(short);
        var wav = new byte[44 + dataLength];

        using var ms = new MemoryStream(wav);
        using var writer = new BinaryWriter(ms);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16); // PCM chunk size
        writer.Write((short)1); // PCM format
        writer.Write((short)1); // mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);

        for (var i = 0; i < sampleCount; i++)
        {
            var tMs = i * 1000.0 / sampleRate;
            double freq;
            double localProgress;
            if (tMs < 100)
            {
                freq = 587.33; // D5
                localProgress = tMs / 100.0;
            }
            else if (tMs >= 120 && tMs < 220)
            {
                freq = 880.0; // A5
                localProgress = (tMs - 120.0) / 100.0;
            }
            else
            {
                writer.Write((short)0);
                continue;
            }

            // Raised-cosine envelope eliminates clicks at tone boundaries.
            var envelope = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * localProgress));
            var sample = Math.Sin(2.0 * Math.PI * freq * (i / (double)sampleRate)) * envelope * 7200.0;
            writer.Write((short)Math.Clamp((int)Math.Round(sample), short.MinValue, short.MaxValue));
        }

        return wav;
    }

    public bool TryStartDebugConversation()
    {
        if (_disposed || string.IsNullOrWhiteSpace(configHandler.Data.AiModel))
        {
            return false;
        }

        var dependencyCheck = DependencyPaths.CheckSpeechRecognitionDependencies();
        if (!dependencyCheck.IsAvailable)
        {
            LastError = dependencyCheck.Message;
            return false;
        }

        try
        {
            return TryStartConversation(
                keywordSpeechService.SuspendListening(),
                allowWhenDisabled: true,
                initialRequest: DebugAutomaticRequest);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            logger.LogWarning(ex, "无法启动调试语音唤醒 AI");
            return false;
        }
    }
    /// <summary>
    /// 以与唤醒词唤醒完全相同的对话样式立即拉起语音对话，无需等待唤醒词。
    /// </summary>
    public bool TryStartVoiceConversation()
    {
        if (_disposed || string.IsNullOrWhiteSpace(configHandler.Data.AiModel))
        {
            LastError = string.IsNullOrWhiteSpace(configHandler.Data.AiModel) ? "请先选择 AI 模型。" : null;
            return false;
        }

        var dependencyCheck = DependencyPaths.CheckSpeechRecognitionDependencies();
        if (!dependencyCheck.IsAvailable)
        {
            LastError = dependencyCheck.Message;
            return false;
        }

        try
        {
            return TryStartConversation(
                keywordSpeechService.SuspendListening(),
                allowWhenDisabled: true);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            logger.LogWarning(ex, "无法启动语音对话 AI");
            return false;
        }
    }


    private bool TryStartConversation(
        IDisposable keywordSuspension,
        bool allowWhenDisabled,
        string? initialRequest = null)
    {
        if (_disposed || (!allowWhenDisabled && !configHandler.Data.EnableVoiceWakeAi) ||
            Interlocked.CompareExchange(ref _conversationRunning, 1, 0) != 0)
        {
            keywordSuspension.Dispose();
            return false;
        }

        CancellationTokenSource? cancellation = null;
        try
        {
            cancellation = new CancellationTokenSource();
            lock (_syncRoot)
            {
                if (_disposed)
                {
                    cancellation.Dispose();
                    keywordSuspension.Dispose();
                    Interlocked.Exchange(ref _conversationRunning, 0);
                    return false;
                }

                _conversationCancellation = cancellation;
                if (!allowWhenDisabled && !configHandler.Data.EnableVoiceWakeAi)
                {
                    cancellation.Cancel();
                }

                _conversationTask = Task.Run(() => RunConversationAsync(
                    keywordSuspension,
                    allowWhenDisabled,
                    initialRequest,
                    cancellation));
            }
            return true;
        }
        catch (Exception ex)
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_conversationCancellation, cancellation))
                {
                    _conversationCancellation = null;
                }
            }
            cancellation?.Dispose();
            keywordSuspension.Dispose();
            Interlocked.Exchange(ref _conversationRunning, 0);
            logger.LogWarning(ex, "无法调度语音对话任务");
            return false;
        }
    }

    private async Task RunConversationAsync(
        IDisposable keywordSuspension,
        bool allowWhenDisabled,
        string? initialRequest,
        CancellationTokenSource cancellation)
    {
        _ = allowWhenDisabled;

        IDisposable? captureLease = null;
        IDisposable? mainWindowVisibilityLease = null;
        IDisposable? occlusionSuspension = null;
        IDisposable? escapeHotkeyLease = null;
        VoskSpeechService.ConversationSession? speechConversation = null;
        AiVoiceConversationOverlayWindow? overlay = null;
        AiChatSettingsViewModel? chatViewModel = null;
        Control? opacitySource = null;
        EventHandler<AvaloniaPropertyChangedEventArgs>? applicationPropertyChanged = null;
        EventHandler<AvaloniaPropertyChangedEventArgs>? opacityPropertyChanged = null;
        EventHandler<VoiceListeningToggleRequestedEventArgs>? listeningToggleHandler = null;
        var listeningGate = new ListeningGate();
        var toolApprovalWasRequested = 0;

        try
        {
            cancellation.Token.ThrowIfCancellationRequested();

            RefCounted<AudioPlaybackDevice>.Lease? audioPlaybackLease = null;
            try
            {
                audioPlaybackLease = await audioService.TryInitializeDefaultPlaybackDeviceSafeAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "无法获取语音播放设备租约，将使用估算等待");
            }
            lock (_syncRoot)
            {
                _audioPlaybackLease = audioPlaybackLease;
            }

            var windowInfo = await Dispatcher.UIThread.InvokeAsync(CaptureMainWindowInfo);
            if (windowInfo is null)
            {
                throw new InvalidOperationException("无法读取 ClassIsland 主界面的布局信息。");
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                occlusionSuspension = mainWindowTextOcclusionService.Suspend();
                mainWindowVisibilityLease = classIslandSettingsService.HideMainWindow()
                    ?? throw new InvalidOperationException("无法隐藏 ClassIsland 主界面。");
                overlay = new AiVoiceConversationOverlayWindow(
                   windowInfo.Value.Position,
                   windowInfo.Value.Width,
                   windowInfo.Value.Height,
                   windowInfo.Value.IsDark,
                   windowInfo.Value.Opacity,
                   /*
                   windowInfo.Value.CornerRadius,
                   configHandler.Data.AiConversationFloatingWindowStyle,
                   configHandler.Data.AiConversationApprovalButtonGlass,
                   backgroundCaptureService,
                   configHandler.Data.AiConversationLiquidGlass);
                   */
                   windowInfo.Value.CornerRadius);
                overlay.SetStatus("你好，我是ci，请稍后……");
                overlay.EscapePressed += OverlayOnEscapePressed;
                listeningToggleHandler = (_, args) =>
                {
                    if (args.ShouldListen)
                    {
                        listeningGate.Resume();
                    }
                    else
                    {
                        listeningGate.Pause();
                    }
                };
                overlay.ListeningToggleRequested += listeningToggleHandler;
                overlay.Show();
                overlay.Activate();
                _overlay = overlay;
                escapeHotkeyLease = TryRegisterEscapeHotkey();
                chatViewModel = new AiChatSettingsViewModel(
                    conversationStore,
                    aiService,
                    promptService,
                    operationGate,
                    speechService,
                    configHandler,
                    notificationProvider,
                    profileAiService,
                    actionAiService,
                    async preview =>
                    {
                        Interlocked.Exchange(ref toolApprovalWasRequested, 1);
                        return await ConfirmProfileModificationAsync(preview);
                    },
                    async preview =>
                    {
                        Interlocked.Exchange(ref toolApprovalWasRequested, 1);
                        return await ConfirmActionExecutionAsync(preview);
                    },
                    suppressClassIslandNotificationSharing: true,
                    useVoiceWakePrompt: true,
                    useTransientConversation: true);

                var appearanceMainWindow = AppBase.Current.MainWindow;
                opacitySource = appearanceMainWindow?.FindControl<Control>("GridRoot");
                applicationPropertyChanged = (_, args) =>
                {
                    if (args.Property?.Name == "ActualThemeVariant" &&
                        appearanceMainWindow is not null &&
                        ReferenceEquals(_overlay, overlay))
                    {
                        overlay.UpdateAppearance(
                            appearanceMainWindow.ActualThemeVariant == ThemeVariant.Dark,
                            GetMainWindowOpacity(appearanceMainWindow));
                    }
                };
                opacityPropertyChanged = (_, args) =>
                {
                    if (args.Property == MainWindowStylesAssist.BackgroundOpacityProperty &&
                        appearanceMainWindow is not null &&
                        ReferenceEquals(_overlay, overlay))
                    {
                        overlay.UpdateAppearance(
                            appearanceMainWindow.ActualThemeVariant == ThemeVariant.Dark,
                            GetMainWindowOpacity(appearanceMainWindow));
                    }
                };
                if (Application.Current is not null)
                {
                    Application.Current.PropertyChanged += applicationPropertyChanged;
                }
                if (opacitySource is not null)
                {
                    opacitySource.PropertyChanged += opacityPropertyChanged;
                }
            });

            await SetOverlayStatusAsync("你好，我是ci，请稍后……", null, cancellation.Token);

            var entranceCompletion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (overlay is not null && overlay.IsVisible && ReferenceEquals(_overlay, overlay))
                {
                    _ = PlayEntranceAndCompleteAsync(overlay, entranceCompletion);
                }
                else
                {
                    entranceCompletion.TrySetResult(true);
                }
            });
            await entranceCompletion.Task.WaitAsync(cancellation.Token);

            string? modelLoadError = null;
            speechConversation = await speechService.TryAcquireConversationAsync(
                message =>
                {
                    modelLoadError = message;
                    logger.LogWarning("语音唤醒 AI 无法加载模型：{Message}", message);
                },
                cancellation.Token);

            if (speechConversation is null)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                throw new InvalidOperationException(
                    modelLoadError ?? "无法加载语音识别模型。");
            }

            if (!string.IsNullOrWhiteSpace(initialRequest))
            {
                await Task.Delay(DebugAutomaticRequestDelayAfterModelLoad, cancellation.Token);
                await ProcessUserTurnAsync(
                    chatViewModel,
                    initialRequest,
                    cancellation.Token,
                    async () =>
                    {
                        if (Volatile.Read(ref toolApprovalWasRequested) == 0)
                        {
                            await ShowDebugApprovalPreviewAsync(cancellation.Token);
                        }
                    });
            }

            await SetOverlayStatusAsync("已就绪；请讲……", null, cancellation.Token);
            var consecutiveEmptyTurns = 0;

            while (!cancellation.IsCancellationRequested)
            {
                await listeningGate.WaitUntilResumedAsync(cancellation.Token);
                var turn = new CaptureTurn(SilenceDuration, NoSpeechTimeout, MaxTurnDuration);
                var listeningTurn = listeningGate.TryBeginTurn(turn, cancellation.Token);
                if (listeningTurn is null)
                {
                    continue;
                }

                string userText;
                var waitResult = TurnWaitResult.Discarded;
                using (listeningTurn)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (listeningGate.IsCurrent(listeningTurn) &&
                            ReferenceEquals(_overlay, overlay))
                        {
                            overlay?.ShowStartingListening();
                        }
                    });
                    if (!listeningGate.IsCurrent(listeningTurn))
                    {
                        continue;
                    }

                    var discardTurn = false;
                    try
                    {
                        captureLease = await speechConversation.TryStartCaptureAsync(
                            (text, isFinal) =>
                            {
                                if (!listeningGate.IsCurrent(listeningTurn))
                                {
                                    return;
                                }

                                turn.OnText(text, isFinal);
                                var recognizedText = turn.GetText();
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (listeningGate.IsCurrent(listeningTurn) &&
                                        ReferenceEquals(_overlay, overlay))
                                    {
                                        overlay?.SetRecognizedText(recognizedText);
                                    }
                                });
                            },
                            turn.OnError,
                            turn.OnSpeechActivity,
                            level =>
                            {
                                if (!listeningGate.IsCurrent(listeningTurn))
                                {
                                    return;
                                }

                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (listeningGate.IsCurrent(listeningTurn) &&
                                        ReferenceEquals(_overlay, overlay))
                                    {
                                        overlay?.SetAudioLevel(level);
                                    }
                                });
                            },
                            listeningTurn.CancellationToken);
                        if (captureLease is null)
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (!listeningGate.IsCurrent(listeningTurn))
                            {
                                discardTurn = true;
                            }
                            else
                            {
                                throw new InvalidOperationException("无法启动语音识别麦克风。");
                            }
                        }

                        if (!discardTurn)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (listeningGate.IsCurrent(listeningTurn) &&
                                    ReferenceEquals(_overlay, overlay))
                                {
                                    overlay?.ShowListening();
                                }
                            });

                            try
                            {
                                waitResult = await turn.WaitForSilenceAsync(listeningTurn.CancellationToken);
                                if (waitResult is TurnWaitResult.NoSpeechTimeout or TurnWaitResult.Discarded)
                                {
                                    discardTurn = true;
                                }
                            }
                            catch (OperationCanceledException) when (
                                !cancellation.IsCancellationRequested &&
                                !listeningGate.IsCurrent(listeningTurn))
                            {
                                discardTurn = true;
                            }
                        }
                    }
                    finally
                    {
                        try
                        {
                            if (cancellation.IsCancellationRequested ||
                                discardTurn ||
                                turn.IsDiscarded ||
                                !listeningGate.IsCurrent(listeningTurn))
                            {
                                await speechConversation.CancelCaptureAsync();
                            }
                            else
                            {
                                await speechConversation.StopCaptureAsync();
                            }
                        }
                        finally
                        {
                            DisposeBestEffort(captureLease, "释放语音采集租约");
                            captureLease = null;
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (listeningGate.IsCurrent(listeningTurn) &&
                                    ReferenceEquals(_overlay, overlay))
                                {
                                    overlay?.SetListening(false);
                                }
                            });
                        }
                    }

                    if (waitResult == TurnWaitResult.NoSpeechTimeout)
                    {
                        await ShowNoticeAsync("未检测到说话", "即将退出语音对话", ExitNoticeDisplayDuration, cancellation.Token);
                        break;
                    }

                    if (discardTurn ||
                        turn.IsDiscarded ||
                        !listeningGate.IsCurrent(listeningTurn))
                    {
                        continue;
                    }

                    userText = turn.GetText();
                }

                if (string.IsNullOrWhiteSpace(userText))
                {
                    consecutiveEmptyTurns++;
                    if (consecutiveEmptyTurns >= MaxConsecutiveEmptyTurns)
                    {
                        await ShowNoticeAsync("未识别到有效语音", "即将退出语音对话", ExitNoticeDisplayDuration, cancellation.Token);
                        break;
                    }

                    continue;
                }

                consecutiveEmptyTurns = 0;
                await ProcessUserTurnAsync(chatViewModel, userText, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            logger.LogInformation("语音对话已结束。");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "语音对话异常结束");
            await SetOverlayStatusBestEffortAsync("语音对话已停止", ex.Message);
        }
        finally
        {
            try
            {
                RefCounted<AudioPlaybackDevice>.Lease? audioLease;
                lock (_syncRoot)
                {
                    audioLease = _audioPlaybackLease;
                    _audioPlaybackLease = null;
                }
                audioLease?.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "释放语音播放设备租约失败");
            }

            try
            {
                try
                {
                    if (speechConversation is not null)
                    {
                        await speechConversation.StopCaptureAsync();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "停止语音对话采集失败");
                }

                DisposeBestEffort(captureLease, "释放语音采集租约");
                if (speechConversation is not null)
                {
                    try
                    {
                        await speechConversation.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "释放语音对话模型失败");
                    }
                }

                if (chatViewModel is not null)
                {
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(chatViewModel.Dispose);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "释放语音对话 AI 上下文失败");
                    }
                }

                try
                {
                    Task? exitAnimationTask = null;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        DisposeBestEffort(escapeHotkeyLease, "注销 Esc 热键");
                        if (applicationPropertyChanged is not null &&
                            Application.Current is not null)
                        {
                            Application.Current.PropertyChanged -= applicationPropertyChanged;
                        }
                        if (opacityPropertyChanged is not null && opacitySource is not null)
                        {
                            opacitySource.PropertyChanged -= opacityPropertyChanged;
                        }
                        if (overlay is not null)
                        {
                            try
                            {
                                overlay.EscapePressed -= OverlayOnEscapePressed;
                                if (listeningToggleHandler is not null)
                                {
                                    overlay.ListeningToggleRequested -= listeningToggleHandler;
                                }
                                exitAnimationTask = overlay.CloseFromOwnerAsync();
                            }
                            catch (Exception ex)
                            {
                                logger.LogDebug(ex, "关闭语音对话悬浮窗失败");
                            }
                        }

                        if (ReferenceEquals(_overlay, overlay))
                        {
                            _overlay = null;
                        }
                    });

                    // 先等待悬浮窗退场动画完成，再恢复 ClassIsland 主界面，避免重叠闪烁。
                    if (exitAnimationTask is not null)
                    {
                        try
                        {
                            await exitAnimationTask.WaitAsync(OverlayExitTimeout);
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(ex, "等待语音对话悬浮窗退场动画超时或异常");
                        }
                    }

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        DisposeBestEffort(occlusionSuspension, "恢复主界面遮挡检测");
                        DisposeBestEffort(mainWindowVisibilityLease, "恢复 ClassIsland 主界面");
                    });
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "清理语音对话窗口状态失败");
                    DisposeBestEffort(escapeHotkeyLease, "注销 Esc 热键");
                    DisposeBestEffort(occlusionSuspension, "恢复主界面遮挡检测");
                    DisposeBestEffort(mainWindowVisibilityLease, "恢复 ClassIsland 主界面");
                }

                DisposeBestEffort(keywordSuspension, "恢复关键词语音识别");
            }
            finally
            {
                lock (_syncRoot)
                {
                    if (ReferenceEquals(_conversationCancellation, cancellation))
                    {
                        _conversationCancellation = null;
                        try
                        {
                            classIslandSpeechService.ClearSpeechQueue();
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(ex, "清空语音播报队列失败");
                        }
                    }
                }

                cancellation.Dispose();
                Interlocked.Exchange(ref _conversationRunning, 0);
            }
        }
    }

    private async Task ProcessUserTurnAsync(
        AiChatSettingsViewModel? chatViewModel,
        string userText,
        CancellationToken cancellationToken,
        Func<Task>? beforeReplyAsync = null)
    {
        await SetOverlayStatusAsync("正在等待回应……", null, cancellationToken);
        string? reply;
        string? errorMessage = null;
        try
        {
            reply = await SendTurnAsync(chatViewModel, userText, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "语音对话 AI 请求失败");
            reply = null;
            errorMessage = TruncateErrorMessage(ex.Message);
        }

        if (beforeReplyAsync is not null)
        {
            await beforeReplyAsync();
        }

        if (string.IsNullOrWhiteSpace(reply))
        {
            await ShowNoticeAsync(
                errorMessage is null ? "AI 暂时没有返回内容" : "请求失败",
                errorMessage,
                ErrorDisplayDuration,
                cancellationToken);
            return;
        }

        await SetOverlayStatusAsync("正在回复……", null, cancellationToken);
        await SpeakReplyAsync(reply, cancellationToken);
    }

    private async Task ShowNoticeAsync(
        string status,
        string? detail,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        await SetOverlayStatusAsync(status, detail, cancellationToken);
        await Task.Delay(duration, cancellationToken);
    }

    private static string TruncateErrorMessage(string? message)
    {
        var normalized = string.IsNullOrWhiteSpace(message)
            ? "请求未能完成，请稍后重试。"
            : message.Trim().ReplaceLineEndings(" ");
        return normalized.Length <= MaxErrorDetailLength
            ? normalized
            : normalized[..MaxErrorDetailLength] + "…";
    }

    private async Task ShowDebugApprovalPreviewAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ShowToolConfirmationAsync(
            "允许 AI 修改 ClassIsland 档案？",
            "修改说明：把今天最后一节课改成自习",
            "目标：今天最后一节课\n新值：自习",
            "当前档案没有产生可提交的修改。此审批仅用于调试界面，不会写入档案。");
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<string?> SendTurnAsync(
        AiChatSettingsViewModel? viewModel,
        string userText,
        CancellationToken cancellationToken)
    {
        if (viewModel is null)
        {
            throw new InvalidOperationException("AI 对话上下文尚未初始化。");
        }

        while (true)
        {
            while (operationGate.IsBusy)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(100, cancellationToken);
            }

            var start = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var conversation = viewModel.SelectedConversation
                    ?? throw new InvalidOperationException("没有可用的 AI 对话。");
                var messageCount = conversation.Messages.Count;
                viewModel.InputText = userText;
                var generationTask = viewModel.SendAsync();
                var accepted = viewModel.IsGenerating ||
                               conversation.Messages
                                   .Skip(messageCount)
                                   .Any(message =>
                                       message.IsUser &&
                                       string.Equals(
                                           message.Content,
                                           userText,
                                           StringComparison.Ordinal));
                return new VoiceTurnStart(conversation, messageCount, generationTask, accepted);
            });

            if (!start.Accepted)
            {
                await start.GenerationTask.WaitAsync(cancellationToken);
                var status = await Dispatcher.UIThread.InvokeAsync(() => viewModel.StatusText);
                if (!status.Contains("另一个聊天窗口", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(status)
                            ? "当前无法向 AI 发送语音识别结果。"
                            : status);
                }

                await Task.Delay(100, cancellationToken);
                continue;
            }

            using var cancellationRegistration =
                cancellationToken.Register(viewModel.StopGeneration);
            try
            {
                await start.GenerationTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                viewModel.StopGeneration();
                try
                {
                    await start.GenerationTask.WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // The cancellation from this voice session owns the failure.
                }

                throw;
            }

            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var reply = start.Conversation.Messages
                    .Skip(start.MessageCount)
                    .LastOrDefault(message =>
                        message.IsAssistant &&
                        !message.IsStreaming &&
                        !string.IsNullOrWhiteSpace(message.Content))
                    ?.Content
                    .Trim();
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    return reply;
                }

                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(viewModel.StatusText)
                        ? "AI 服务没有返回可播报的内容。"
                        : viewModel.StatusText);
            });
        }
    }

    private async Task SpeakReplyAsync(string reply, CancellationToken cancellationToken)
    {
        try
        {
            var existingPlayers =
                TryGetActivePlaybackComponents()?.ToHashSet() ?? new HashSet<ISoundPlayer>();
            // 不在入队前清空宿主播报队列，避免误吞正在排队的上下课/提醒语音。
            // 关闭语音对话时仍按用户预期在 finally 中执行 ClearSpeechQueue() 中途打断。
            var speechText = SystemToolsNotificationProvider.NormalizeAiReply(reply);
            if (string.IsNullOrWhiteSpace(speechText))
            {
                return;
            }

            classIslandSpeechService.EnqueueSpeechQueue(speechText);
            await WaitForSpeechPlaybackAsync(speechText, existingPlayers, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "语音播报失败，继续下一轮聆听");
        }
    }

    private async Task WaitForSpeechPlaybackAsync(
        string text,
        HashSet<ISoundPlayer> existingPlayers,
        CancellationToken cancellationToken)
    {
        var usesSoundFlowPlayback = !string.Equals(
            classIslandSettingsService.GetSelectedSpeechProvider(),
            SystemSpeechProviderId,
            StringComparison.OrdinalIgnoreCase);
        var startUtc = DateTime.UtcNow;
        var estimatedDeadline = startUtc + EstimateSpeechDuration(text);
        var playbackStartDeadline = startUtc + SpeechPlaybackStartTimeout;
        var playbackSeen = false;
        var canObservePlayback = _audioPlaybackLease is not null;
        DateTime? idleSinceUtc = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;
            var activePlayers = TryGetActivePlaybackComponents();
            if (activePlayers is null)
            {
                idleSinceUtc = null;
            }
            else
            {
                var newPlayers = activePlayers
                    .Where(player => !existingPlayers.Contains(player))
                    .ToArray();
                if (newPlayers.Length > 0)
                {
                    playbackSeen = true;
                    idleSinceUtc = null;
                }
                else if (playbackSeen)
                {
                    idleSinceUtc ??= now;
                    if (now - idleSinceUtc >= SpeechPlaybackIdleThreshold)
                    {
                        return;
                    }
                }
            }

            if (!playbackSeen)
            {
                var fallbackDeadline = canObservePlayback && usesSoundFlowPlayback
                    ? playbackStartDeadline
                    : estimatedDeadline;
                if (now >= fallbackDeadline)
                {
                    return;
                }
            }
            else if (now - startUtc >= SpeechPlaybackTotalTimeout)
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private IReadOnlyList<ISoundPlayer>? TryGetActivePlaybackComponents()
    {
        if (_audioPlaybackLease is null)
        {
            return [];
        }

        try
        {
            return _audioPlaybackLease.Value.MasterMixer.Components
                .OfType<ISoundPlayer>()
                .Where(player => player.State == PlaybackState.Playing)
                .ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static TimeSpan EstimateSpeechDuration(string text)
    {
        var seconds = EstimatedSpeechStartupOverhead.TotalSeconds +
                      text.Length / EstimatedSpeechCharactersPerSecond;
        return TimeSpan.FromSeconds(Math.Max(2.0, seconds));
    }

    private Task<bool> ConfirmProfileModificationAsync(ProfileModificationPreview preview)
    {
        var operationText = string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Operations.Select(operation =>
                operation.Operation switch
                {
                    "add" => $"ADD {operation.Path}\n  新值：{operation.After}",
                    "remove" => $"REMOVE {operation.Path}\n  原值：{operation.Before}",
                    _ => $"REPLACE {operation.Path}\n  原值：{operation.Before}\n  新值：{operation.After}"
                }));
        var warning = "AI 可能误解指令；课表、时间表或教师信息的错误修改可能立即影响显示、提醒和自动化。请确认上方路径和值准确后再允许。";
        if (preview.RequiresHostAuthorization)
        {
            warning += $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }
        return ShowToolConfirmationAsync(
            "允许 AI 修改 ClassIsland 档案？",
            $"档案文件：{preview.ProfileFilePath}\n修改说明：{preview.Summary}",
            operationText,
            warning);
    }

    private Task<bool> ConfirmActionExecutionAsync(ActionExecutionPreview preview)
    {
        var actionText = string.Join(
            Environment.NewLine + Environment.NewLine,
            preview.Items.Select(item =>
                $"{item.Index}. {item.Name}\nID: {item.Id}\n参数: {item.SettingsJson}"));
        var warning = "这些行动可能启动程序、模拟输入、修改文件或系统状态。允许后将按上方顺序立即执行，请确认行动 ID 和参数符合要求。";
        if (preview.RequiresHostAuthorization)
        {
            warning += $"\n注意：点击允许后还将弹出 ClassIsland {AiActionSecurityPolicy.GetAuthorizeLevelDisplayName(preview.RequiredAuthorizeLevel)}身份验证。";
        }
        return ShowToolConfirmationAsync(
            preview.Items.Count == 1
                ? "允许 AI 执行此行动？"
                : $"允许 AI 执行这 {preview.Items.Count} 项行动？",
            $"执行说明：{preview.Summary}",
            actionText,
            warning);
    }

    private Task<bool> ShowToolConfirmationAsync(
        string title,
        string summary,
        string details,
        string warning)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return ShowToolConfirmationOnUiThreadAsync(
                title,
                summary,
                details,
                warning);
        }

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await ShowToolConfirmationOnUiThreadAsync(
                    title,
                    summary,
                    details,
                    warning));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private Task<bool> ShowToolConfirmationOnUiThreadAsync(
        string title,
        string summary,
        string details,
        string warning)
    {
        if (_overlay is not { IsVisible: true } overlay)
        {
            return Task.FromResult(false);
        }

        CancellationToken cancellationToken;
        lock (_syncRoot)
        {
            if (_conversationCancellation is null)
            {
                return Task.FromResult(false);
            }

            cancellationToken = _conversationCancellation.Token;
        }

        return overlay.RequestToolApprovalAsync(
            title,
            summary,
            details,
            warning,
            cancellationToken);
    }

    private WindowInfo? CaptureMainWindowInfo()
    {
        if (AppBase.Current.MainWindow is not { } mainWindow)
        {
            return null;
        }

        var areas = mainWindowAreaService.GetLayoutAreas();
        if (areas.Count == 0)
        {
            var bounds = mainWindow.Bounds;
            var position = mainWindow.Position;
           return new WindowInfo(
               position,
               Math.Max(1, bounds.Width),
               Math.Max(1, bounds.Height),
               Math.Max(0.1, mainWindow.RenderScaling),
               mainWindow.ActualThemeVariant == ThemeVariant.Dark,
               GetMainWindowOpacity(mainWindow),
               GetMainWindowCornerRadius(mainWindow));
        }

        var union = areas.Skip(1).Aggregate(areas[0], Rectangle.Union);
        var scaling = Math.Max(0.1, mainWindow.RenderScaling);
       return new WindowInfo(
           new PixelPoint(union.Left, union.Top),
           union.Width / scaling,
           union.Height / scaling,
           scaling,
           mainWindow.ActualThemeVariant == ThemeVariant.Dark,
           GetMainWindowOpacity(mainWindow),
           GetMainWindowCornerRadius(mainWindow));
    }

   private static double GetMainWindowOpacity(Control mainWindow)
   {
       var gridRoot = mainWindow.FindControl<Control>("GridRoot");
       if (gridRoot is null)
       {
           return 0.5;
       }

       return MainWindowStylesAssist.GetBackgroundOpacity(gridRoot);
   }

   private static double GetMainWindowCornerRadius(Control mainWindow)
   {
       var gridRoot = mainWindow.FindControl<Control>("GridRoot");
       if (gridRoot is null)
       {
           return DefaultMainWindowCornerRadius;
       }

       return MainWindowStylesAssist.GetCornerRadius(gridRoot);
   }

    private async Task SetOverlayStatusAsync(string status, string? detail, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() => _overlay?.SetStatus(status, detail));
    }

    private async Task SetOverlayStatusBestEffortAsync(string status, string? detail)
    {
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => _overlay?.SetStatus(status, detail));
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Error reporting must never prevent cleanup.
        }
    }

    private void OverlayOnEscapePressed(object? sender, EventArgs e) => StopConversation();

    private void DisposeBestEffort(IDisposable? disposable, string operation)
    {
        try
        {
            disposable?.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "{Operation}失败", operation);
        }
    }

    private IDisposable? TryRegisterEscapeHotkey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var hotkeyId = hotkeyService.RegisterHotkey(0, EscapeVirtualKey);
            EventHandler<HotkeyEventArgs> handler = (_, args) =>
            {
                if (args.HotkeyId == hotkeyId)
                {
                    StopConversation();
                }
            };
            hotkeyService.HotkeyPressed += handler;
            return new CallbackDisposable(() =>
            {
                hotkeyService.HotkeyPressed -= handler;
                hotkeyService.UnregisterHotkey(hotkeyId);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "无法注册全局 Esc，语音对话仍可在悬浮窗获得焦点时退出");
            return null;
        }
    }

    public void StopConversation()
    {
        CancellationTokenSource? cancellation;
        lock (_syncRoot)
        {
            cancellation = _conversationCancellation;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "取消语音对话失败");
        }
    }

    public async Task StopConversationAndWaitAsync(TimeSpan? timeout = null)
    {
        CancellationTokenSource? cancellation;
        Task? conversationTask;
        lock (_syncRoot)
        {
            cancellation = _conversationCancellation;
            conversationTask = _conversationTask;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "取消语音对话失败");
        }

        if (conversationTask is { IsCompleted: false })
        {
            var waitTimeout = timeout ?? TimeSpan.FromSeconds(5);
            try
            {
                await conversationTask.WaitAsync(waitTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("等待语音对话停止超时（{TimeoutMs}ms）", waitTimeout.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "等待语音对话停止时出现异常");
            }
        }
    }

    private void UnregisterWakeWord()
    {
        _wakeRegistration?.Dispose();
        _wakeRegistration = null;
    }

    private void ScheduleDebouncedApplyConfig()
    {
        CancellationTokenSource cts;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _wakeWordDebounceCts?.Cancel();
            cts = new CancellationTokenSource();
            _wakeWordDebounceCts = cts;
        }

        _ = RunDebouncedApplyConfigAsync(cts);
    }

    private async Task RunDebouncedApplyConfigAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(WakeWordDebounceDelay, cts.Token);
            if (!cts.IsCancellationRequested && !_disposed)
            {
                Dispatcher.UIThread.Post(ApplyConfig);
            }
        }
        catch (OperationCanceledException)
        {
            // A newer wake word change superseded this scheduled refresh.
        }
        finally
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_wakeWordDebounceCts, cts))
                {
                    _wakeWordDebounceCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void CancelWakeWordDebounce()
    {
        lock (_syncRoot)
        {
            // Only RunDebouncedApplyConfigAsync owns disposal.
            _wakeWordDebounceCts?.Cancel();
            _wakeWordDebounceCts = null;
        }
    }

    public void Dispose()
    {
        lock (_wakeLock)
        {
            if (_disposed) return;
            _disposed = true;
            configHandler.Data.PropertyChanged -= OnConfigPropertyChanged;
            UnregisterWakeWord();
        }
        CancelWakeWordDebounce();
        StopConversation();
    }

       private readonly record struct WindowInfo(
       PixelPoint Position,
       double Width,
       double Height,
       double RenderScaling,
       bool IsDark,
       double Opacity,
       double CornerRadius);

    private readonly record struct VoiceTurnStart(
        AiConversation Conversation,
        int MessageCount,
        Task GenerationTask,
        bool Accepted);

    private sealed class ListeningGate
    {
        private readonly object _lock = new();
        private ListeningTurn? _activeTurn;
        private TaskCompletionSource<bool>? _resumeSignal;
        private int _generation;
        private bool _isPaused;

        public void Pause()
        {
            CaptureTurn? captureTurn;
            CancellationTokenSource? turnCancellation;
            lock (_lock)
            {
                if (_isPaused)
                {
                    return;
                }

                _isPaused = true;
                _generation++;
                _resumeSignal = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                captureTurn = _activeTurn?.CaptureTurn;
                turnCancellation = _activeTurn?.Cancellation;
            }

            captureTurn?.Discard();
            try
            {
                turnCancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The turn finished while the UI event was being delivered.
            }
        }

        public void Resume()
        {
            TaskCompletionSource<bool>? resumeSignal;
            lock (_lock)
            {
                if (!_isPaused)
                {
                    return;
                }

                _isPaused = false;
                resumeSignal = _resumeSignal;
                _resumeSignal = null;
            }

            resumeSignal?.TrySetResult(true);
        }

        public async Task WaitUntilResumedAsync(CancellationToken cancellationToken)
        {
            Task? resumeTask;
            lock (_lock)
            {
                resumeTask = _isPaused ? _resumeSignal?.Task : null;
            }

            if (resumeTask is not null)
            {
                await resumeTask.WaitAsync(cancellationToken);
            }
        }

        public ListeningTurn? TryBeginTurn(
            CaptureTurn captureTurn,
            CancellationToken conversationCancellationToken)
        {
            lock (_lock)
            {
                if (_isPaused || _activeTurn is not null)
                {
                    return null;
                }

                var turnCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    conversationCancellationToken);
                var turn = new ListeningTurn(
                    this,
                    captureTurn,
                    turnCancellation,
                    _generation);
                _activeTurn = turn;
                return turn;
            }
        }

        public bool IsCurrent(ListeningTurn turn)
        {
            lock (_lock)
            {
                return !_isPaused &&
                       ReferenceEquals(_activeTurn, turn) &&
                       turn.Generation == _generation &&
                       !turn.CaptureTurn.IsDiscarded;
            }
        }

        private void EndTurn(ListeningTurn turn)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeTurn, turn))
                {
                    _activeTurn = null;
                }
            }

            turn.Cancellation.Dispose();
        }

        public sealed class ListeningTurn(
            ListeningGate owner,
            CaptureTurn captureTurn,
            CancellationTokenSource cancellation,
            int generation) : IDisposable
        {
            private ListeningGate? _owner = owner;

            public CaptureTurn CaptureTurn { get; } = captureTurn;
            public CancellationTokenSource Cancellation { get; } = cancellation;
            public CancellationToken CancellationToken => Cancellation.Token;
            public int Generation { get; } = generation;

            public void Dispose() =>
                Interlocked.Exchange(ref _owner, null)?.EndTurn(this);
        }
    }

    internal enum TurnWaitResult
    {
        SilenceAfterSpeech,
        NoSpeechTimeout,
        MaxDurationReached,
        Discarded
    }

    internal sealed class CaptureTurn(
        TimeSpan silenceDuration,
        TimeSpan? noSpeechTimeout = null,
        TimeSpan? maxTurnDuration = null,
        TimeProvider? timeProvider = null)
    {
        private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
        private readonly TimeSpan _noSpeechTimeout = noSpeechTimeout ?? AiVoiceConversationService.NoSpeechTimeout;
        private readonly TimeSpan _maxTurnDuration = maxTurnDuration ?? AiVoiceConversationService.MaxTurnDuration;
        private readonly object _lock = new();
        private string _committed = string.Empty;
        private string _partial = string.Empty;
        private string? _error;
        private long _lastActivityTimestamp;
        private bool _hasActivity;
        private bool _discarded;

        public bool IsDiscarded
        {
            get
            {
                lock (_lock)
                {
                    return _discarded;
                }
            }
        }

        public void Discard()
        {
            lock (_lock)
            {
                _discarded = true;
                _committed = string.Empty;
                _partial = string.Empty;
                _error = null;
                _hasActivity = false;
            }
        }

        public void OnSpeechActivity()
        {
            lock (_lock)
            {
                if (_discarded)
                {
                    return;
                }

                _hasActivity = true;
                _lastActivityTimestamp = _clock.GetTimestamp();
            }
        }

        public void OnError(string message)
        {
            lock (_lock)
            {
                if (_discarded)
                {
                    return;
                }

                _error = string.IsNullOrWhiteSpace(message)
                    ? "语音识别发生未知错误。"
                    : message;
            }
        }

        public void OnText(string text, bool isFinal)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (_lock)
            {
                if (_discarded)
                {
                    return;
                }

                var shouldRefreshActivity = !_hasActivity;
                if (isFinal)
                {
                    _committed = AppendText(_committed, text);
                    _partial = string.Empty;
                }
                else
                {
                    var trimmed = text.Trim();
                    if (!string.Equals(_partial, trimmed, StringComparison.Ordinal))
                    {
                        _partial = trimmed;
                        shouldRefreshActivity = true;
                    }
                }

                if (shouldRefreshActivity)
                {
                    _hasActivity = true;
                    _lastActivityTimestamp = _clock.GetTimestamp();
                }
            }
        }

        internal TurnWaitResult? CheckCompletion(long started)
        {
            lock (_lock)
            {
                if (_discarded) return TurnWaitResult.Discarded;
                if (_error is not null) throw new InvalidOperationException(_error);

                // Use elapsed time so changing the system clock cannot extend or shorten a turn.
                var now = _clock.GetTimestamp();
                if (_hasActivity && _clock.GetElapsedTime(_lastActivityTimestamp, now) >= silenceDuration)
                {
                    return TurnWaitResult.SilenceAfterSpeech;
                }

                var elapsed = _clock.GetElapsedTime(started, now);
                if (!_hasActivity && elapsed >= _noSpeechTimeout)
                {
                    return TurnWaitResult.NoSpeechTimeout;
                }

                return elapsed >= _maxTurnDuration ? TurnWaitResult.MaxDurationReached : null;
            }
        }

        public async Task<TurnWaitResult> WaitForSilenceAsync(CancellationToken cancellationToken)
        {
            var started = _clock.GetTimestamp();
            var pollDelay = silenceDuration < TimeSpan.FromMilliseconds(100)
                ? TimeSpan.FromMilliseconds(15)
                : TimeSpan.FromMilliseconds(100);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (CheckCompletion(started) is { } result) return result;
                await Task.Delay(pollDelay, _clock, cancellationToken);
            }
        }

        public string GetText()
        {
            lock (_lock)
            {
                if (_discarded)
                {
                    return string.Empty;
                }

                return AppendText(_committed, _partial).Trim();
            }
        }

        private static string AppendText(string existing, string next)
        {
            next = next.Trim();
            if (existing.Length == 0) return next;
            if (next.Length == 0) return existing;
            var needsSpace = IsAsciiWordCharacter(existing[^1]) &&
                             IsAsciiWordCharacter(next[0]);
            return existing + (needsSpace ? " " : string.Empty) + next.Trim();
        }

        private static bool IsAsciiWordCharacter(char character) =>
            character <= sbyte.MaxValue && char.IsLetterOrDigit(character);
    }

    private sealed class CallbackDisposable(Action callback) : IDisposable
    {
        private Action? _callback = callback;

        public void Dispose()
        {
            Interlocked.Exchange(ref _callback, null)?.Invoke();
        }
    }
}
