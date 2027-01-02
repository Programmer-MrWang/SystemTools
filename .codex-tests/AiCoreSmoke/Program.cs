using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools;
using SystemTools.ConfigHandlers;
using SystemTools.Models;
using SystemTools.Services;
using SystemTools.Shared;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task TestWorkerLifecycleAsync()
    {
        using var service = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);
        var errors = new List<string>();
        using var startup = new CancellationTokenSource();
        var waiting = service.TryAcquireModelAsync(errors.Add, startup.Token);
        var joining = service.TryAcquireModelAsync(errors.Add);
        startup.Cancel();
        using var canceled = await waiting;
        canceled?.Dispose();
        using var first = await joining;
        Assert(first is not null && service.IsModelLoaded, "Worker did not start. " + string.Join(" | ", errors));
        Assert(!service.CanSwapWorker, "An active worker must block the automatic update.");
        var owned = (VoskSpeechService.WorkerSession)typeof(VoskSpeechService)
            .GetField("_worker", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        Assert(Path.GetFullPath(owned.Process.StartInfo.FileName).StartsWith(
            Path.GetFullPath("Cache") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Lifecycle test must use the isolated cache.");
        owned.Process.Kill();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (service.IsModelLoaded) await Task.Delay(10, deadline.Token);
        await using var reservation = await service.TryAcquireConversationAsync(errors.Add);
        Assert(reservation is not null && service.IsDictationActive, "Worker reservation failed. " + string.Join(" | ", errors));
        first!.Dispose();
        Assert(service.IsModelLoaded, "Stale lease stopped a new worker.");
        await reservation!.DisposeAsync();
        await service.StopAndUnloadWorkerAsync();
        Assert(service.CanSwapWorker, "After exit the worker may be updated.");
        Assert(!service.IsDictationActive && !service.IsModelLoaded && errors.Count == 0, "Worker release failed.");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--host-schedule", var hostFolder, var output])
        {
            await RunAsyncTest("Host dates feed both AI and Excel", () => TestHostScheduleAsync(hostFolder, output));
            return _failed == 0 ? 0 : 1;
        }
        if (args is ["--worker-update" or "--worker-cdn", var oldArchive, var newArchive])
        {
            var useCdn = args[0] == "--worker-cdn";
            await RunAsyncTest($"Manual and silent worker upgrades protect the prior copy ({(useCdn ? "CDN" : "local")})",
                () => TestRealUpgradeAsync(oldArchive, newArchive, useCdn));
            return _failed == 0 ? 0 : 1;
        }
        if (args is ["--worker-lifecycle", var isolatedRoot])
        {
            Directory.SetCurrentDirectory(Path.GetFullPath(isolatedRoot));
            await RunAsyncTest("Real worker can load, reserve and unload without microphone access", TestWorkerLifecycleAsync);
            return _failed == 0 ? 0 : 1;
        }

        await RunAsyncTest("Schedule changes honor every host edit restriction before and after approval", TestSchedulePolicyAsync);
        await RunAsyncTest("Schedule patch validates rules and protects migrations, permissions and listener identity", TestSchedulePatchAsync);
        await RunAsyncTest("Schedule workbook round-trips both Excel formats and date boundaries", TestScheduleWorkbookAsync);
        await RunAsyncTest("Both windows recover when the last conversation is deleted", TestLastConversationAsync);
        await RunAsyncTest("HTTP consent is bound to the exact base address and survives restart", TestEndpointPolicyAsync);
        await RunAsyncTest("AI responses enforce byte, error, keepalive and deadline bounds", TestProtocolLimitsAsync);
        await RunAsyncTest("Gateway terminal states, reasoning, refusals, NDJSON usage and fragmented tools", TestGatewayCompatibilityAsync);
        await RunAsyncTest("Profile changes defer only autosave, preserve references and roll back interrupted setters", TestProfileTransactionAsync);
        await RunAsyncTest("Denying one tool leaves a different approved operation available in the same round", TestIndependentApprovalsAsync);
        await RunAsyncTest("Immediate AI actions honor policy and credentials throughout approval", TestImmediateAuthorizationAsync);
        await RunAsyncTest("Scheduled actions require explicit administrator approval and typed previews", TestScheduledAuthorizationAsync);
        await RunAsyncTest("Face runtime defers unload and camera stop drains outside its lock", TestFaceLifetimeAsync);
        await RunAsyncTest("Dependency transfers require exact length, SHA-256 and cancellation", TestPackageTransferAsync);
        await RunAsyncTest("Cancel followed by DisposeAsync joins the actual cancellation", async () =>
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = new VoskSpeechService.DictationSession(() => Task.CompletedTask, () => signal.Task);
            session.Cancel();
            var dispose = session.DisposeAsync().AsTask();
            Assert(!dispose.IsCompleted, "Dispose must not skip a pending cancellation.");
            signal.SetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        });
        await RunAsyncTest("Retry preserves committed history and attachments until success", () => TestRegenerationAsync(false));
        await RunAsyncTest("Edit preserves committed history, attachments and draft until success", () => TestRegenerationAsync(true));
        await RunAsyncTest("Replacement preserves prefix on missing file, automatic save and window close", TestRegenerationBoundariesAsync);
        await RunAsyncTest("Attachment preparation respects close, stop and the next draft", TestAttachmentSendLifetimeAsync);
        await RunAsyncTest("Persist tool outcomes before follow-up, across stream break, retry, cancellation and rollback", TestToolExecutionHistoryAsync);
        await RunAsyncTest("Real action providers use consistent send, retry, edit and approval paths", TestActionDispatchAsync);
        await RunAsyncTest("Detached history snapshot retains the JSON format and no mutable UI state", TestDetachedHistorySnapshotAsync);
        await RunAsyncTest("Stale and failed saves preserve attachment cleanup and shutdown ordering", TestHistoryWriteOrderingAsync);
        RunTest("P0-1 Local route blocks reverse/negation, questions, generic short keywords, and keeps full tools", TestLocalActionRouteSafetyAndTools);
        await RunAsyncTest("P0-2 Dictation stop/send preserves delayed trailing final result and cancel discards stale events", TestDictationStopPreservesTrailingFinalAsync);
        await RunAsyncTest("P0-3 OpenAI compatible service handles empty args, finish_reason, missing index, reasoning, array content, and timeouts", TestOpenAiCompatibleProtocolAndTimeoutsAsync);
        await RunAsyncTest("P0-4 Profile patch partitioning preserves RFC 6902 order and enforces policy before confirmation", TestProfilePatchOrderingAndEarlyPolicyAsync);
        await RunAsyncTest("M2 CaptureTurn enforces no-speech timeout, silence completion, and max turn duration", TestCaptureTurnTimeoutsAsync);
        RunTest("M3 ChildProcessJob and VoskSpeechService.ShutdownProcess terminate child processes synchronously", TestChildProcessJobAndShutdown);
        RunTest("M4 KeywordSpeechService rapid lifecycle and empty recognizer fallback stay safe", TestKeywordSpeechLifecycleSafety);
        await RunAsyncTest("M5 AiChatSettingsViewModel syncs config across windows and retains tool side-effect audit record", TestViewModelConfigSyncAndToolAuditRetentionAsync);
        await RunAsyncTest("P1-1A Attachment externalization, legacy migration, and path traversal guard", TestAttachmentExternalizationAndMigrationAsync);
        await RunAsyncTest("P1-1B AiConversationStore debounces writes, flushes on Dispose, and cleans orphans after save", TestConversationStoreDebounceAndOrphanCleanupAsync);
        await RunAsyncTest("P1-1C BuildRequestMessagesAsync prunes historical multimodal payloads and handles missing files", TestHistoricalAttachmentPruningAsync);
        await RunAsyncTest("P1-2 CaptureTurn.OnText delayed final does not extend silence countdown", TestCaptureTurnDelayedFinalDoesNotResetSilenceAsync);
        RunTest("P1-3A SafeZipExtractor and SpeechDependencyInstaller block malicious archives, rollback, and honor cancellation", TestSafeZipAndSpeechInstaller);
        await RunAsyncTest("P1-3B VoskSpeechService.StopAndUnloadWorkerAsync resets state safely without disposing service", TestVoskStopAndUnloadAsync);
        await RunAsyncTest("P1-3C VoskWorkerAutoUpdateService silent upgrade, offline fallback, busy defer, and button states", TestVoskWorkerAutoUpdateAsync);
        RunTest("P2-1 VoiceWaveformControl reduce-motion timer gating", TestWaveformReduceMotionGating);
        RunTest("P2-2 AiChatSettingsViewModel adaptive streaming Markdown interval", TestStreamingRenderInterval);
        RunTest("P2-3 Floating chat bounds and voice overlay high-DPI / bottom-dock layout clamping", TestWindowAndOverlayLayoutClamping);
        await RunAsyncTest("P2-5A OpenAiCompatibleService URL normalization and TestConnectionAsync", TestUrlNormalizationAndConnectionTestAsync);
        RunTest("P2-5B AiPromptService cleanup, voice rule exemption, wake chime WAV, and threshold clamp", TestPromptCleanupAndWakeSettings);

        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task RunAsyncTest(string name, Func<Task> test)
    {
        try
        {
            await RunWithUiDispatcherAsync(test);
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task RunWithUiDispatcherAsync(Func<Task> action)
    {
        var dispatcher = Avalonia.Threading.Dispatcher.UIThread;
        if (!dispatcher.CheckAccess() || !dispatcher.SupportsRunLoops)
        {
            await action();
            return;
        }

        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(
            new Avalonia.Threading.AvaloniaSynchronizationContext(
                Avalonia.Threading.DispatcherPriority.Normal));
        var frame = new Avalonia.Threading.DispatcherFrame();
        Task? workTask = null;
        try
        {
            workTask = ExecuteAndExitFrameAsync();
            dispatcher.PushFrame(frame);
            await workTask;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        async Task ExecuteAndExitFrameAsync()
        {
            try
            {
                await action();
            }
            finally
            {
                dispatcher.Post(() => frame.Continue = false);
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static T CreateProxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, DelegateProxy>();
        ((DelegateProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class DelegateProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            return Handler(targetMethod, args);
        }
    }

    private static ClassIslandActionAiService CreateActionAiService(
        bool isManagementEnabled = false,
        ManagementPolicy? policy = null,
        ManagementCredentialConfig? credentials = null)
    {
        var actualPolicy = policy ?? new ManagementPolicy();
        var actualCredentials = credentials ?? new ManagementCredentialConfig();
        return new ClassIslandActionAiService(
            _ => throw new InvalidOperationException("Unexpected action dispatch in read-only test."),
            _ => Task.CompletedTask,
            () => isManagementEnabled,
            () => actualPolicy,
            () => actualCredentials,
            NullLogger<ClassIslandActionAiService>.Instance);
    }

    private static ClassIslandProfileAiService CreateProfileAiService(
        Profile profile,
        ManagementPolicy? policy = null,
        string fileName = "Test.json")
    {
        var actualPolicy = policy ?? new ManagementPolicy();
        var actualCredentials = new ManagementCredentialConfig();
        return new ClassIslandProfileAiService(
            () => profile,
            () => fileName,
            () => { },
            () => false,
            () => actualPolicy,
            () => actualCredentials,
            NullLogger<ClassIslandProfileAiService>.Instance);
    }

    private static IExactTimeService CreateExactTimeService()
    {
        return CreateProxy<IExactTimeService>((method, _) => method.Name switch
        {
            "GetCurrentLocalDateTime" => new DateTime(2027, 1, 1, 10, 30, 0),
            _ => method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null
        });
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"SystemTools.{prefix}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TestLocalActionRouteSafetyAndTools()
    {
        var oldHost = ClassIsland.Shared.IAppHost.Host;
        var backup = IActionService.ActionInfos.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        try
        {
            IActionService.ActionInfos.Clear();
            using var providers = RegisterActionProviders();
            RegisterAction("SystemTools.ShowAiChatDialog", "显示AI对话框");
            RegisterAction("SystemTools.WakeUpVoiceConversationAi", "唤醒语音对话 AI");
            RegisterAction("SystemTools.CancelShutdown", "取消关机计划");
            RegisterAction("SystemTools.Copy", "复制");
            RegisterAction("SystemTools.Move", "移动");
            RegisterAction("SystemTools.Delete", "删除");
            RegisterAction("SystemTools.Sleep", "睡眠");
            RegisterAction("classisland.os.run", "运行");
            RegisterAction("SystemTools.SetVolume", "设置系统音量");
            RegisterAction("SystemTools.AdjustScreenBrightness", "调整屏幕亮度");
            RegisterAction("SystemTools.DisableMouse", "禁用鼠标");

            var service = CreateActionAiService();
            service.InvalidateCaches();

            // 1. Reverse/negation phrases must NOT match direct or reversed routes.
            string[] blockedInputs =
            [
                "关闭沉浸式时钟",
                "暂停沉浸式时钟",
                "显示桌面和关机",
                "显示桌面并截图",
                "隐藏沉浸式时钟",
                "禁用显示桌面",
                "关闭显示AI对话框",
                "不要显示桌面",
                "别取消关机计划",
                "把沉浸式时钟关了",
                "启用禁用鼠标"
            ];
            foreach (var input in blockedInputs)
            {
                var route = service.ResolveLocalRoute(input);
                Assert(route is null, $"Reverse/negation input '{input}' must return null, got {route?.ActionId} (direct={route?.CanExecuteDirectly})");
            }

            // 2. Questions, classroom explanations, and short generic 2-char keywords must return null.
            string[] questionAndGenericInputs =
            [
                "沉浸式时钟？",
                "显示桌面?",
                "地球绕太阳运行的周期是多少？",
                "DNA复制的过程是什么？",
                "DNA复制",
                "人一天需要多少小时睡眠？",
                "滑块移动的加速度怎么求？",
                "把今天最后一节课删除",
                "沉浸式时钟是什么",
                "显示桌面吗",
                "把音量调大，顺便打开沉浸式时钟",
                "把音量调到50，再把亮度调到80，打开沉浸式时钟"
            ];
            foreach (var input in questionAndGenericInputs)
            {
                var route = service.ResolveLocalRoute(input);
                Assert(route is null, $"Question/generic/multi input '{input}' must return null, got {route?.ActionId}");
            }

            foreach (var input in new[] { "帮我打开沉浸式时钟", "请帮我打开沉浸式时钟吧" })
            {
                var route = service.ResolveLocalRoute(input);
                Assert(route is { ActionId: "SystemTools.FullscreenClock", CanExecuteDirectly: true },
                    $"Expected a direct clock route for '{input}'.");
            }
            foreach (var input in new[] { "显示桌面", "请帮我显示桌面", "打开显示桌面", "清除全部提醒" })
            {
                var route = service.ResolveLocalRoute(input);
                Assert(route is { CanExecuteDirectly: true } && route.Settings is { } options &&
                    !options.GetProperty("notifyOnExecute").GetBoolean(),
                    $"Expected notification defaults for '{input}'.");
            }

            // 4. Non-direct route hint keeps ALL 4 discovery + execution tools.
            var cancelRoute = service.ResolveLocalRoute("请帮我取消关机计划");
            Assert(cancelRoute is not null && cancelRoute.ActionId == "SystemTools.CancelShutdown" && !cancelRoute.CanExecuteDirectly,
                "Expected non-direct hint for '请帮我取消关机计划'.");
            using var routeCtxDoc = JsonDocument.Parse(cancelRoute!.ContextMessage);
            Assert(!routeCtxDoc.RootElement.GetProperty("trustedLocalMetadata").GetBoolean(), "Untrusted names flagged as trusted.");
            var routeInstruction = routeCtxDoc.RootElement.GetProperty("instruction").GetString() ?? string.Empty;
            Assert(routeInstruction.Contains("候选", StringComparison.Ordinal),
                $"Local route context instruction should describe it as a candidate hint, got '{routeInstruction}'.");

            var toolsForRoute = service.GetToolsForRoute(cancelRoute);
            string[] requiredTools =
            [
                ClassIslandActionAiService.ListActionsToolName,
                ClassIslandActionAiService.DescribeActionsToolName,
                ClassIslandActionAiService.ListAppSettingsToolName,
                ClassIslandActionAiService.ExecuteActionsToolName
            ];
            foreach (var toolName in requiredTools)
            {
                Assert(toolsForRoute.Any(t => t.Name == toolName),
                    $"GetToolsForRoute must retain '{toolName}' even when a local route hint matches.");
            }

            // 5. AiPromptService documents candidate hint semantics.
            var prompt = new AiPromptService(CreateExactTimeService()).LoadSystemPrompt();
            Assert(prompt.Contains("LOCAL_ACTION_ROUTE", StringComparison.Ordinal) &&
                   prompt.Contains("候选行动契约", StringComparison.Ordinal) &&
                   prompt.Contains("忽略此候选", StringComparison.Ordinal),
                "AiPromptService must document candidate-only LOCAL_ACTION_ROUTE semantics.");
        }
        finally
        {
            IActionService.ActionInfos.Clear();
            ClassIsland.Shared.IAppHost.Host = oldHost;
            foreach (var (k, v) in backup)
            {
                IActionService.ActionInfos[k] = v;
            }
        }
    }

    private static void RegisterAction(string id, string name)
    {
        IActionService.ActionInfos[id] = new ActionInfo(id, name, "\uE079", false);
    }

    private static async Task TestDictationStopPreservesTrailingFinalAsync()
    {
        var tempDir = CreateTempDir("AiCoreDictation");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            using var configHandler = new MainConfigHandler(tempDir);
            configHandler.Data.EnableAiService = true;
            configHandler.Data.AiModel = "test-model";
            using var store = new AiConversationStore();
            using var aiService = new OpenAiCompatibleService(configHandler);
            var promptService = new AiPromptService(CreateExactTimeService());
            var gate = new AiChatOperationGate();
            using var speechService = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);
            var notificationProvider = (SystemToolsNotificationProvider)
                RuntimeHelpers.GetUninitializedObject(typeof(SystemToolsNotificationProvider));
            var profileService = CreateProfileAiService(new Profile());
            var actionService = CreateActionAiService();

            using var viewModel = new AiChatSettingsViewModel(
                store,
                aiService,
                promptService,
                gate,
                speechService,
                configHandler,
                notificationProvider,
                profileService,
                actionService,
                _ => Task.FromResult(false),
                _ => Task.FromResult(false),
                useTransientConversation: true);

            // Case 1: Click Stop while SenseVoice emits trailing final after 60ms, and also emits stale partial.
            viewModel.InputText = "前缀：";
            Action<string, bool>? emitText = null;
            var finishCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var session1 = new VoskSpeechService.DictationSession(
                async () =>
                {
                    await Task.Delay(60);
                    emitText?.Invoke("忽略的迟到草稿", false);
                    emitText?.Invoke("最后一句完整识别", true);
                    finishCompleted.TrySetResult(true);
                },
                () => { });
            (emitText, _) = viewModel.AttachVoiceInputSessionForTest(session1);
            emitText("正在说的半句", false);
            Assert(viewModel.InputText == "前缀：正在说的半句", $"Expected partial text, got '{viewModel.InputText}'");

            var stopTask = viewModel.ToggleVoiceInputAsync();
            Assert(!viewModel.CanToggleVoiceInput, "CanToggleVoiceInput must be false while stopping.");
            Assert(!viewModel.CanSend, "CanSend must be false while stopping.");
            await stopTask;
            Assert(finishCompleted.Task.IsCompleted, "ToggleVoiceInputAsync must await FinishAsync.");
            Assert(viewModel.InputText == "前缀：最后一句完整识别",
                $"Trailing final text was lost or corrupted: '{viewModel.InputText}'");
            Assert(!viewModel.IsVoiceInputActive, "IsVoiceInputActive must be false after stopping.");
            Assert(viewModel.CanToggleVoiceInput, "CanToggleVoiceInput must recover after stopping.");

            // Case 2: Cancel (switching conversation) discards trailing final and does not pollute new conversation.
            viewModel.InputText = "旧草稿";
            var canceled = false;
            var releaseSlowFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<string, bool>? emitText2 = null;
            var session2 = new VoskSpeechService.DictationSession(
                async () =>
                {
                    await releaseSlowFinish.Task;
                    emitText2?.Invoke("不该写入新对话的文本", true);
                },
                () => canceled = true);
            (emitText2, _) = viewModel.AttachVoiceInputSessionForTest(session2);
            var slowStopTask = viewModel.StopVoiceInputAsync(waitForFinal: true);
            viewModel.SelectedConversation = new SystemTools.Models.AiConversation();
            Assert(canceled, "Switching conversation while stopping must invoke session.Cancel().");
            releaseSlowFinish.TrySetResult(true);
            await slowStopTask;
            Assert(string.IsNullOrEmpty(viewModel.InputText),
                $"Canceled session polluted new conversation InputText: '{viewModel.InputText}'");

            // Case 3: Short utterance where user calls StopVoiceInputAsync directly with empty InputText.
            viewModel.InputText = string.Empty;
            Action<string, bool>? emitText3 = null;
            var session3 = new VoskSpeechService.DictationSession(
                async () =>
                {
                    await Task.Delay(30);
                    emitText3?.Invoke("你好", true);
                },
                () => { });
            (emitText3, _) = viewModel.AttachVoiceInputSessionForTest(session3);
            await viewModel.StopVoiceInputAsync(waitForFinal: true);
            Assert(viewModel.InputText == "你好", $"Short final utterance lost: '{viewModel.InputText}'");

            // Case 4: SendAsync while listening waits for trailing final before sending.
            using var mockServer = new MockOpenAiServer();
            var capturedBodies = new List<string>();
            mockServer.Handler = async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                capturedBodies.Add(await reader.ReadToEndAsync());
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s1\",\"model\":\"m\",\"choices\":[{\"delta\":{\"content\":\"收到\"}}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            };
            configHandler.Data.AiApiUrl = mockServer.BaseUrl;
            viewModel.InputText = string.Empty;
            Action<string, bool>? emitText4 = null;
            var session4 = new VoskSpeechService.DictationSession(
                async () =>
                {
                    await Task.Delay(40);
                    emitText4?.Invoke("今天有什么课", true);
                },
                () => { });
            (emitText4, _) = viewModel.AttachVoiceInputSessionForTest(session4);
            emitText4("今天有", false);
            await viewModel.SendAsync();
            Assert(capturedBodies.Count == 1, $"Expected 1 request sent, got {capturedBodies.Count}");
            using var sentDoc = JsonDocument.Parse(capturedBodies[0]);
            var lastUserText = sentDoc.RootElement.GetProperty("messages").EnumerateArray()
                .Last(m => m.GetProperty("role").GetString() == "user")
                .GetProperty("content").GetString();
            Assert(lastUserText == "今天有什么课",
                $"SendAsync did not wait for trailing final text. Decoded user message: '{lastUserText}'");
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestOpenAiCompatibleProtocolAndTimeoutsAsync()
    {
        var tempDir = CreateTempDir("AiCoreOpenAi");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            using var configHandler = new MainConfigHandler(tempDir);
            configHandler.Data.EnableAiService = true;
            configHandler.Data.AiModel = "test-model";
            configHandler.Data.AiApiKey = "sk-test";

            using var server = new MockOpenAiServer();
            configHandler.Data.AiApiUrl = server.BaseUrl;
            using var service = new OpenAiCompatibleService(
                configHandler,
                modelsRequestTimeout: TimeSpan.FromMilliseconds(250),
                nonStreamingRequestTimeout: TimeSpan.FromMilliseconds(250),
                streamingHeadersTimeout: TimeSpan.FromMilliseconds(250),
                streamingReadIdleTimeout: TimeSpan.FromMilliseconds(250));

            AiChatMessage[] messages = [new("user", "test")];
            AiToolDefinition[] tools =
            [
                new(
                    "read_classisland_profile",
                    "read",
                    JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone())
            ];

            // 1. Non-streaming empty arguments "" -> normalized to "{}", plus finish_reason="stop" allowed.
            server.Handler = async ctx =>
                await WriteJsonAsync(ctx.Response, """
                {
                  "id": "r1",
                  "model": "m1",
                  "choices": [{
                    "finish_reason": "stop",
                    "message": {
                      "role": "assistant",
                      "content": null,
                      "tool_calls": [{
                        "id": "call_1",
                        "type": "function",
                        "function": { "name": "read_classisland_profile", "arguments": "" }
                      }]
                    }
                  }]
                }
                """);
            var nonStreamRes = await service.CompleteChatWithToolsAsync(messages, tools);
            Assert(nonStreamRes.ToolCalls?.Count == 1 && nonStreamRes.ToolCalls[0].Arguments == "{}",
                $"Expected normalized empty tool args '{{}}', got '{nonStreamRes.ToolCalls?[0].Arguments}'");

            // 2. Non-streaming array content + reasoning_content ignored from Content.
            server.Handler = async ctx =>
                await WriteJsonAsync(ctx.Response, """
                {
                  "id": "r2",
                  "model": "m1",
                  "choices": [{
                    "finish_reason": "stop",
                    "message": {
                      "role": "assistant",
                      "reasoning_content": "internal chain of thought",
                      "content": [
                        { "type": "thinking", "text": "skip me" },
                        { "type": "text", "text": "结论A" },
                        { "type": "text", "text": "结论B" }
                      ]
                    }
                  }]
                }
                """);
            var arrayRes = await service.CompleteChatAsync(messages);
            Assert(arrayRes.Content == "结论A结论B", $"Expected '结论A结论B', got '{arrayRes.Content}'");

            // 3. Streaming: reasoning_content -> IsReasoning, missing index merged by id, empty args -> "{}",
            //    trailing finish_reason="stop" does not overwrite "tool_calls".
            server.Handler = async ctx =>
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"reasoning_content\":\"think...\"}}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"id\":\"call_a\",\"type\":\"function\",\"function\":{\"name\":\"read_classisland_profile\",\"arguments\":\"\"}}]}}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"id\":\"call_b\",\"type\":\"function\",\"function\":{\"name\":\"other_tool\",\"arguments\":\"{\\\"x\\\":\"}}]}}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"function\":{\"arguments\":\"1}\"}}]}}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: {\"id\":\"s1\",\"model\":\"m1\",\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            var sawReasoning = false;
            AiChatCompletionResult? streamCompletion = null;
            await foreach (var update in service.StreamChatCompletionWithToolsAsync(messages, tools))
            {
                sawReasoning |= update.IsReasoning;
                if (update.Completion is not null) streamCompletion = update.Completion;
            }
            Assert(sawReasoning, "Expected IsReasoning=true update for reasoning_content.");
            Assert(streamCompletion is not null, "Expected streaming completion.");
            Assert(streamCompletion!.FinishReason == "tool_calls",
                $"finish_reason 'tool_calls' must not be overwritten by 'stop', got '{streamCompletion.FinishReason}'");
            Assert(streamCompletion.ToolCalls?.Count == 2, $"Expected 2 tool calls, got {streamCompletion.ToolCalls?.Count}");
            Assert(streamCompletion.ToolCalls![0].Id == "call_a" && streamCompletion.ToolCalls[0].Arguments == "{}",
                $"Unexpected call_a args: {streamCompletion.ToolCalls[0].Arguments}");
            Assert(streamCompletion.ToolCalls[1].Id == "call_b" && streamCompletion.ToolCalls[1].Arguments == "{\"x\":1}",
                $"Unexpected call_b args: {streamCompletion.ToolCalls[1].Arguments}");

            // 4. Streaming: finish_reason="length" with tool_calls must still be rejected.
            server.Handler = async ctx =>
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s2\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"read_classisland_profile\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"length\"}]}\n\n" +
                    "data: [DONE]\n\n");
            await AssertThrowsAsync<InvalidDataException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionWithToolsAsync(messages, tools)) { }
            }, "finish_reason=length must reject tool calls.");

            server.Handler = ctx => WriteSseAsync(ctx.Response,
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"t\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            await AssertThrowsAsync<InvalidDataException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionWithToolsAsync(messages, tools)) { }
            }, "An interrupted tool call must not execute, even with leading tool_calls and trailing stop.");

            // 5. Streaming: truncated JSON tool args must still be rejected.
            server.Handler = async ctx =>
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s3\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"t\",\"arguments\":\"{\\\"a\\\":\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: [DONE]\n\n");
            await AssertThrowsAsync<InvalidDataException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionWithToolsAsync(messages, tools)) { }
            }, "Truncated tool call JSON must be rejected.");

            // 6. Streaming: negative index must still be rejected.
            server.Handler = async ctx =>
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s4\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":-1,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"t\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: [DONE]\n\n");
            await AssertThrowsAsync<InvalidDataException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionWithToolsAsync(messages, tools)) { }
            }, "Negative tool call index must be rejected.");

            // 7. Streaming: reasoning-only without content or tool_calls gives explicit error.
            server.Handler = async ctx =>
                await WriteSseAsync(ctx.Response,
                    "data: {\"id\":\"s5\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"reasoning_content\":\"only thoughts\"},\"finish_reason\":\"stop\"}]}\n\n" +
                    "data: [DONE]\n\n");
            var reasoningOnlyEx = await AssertThrowsAsync<InvalidDataException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionAsync(messages)) { }
            }, "Reasoning-only response must throw InvalidDataException.");
            Assert(reasoningOnlyEx.Message.Contains("思考过程", StringComparison.Ordinal),
                $"Expected reasoning-only error message, got: {reasoningOnlyEx.Message}");

            // 8. Streaming idle timeout throws TimeoutException; caller cancel throws OperationCanceledException.
            server.Handler = async ctx =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                    "data: {\"id\":\"s6\",\"model\":\"m1\",\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n"));
                await ctx.Response.OutputStream.FlushAsync();
                await Task.Delay(1200);
            };
            await AssertThrowsAsync<TimeoutException>(async () =>
            {
                await foreach (var _ in service.StreamChatCompletionAsync(messages)) { }
            }, "Stalled stream must throw TimeoutException.");

            server.Handler = async ctx =>
            {
                await Task.Delay(1200);
                await WriteJsonAsync(ctx.Response, "{\"data\":[]}");
            };
            using (var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
            {
                await AssertThrowsAsync<OperationCanceledException>(
                    () => service.GetModelsAsync(callerCts.Token),
                    "Caller cancellation must throw OperationCanceledException.");
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestProfilePatchOrderingAndEarlyPolicyAsync()
    {
        var timeLayoutId = Guid.NewGuid();
        var existingPlanId = Guid.NewGuid();
        var newPlanId = Guid.NewGuid();
        var mathId = Guid.NewGuid();
        var physicsId = Guid.NewGuid();
        var otherLayoutId = Guid.NewGuid();

        Profile BuildTestProfile()
        {
            var profile = new Profile { Name = "测试档案" };
            var layout = new TimeLayout { Name = "默认时间表" };
            layout.Layouts.Add(new TimeLayoutItem
            {
                StartTime = new TimeSpan(8, 0, 0),
                EndTime = new TimeSpan(8, 45, 0),
                TimeType = 0
            });
            var otherLayout = new TimeLayout { Name = "两节时间表" };
            otherLayout.Layouts.Add(new TimeLayoutItem
            {
                StartTime = new TimeSpan(8, 0, 0),
                EndTime = new TimeSpan(8, 45, 0),
                TimeType = 0
            });
            otherLayout.Layouts.Add(new TimeLayoutItem
            {
                StartTime = new TimeSpan(9, 0, 0),
                EndTime = new TimeSpan(9, 45, 0),
                TimeType = 0
            });
            profile.TimeLayouts.Add(timeLayoutId, layout);
            profile.TimeLayouts.Add(otherLayoutId, otherLayout);
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.DefaultGroupGuid, new ClassPlanGroup { Name = "默认课表群" });
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.GlobalGroupGuid, new ClassPlanGroup { Name = "全局课表群", IsGlobal = true });
            profile.Subjects.Add(mathId, new Subject { Name = "数学", Initial = "数" });
            profile.Subjects.Add(physicsId, new Subject { Name = "物理", Initial = "物" });
            var plan = new ClassPlan
            {
                Name = "周一",
                TimeLayoutId = timeLayoutId,
                IsEnabled = true
            };
            plan.Classes.Add(new ClassInfo { SubjectId = mathId });
            profile.ClassPlans.Add(existingPlanId, plan);
            return profile;
        }

        async Task<JsonDocument> ReadAndPatchAsync(
            Profile profile,
            object[] operations,
            ManagementPolicy? policy = null,
            Action? onConfirmCalled = null)
        {
            var service = CreateProfileAiService(profile, policy);
            var readJson = await service.ExecuteToolAsync(
                new AiToolCall("r1", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
                _ => Task.FromResult(false),
                CancellationToken.None);
            using var readDoc = JsonDocument.Parse(readJson);
            var revision = readDoc.RootElement.GetProperty("revision").GetString()!;
            var patchArgs = JsonSerializer.Serialize(new
            {
                baseRevision = revision,
                summary = "测试补丁",
                operations
            });
            var patchJson = await service.ExecuteToolAsync(
                new AiToolCall("p1", ClassIslandProfileAiService.PatchProfileToolName, patchArgs),
                _ =>
                {
                    onConfirmCalled?.Invoke();
                    return Task.FromResult(true);
                },
                CancellationToken.None);
            return JsonDocument.Parse(patchJson);
        }

        // Case 1: add /ClassPlans/<newId> + replace /ClassPlans/<newId>/Name
        {
            var profile = BuildTestProfile();
            using var res = await ReadAndPatchAsync(profile,
            [
                new
                {
                    op = "add",
                    path = $"/ClassPlans/{newPlanId}",
                    value = new
                    {
                        Name = "临时名",
                        TimeLayoutId = timeLayoutId,
                        IsEnabled = true,
                        AssociatedGroup = ClassPlanGroup.DefaultGroupGuid,
                        TimeRule = new { WeekDay = 2, WeekCountDiv = 0, WeekCountDivTotal = 2 },
                        Classes = new[] { new { SubjectId = mathId } }
                    }
                },
                new { op = "replace", path = $"/ClassPlans/{newPlanId}/Name", value = "周二正式名" }
            ]);
            Assert(res.RootElement.GetProperty("status").GetString() == "applied",
                $"Case 1 failed: {res.RootElement.GetRawText()}");
            Assert(profile.ClassPlans[newPlanId].Name == "周二正式名",
                $"Expected '周二正式名', got '{profile.ClassPlans[newPlanId].Name}'");
        }

        // Case 2: replace /ClassPlans/<existingId> + replace /ClassPlans/<existingId>/IsEnabled
        {
            var profile = BuildTestProfile();
            using var res = await ReadAndPatchAsync(profile,
            [
                new
                {
                    op = "replace",
                    path = $"/ClassPlans/{existingPlanId}",
                    value = new
                    {
                        Name = "周一替换版",
                        TimeLayoutId = timeLayoutId,
                        IsEnabled = true,
                        AssociatedGroup = ClassPlanGroup.DefaultGroupGuid,
                        TimeRule = new { WeekDay = 1, WeekCountDiv = 0, WeekCountDivTotal = 2 },
                        Classes = new[] { new { SubjectId = physicsId } }
                    }
                },
                new { op = "replace", path = $"/ClassPlans/{existingPlanId}/IsEnabled", value = false }
            ]);
            Assert(res.RootElement.GetProperty("status").GetString() == "applied",
                $"Case 2 failed: {res.RootElement.GetRawText()}");
            Assert(!profile.ClassPlans[existingPlanId].IsEnabled &&
                   profile.ClassPlans[existingPlanId].Name == "周一替换版",
                "Case 2: IsEnabled was overwritten or Name lost.");
        }

        // Case 3: remove + add + replace Name on same ClassPlan id
        {
            var profile = BuildTestProfile();
            using var res = await ReadAndPatchAsync(profile,
            [
                new { op = "remove", path = $"/ClassPlans/{existingPlanId}" },
                new
                {
                    op = "add",
                    path = $"/ClassPlans/{existingPlanId}",
                    value = new
                    {
                        Name = "重建初稿",
                        TimeLayoutId = timeLayoutId,
                        IsEnabled = true,
                        AssociatedGroup = ClassPlanGroup.DefaultGroupGuid,
                        TimeRule = new { WeekDay = 1, WeekCountDiv = 0, WeekCountDivTotal = 2 },
                        Classes = new[] { new { SubjectId = physicsId } }
                    }
                },
                new { op = "replace", path = $"/ClassPlans/{existingPlanId}/Name", value = "重建终稿" }
            ]);
            Assert(res.RootElement.GetProperty("status").GetString() == "applied",
                $"Case 3 failed: {res.RootElement.GetRawText()}");
            Assert(profile.ClassPlans[existingPlanId].Name == "重建终稿",
                $"Case 3 expected '重建终稿', got '{profile.ClassPlans[existingPlanId].Name}'");
        }

        // Case 4: add TimeLayout item + replace auto-generated Classes[1].SubjectId
        {
            var profile = BuildTestProfile();
            using var res = await ReadAndPatchAsync(profile,
            [
                new
                {
                    op = "add",
                    path = $"/TimeLayouts/{timeLayoutId}/Layouts/-",
                    value = new
                    {
                        StartTime = "09:00:00",
                        EndTime = "09:45:00",
                        TimeType = 0
                    }
                },
                new
                {
                    op = "replace",
                    path = $"/ClassPlans/{existingPlanId}/Classes/1/SubjectId",
                    value = physicsId
                }
            ]);
            Assert(res.RootElement.GetProperty("status").GetString() == "applied",
                $"Case 4 failed: {res.RootElement.GetRawText()}");
            Assert(profile.ClassPlans[existingPlanId].Classes.Count == 2 &&
                   profile.ClassPlans[existingPlanId].Classes[1].SubjectId == physicsId,
                "Case 4: Auto-expanded Classes[1] did not receive physicsId.");
        }

        // Case 5: switch TimeLayoutId + replace Classes[1].SubjectId
        {
            var profile = BuildTestProfile();
            using var res = await ReadAndPatchAsync(profile,
            [
                new { op = "replace", path = $"/ClassPlans/{existingPlanId}/TimeLayoutId", value = otherLayoutId },
                new { op = "replace", path = $"/ClassPlans/{existingPlanId}/Classes/1/SubjectId", value = physicsId }
            ]);
            Assert(res.RootElement.GetProperty("status").GetString() == "applied",
                $"Case 5 failed: {res.RootElement.GetRawText()}");
            Assert(profile.ClassPlans[existingPlanId].TimeLayoutId == otherLayoutId &&
                   profile.ClassPlans[existingPlanId].Classes.Count == 2 &&
                   profile.ClassPlans[existingPlanId].Classes[1].SubjectId == physicsId,
                "Case 5: Switching TimeLayoutId and updating aligned Classes[1] failed.");
        }

        // Case 6: DisableProfileClassPlanEditing blocks TimeLayout change that cascades into ClassPlans BEFORE confirmation dialog.
        {
            var profile = BuildTestProfile();
            var confirmCalled = false;
            using var res = await ReadAndPatchAsync(
                profile,
                [
                    new
                    {
                        op = "add",
                        path = $"/TimeLayouts/{timeLayoutId}/Layouts/-",
                        value = new
                        {
                            StartTime = "09:00:00",
                            EndTime = "09:45:00",
                            TimeType = 0
                        }
                    }
                ],
                policy: new ManagementPolicy { DisableProfileClassPlanEditing = true },
                onConfirmCalled: () => confirmCalled = true);
            Assert(!confirmCalled, "Case 6: Confirmation dialog must NOT be shown when effective changes violate DisableProfileClassPlanEditing.");
            Assert(res.RootElement.GetProperty("status").GetString() == "error",
                $"Case 6 expected error status, got {res.RootElement.GetRawText()}");
        }
    }

    private static async Task TestCaptureTurnTimeoutsAsync()
    {
        // Case 1: No speech at all -> NoSpeechTimeout
        var silentTurn = new AiVoiceConversationService.CaptureTurn(
            silenceDuration: TimeSpan.FromMilliseconds(40),
            noSpeechTimeout: TimeSpan.FromMilliseconds(90),
            maxTurnDuration: TimeSpan.FromMilliseconds(400));
        var silentResult = await silentTurn.WaitForSilenceAsync(CancellationToken.None);
        Assert(silentResult == AiVoiceConversationService.TurnWaitResult.NoSpeechTimeout,
            $"Expected NoSpeechTimeout, got {silentResult}");

        // Case 2: Speech activity followed by silence -> SilenceAfterSpeech
        var normalTurn = new AiVoiceConversationService.CaptureTurn(
            silenceDuration: TimeSpan.FromMilliseconds(60),
            noSpeechTimeout: TimeSpan.FromMilliseconds(500),
            maxTurnDuration: TimeSpan.FromMilliseconds(1000));
        normalTurn.OnText("你好", isFinal: true);
        var normalResult = await normalTurn.WaitForSilenceAsync(CancellationToken.None);
        Assert(normalResult == AiVoiceConversationService.TurnWaitResult.SilenceAfterSpeech,
            $"Expected SilenceAfterSpeech, got {normalResult}");
        Assert(normalTurn.GetText() == "你好", $"Expected '你好', got '{normalTurn.GetText()}'");

        // Continuous activity must not extend the absolute deadline.
        var clock = new TurnClock();
        var noisyTurn = new AiVoiceConversationService.CaptureTurn(TimeSpan.FromSeconds(3), timeProvider: clock);
        var started = clock.GetTimestamp();
        for (var i = 0; i < 30; i++)
        {
            noisyTurn.OnSpeechActivity();
            Assert(noisyTurn.CheckCompletion(started) is null, "Noisy turn ended early.");
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert(noisyTurn.CheckCompletion(started) == AiVoiceConversationService.TurnWaitResult.MaxDurationReached,
            "Continuous activity must stop at 30 seconds.");

        var quiet = new AiVoiceConversationService.CaptureTurn(TimeSpan.FromSeconds(3), timeProvider: clock);
        started = clock.GetTimestamp();
        clock.Advance(TimeSpan.FromSeconds(15) - TimeSpan.FromTicks(1));
        Assert(quiet.CheckCompletion(started) is null, "No-speech timeout fired early.");
        clock.Advance(TimeSpan.FromTicks(1));
        Assert(quiet.CheckCompletion(started) == AiVoiceConversationService.TurnWaitResult.NoSpeechTimeout,
            "Missing no-speech timeout at 15 seconds.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => quiet.WaitForSilenceAsync(cancelled.Token),
            "Cancellation must terminate the wait.");

        // Case 4: Discarded turn exits immediately with Discarded
        var discardedTurn = new AiVoiceConversationService.CaptureTurn(
            silenceDuration: TimeSpan.FromSeconds(5),
            noSpeechTimeout: TimeSpan.FromSeconds(5),
            maxTurnDuration: TimeSpan.FromSeconds(5));
        discardedTurn.Discard();
        var discardedResult = await discardedTurn.WaitForSilenceAsync(CancellationToken.None);
        Assert(discardedResult == AiVoiceConversationService.TurnWaitResult.Discarded,
            $"Expected Discarded, got {discardedResult}");
    }

    private static void TestChildProcessJobAndShutdown()
    {
        // Case 1: Disposing ChildProcessJob kills the assigned process via kernel handle close.
        var job = ChildProcessJob.TryCreate();
        Assert(job is not null, "Expected Windows ChildProcessJob.TryCreate() to succeed.");
        using var sleepProc1 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start child process 1.");
        try
        {
            Assert(job!.TryAssignProcess(sleepProc1), "Failed to assign child process 1 to job.");
            job.Dispose();
            Assert(sleepProc1.WaitForExit(3000), "Disposing ChildProcessJob must terminate assigned process.");
        }
        finally
        {
            try { if (!sleepProc1.HasExited) sleepProc1.Kill(entireProcessTree: true); } catch { }
            sleepProc1.Dispose();
        }

        // Case 2: VoskSpeechService.ShutdownProcess kills a non-responsive process synchronously.
        var job2 = ChildProcessJob.TryCreate();
        var sleepProc2 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        }) ?? throw new InvalidOperationException("Failed to start child process 2.");
        job2?.TryAssignProcess(sleepProc2);
        var pid = sleepProc2.Id;
        VoskSpeechService.ShutdownProcess(sleepProc2, job2);
        try
        {
            using var check = System.Diagnostics.Process.GetProcessById(pid);
            Assert(check.HasExited, $"Process {pid} should have exited after ShutdownProcess.");
        }
        catch (ArgumentException)
        {
            // Expected: process has already exited and been reaped.
        }
    }

    private static void TestKeywordSpeechLifecycleSafety()
    {
        Assert(KeywordSpeechService.SelectPreferredRecognizer([]) is null,
            "Empty recognizer list must return null.");

        var service = new KeywordSpeechService(NullLogger<KeywordSpeechService>.Instance);
        var reg1 = service.RegisterWakeWord("你好ci", 0.2, s => s.Dispose());
        var sus1 = service.SuspendListening();
        sus1.Dispose();
        reg1.Dispose();
        service.Dispose();
        service.Dispose();
    }

    private static async Task TestViewModelConfigSyncAndToolAuditRetentionAsync()
    {
        var tempDir = CreateTempDir("AiCoreM5");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            using var configHandler = new MainConfigHandler(tempDir);
            configHandler.Data.EnableAiService = true;
            configHandler.Data.AiModel = "model-a";
            configHandler.Data.ShareAiRepliesWithClassIslandNotifications = false;

            using var store = new AiConversationStore();
            using var server = new MockOpenAiServer();
            configHandler.Data.AiApiUrl = server.BaseUrl;
            using var aiService = new OpenAiCompatibleService(configHandler);
            var promptService = new AiPromptService(CreateExactTimeService());
            var gate = new AiChatOperationGate();
            using var speechService = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);
            var notificationProvider = (SystemToolsNotificationProvider)
                RuntimeHelpers.GetUninitializedObject(typeof(SystemToolsNotificationProvider));

            var profile = new Profile { Name = "原始档案" };
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.DefaultGroupGuid, new ClassPlanGroup { Name = "默认课表群" });
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.GlobalGroupGuid, new ClassPlanGroup { Name = "全局课表群", IsGlobal = true });
            var profileService = CreateProfileAiService(profile);
            var actionService = CreateActionAiService();

            var viewModel = new AiChatSettingsViewModel(
                store,
                aiService,
                promptService,
                gate,
                speechService,
                configHandler,
                notificationProvider,
                profileService,
                actionService,
                _ => Task.FromResult(true),
                _ => Task.FromResult(false),
                useTransientConversation: true);

            // 1. Cross-window config synchronization + unsubscribe on Dispose
            var changedProperties = new List<string?>();
            viewModel.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

            configHandler.Data.AiModel = "model-b";
            configHandler.Data.ShareAiRepliesWithClassIslandNotifications = true;
            Assert(viewModel.CurrentModelName == "model-b",
                $"Expected CurrentModelName 'model-b', got '{viewModel.CurrentModelName}'");
            Assert(changedProperties.Contains(nameof(AiChatSettingsViewModel.CurrentModelName)),
                "CurrentModelName PropertyChanged must fire when AiModel updates.");
            Assert(changedProperties.Contains(nameof(AiChatSettingsViewModel.InputPlaceholder)),
                "InputPlaceholder PropertyChanged must fire when AiModel updates.");
            Assert(changedProperties.Contains(nameof(AiChatSettingsViewModel.IsClassIslandNotificationSharingEnabled)),
                "IsClassIslandNotificationSharingEnabled PropertyChanged must fire when ShareAiRepliesWithClassIslandNotifications updates.");

            // 2. Round 1 reads profile, Round 2 patches profile (applied), Round 3 fails with HTTP 500 -> audit record preserved.
            var readJson = await profileService.ExecuteToolAsync(
                new AiToolCall("seed", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
                _ => Task.FromResult(false),
                CancellationToken.None);
            using var readDoc = JsonDocument.Parse(readJson);
            var revision = readDoc.RootElement.GetProperty("revision").GetString()!;
            var patchArgs = JsonSerializer.Serialize(new
            {
                baseRevision = revision,
                summary = "修改档案名",
                operations = new[] { new { op = "replace", path = "/Name", value = "新档案名" } }
            });
            var callIndex = 0;
            server.Handler = async ctx =>
            {
                callIndex++;
                if (callIndex == 1)
                {
                    var sseEvent = JsonSerializer.Serialize(new
                    {
                        id = "s1",
                        model = "model-b",
                        choices = new[]
                        {
                            new
                            {
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new
                                        {
                                            index = 0,
                                            id = "call_p",
                                            type = "function",
                                            function = new
                                            {
                                                name = "patch_classisland_profile",
                                                arguments = patchArgs
                                            }
                                        }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        }
                    });
                    await WriteSseAsync(ctx.Response, $"data: {sseEvent}\n\ndata: [DONE]\n\n");
                    return;
                }

                ctx.Response.StatusCode = 500;
                ctx.Response.ContentType = "application/json";
                var err = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"simulated outage\"}}");
                await ctx.Response.OutputStream.WriteAsync(err);
                ctx.Response.Close();
            };

            viewModel.InputText = "把档案名改为新档案名";
            await viewModel.SendAsync();
            Assert(profile.Name == "新档案名", $"Expected profile Name to be updated to '新档案名', got '{profile.Name}'.");
            var assistantMessages = viewModel.SelectedConversation!.Messages.Where(m => m.IsAssistant).ToArray();
            Assert(assistantMessages.Length == 1,
                $"Assistant audit message must NOT be removed when follow-up fails after tool side effect; found {assistantMessages.Length}.");
            Assert(assistantMessages[0].Content.Contains("档案修改已保存", StringComparison.Ordinal),
                $"Expected fallback audit summary mentioning '档案修改已保存', got '{assistantMessages[0].Content}'.");

            // 3. After Dispose, external config changes must not fire notifications.
            viewModel.Dispose();
            changedProperties.Clear();
            configHandler.Data.AiModel = "model-c";
            Assert(changedProperties.Count == 0, "Disposed ViewModel must unsubscribe from config PropertyChanged.");
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestAttachmentExternalizationAndMigrationAsync()
    {
        var tempDir = CreateTempDir("AiCoreP1_1A");
        try
        {
            // Minimal valid 1x1 PNG
            byte[] pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF");
            const string longText = "这是一段需要外置保存的旧版内联文本附件内容。";
            var imgId = Guid.NewGuid();
            var pdfId = Guid.NewGuid();
            var txtId = Guid.NewGuid();
            var convId = Guid.NewGuid();

            var legacyJson = JsonSerializer.Serialize(new
            {
                activeConversationId = convId,
                conversations = new[]
                {
                    new
                    {
                        id = convId,
                        title = "旧版迁移测试",
                        createdAt = DateTimeOffset.Now,
                        updatedAt = DateTimeOffset.Now,
                        messages = new[]
                        {
                            new
                            {
                                id = Guid.NewGuid(),
                                role = "user",
                                content = "请查看附件",
                                attachments = new object[]
                                {
                                    new { id = imgId, fileName = "a.png", kind = 0, mediaType = "image/png", size = pngBytes.Length, data = Convert.ToBase64String(pngBytes) },
                                    new { id = pdfId, fileName = "b.pdf", kind = 1, mediaType = "application/pdf", size = pdfBytes.Length, data = Convert.ToBase64String(pdfBytes) },
                                    new { id = txtId, fileName = "c.txt", kind = 2, mediaType = "text/plain; charset=utf-8", size = Encoding.UTF8.GetByteCount(longText), text = longText }
                                }
                            }
                        }
                    }
                }
            });
            var jsonPath = Path.Combine(tempDir, "AiConversations.json");
            await File.WriteAllTextAsync(jsonPath, legacyJson, Encoding.UTF8);

            using var store = new AiConversationStore(tempDir, TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(500));
            Assert(store.LastLoadError is null, $"Unexpected load error: {store.LastLoadError}");
            var attachments = store.Conversations[0].Messages[0].Attachments;
            Assert(attachments.Count == 3, $"Expected 3 attachments, got {attachments.Count}");
            Assert(attachments.All(a => a.IsExternalized && a.Data is null && a.Text is null),
                "All legacy attachments must be externalized with inline Data/Text cleared.");

            var slimJson = await File.ReadAllTextAsync(jsonPath);
            using (var slimDoc = JsonDocument.Parse(slimJson))
            {
                var migratedAttachments = slimDoc.RootElement
                    .GetProperty("conversations")[0]
                    .GetProperty("messages")[0]
                    .GetProperty("attachments");
                Assert(migratedAttachments.GetArrayLength() == 3, "Expected 3 serialized attachments.");
                foreach (var item in migratedAttachments.EnumerateArray())
                {
                    Assert(!item.TryGetProperty("data", out _), "Migrated attachment must not serialize inline data.");
                    Assert(!item.TryGetProperty("text", out _), "Migrated attachment must not serialize inline text.");
                    Assert(item.TryGetProperty("storageFileName", out var sf) && !string.IsNullOrWhiteSpace(sf.GetString()),
                        "Migrated attachment must persist storageFileName.");
                }
            }

            var readPng = await store.ReadAttachmentBytesAsync(attachments[0]);
            var readPdf = await store.ReadAttachmentBytesAsync(attachments[1]);
            var readTxt = await store.ReadAttachmentTextAsync(attachments[2]);
            Assert(readPng is not null && readPng.SequenceEqual(pngBytes), "Externalized PNG bytes mismatch.");
            Assert(readPdf is not null && readPdf.SequenceEqual(pdfBytes), "Externalized PDF bytes mismatch.");
            Assert(readTxt == longText, "Externalized text content mismatch.");

            // Path traversal guards
            Assert(AiConversationStore.TryResolveAttachmentPath(store.AttachmentsDirectory, "../secret.txt") is null,
                "Path traversal '../' must be rejected.");
            Assert(AiConversationStore.TryResolveAttachmentPath(store.AttachmentsDirectory, "..\\secret.txt") is null,
                "Path traversal '..\\' must be rejected.");
            Assert(AiConversationStore.TryResolveAttachmentPath(store.AttachmentsDirectory, "C:\\temp\\a.bin") is null,
                "Absolute drive path must be rejected.");
            Assert(AiConversationStore.TryResolveAttachmentPath(store.AttachmentsDirectory, "sub/file.bin") is null,
                "Nested path must be rejected.");
            Assert(AiConversationStore.TryResolveAttachmentPath(store.AttachmentsDirectory, "ok.bin") is not null,
                "Valid single-segment filename must be accepted.");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestConversationStoreDebounceAndOrphanCleanupAsync()
    {
        var tempDir = CreateTempDir("AiCoreP1_1B");
        try
        {
            var attachmentsDir = Path.Combine(tempDir, "AiAttachments");
            Directory.CreateDirectory(attachmentsDir);
            var staleOrphanPath = Path.Combine(attachmentsDir, $"{Guid.NewGuid():N}.bin");
            await File.WriteAllBytesAsync(staleOrphanPath, [1, 2, 3, 4]);
            var tempMarkerPath = Path.Combine(attachmentsDir, ".keep.tmp");
            await File.WriteAllBytesAsync(tempMarkerPath, [9]);

            using (var store = new AiConversationStore(tempDir, TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(600)))
            {
                // Startup orphan cleanup runs asynchronously.
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (File.Exists(staleOrphanPath) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(25);
                }
                Assert(!File.Exists(staleOrphanPath), "Startup orphan cleanup must remove unreferenced files.");
                Assert(File.Exists(tempMarkerPath), "Startup orphan cleanup must skip .tmp files.");

                var conv = store.CreateConversation();
                for (var i = 0; i < 10; i++)
                {
                    conv.Title = $"标题-{i}";
                    store.ScheduleSave();
                }

                await Task.Delay(350);
                Assert(store.DiskWriteCount <= 2,
                    $"Expected debounced writes to coalesce (<=2), got {store.DiskWriteCount}.");

                // Externalize an attachment, verify file exists, then delete conversation and flush.
                var att = new AiAttachment
                {
                    FileName = "sample.bin",
                    Kind = AiAttachmentKind.Pdf,
                    MediaType = "application/pdf",
                    Size = 5,
                    Data = [1, 2, 3, 4, 5]
                };
                await store.PersistAttachmentsAsync([att]);
                var persistedPath = store.TryResolveAttachmentPath(att)!;
                Assert(File.Exists(persistedPath), "PersistAttachmentsAsync must write attachment file.");
                Assert(att.Data is null, "PersistAttachmentsAsync must clear inline Data.");

                var keptAtt = new AiAttachment
                {
                    FileName = "kept.txt",
                    Kind = AiAttachmentKind.Text,
                    MediaType = "text/plain; charset=utf-8",
                    Size = 4,
                    Text = "keep"
                };
                await store.PersistAttachmentsAsync([keptAtt]);
                var keptPath = store.TryResolveAttachmentPath(keptAtt)!;

                conv.Messages.Add(new AiConversationMessage
                {
                    Role = "user",
                    Content = "msg",
                    Attachments = [att]
                });
                var conv2 = store.CreateConversation();
                conv2.Messages.Add(new AiConversationMessage
                {
                    Role = "user",
                    Content = "msg2",
                    Attachments = [keptAtt]
                });
                store.Save();

                Assert(store.DeleteConversation(conv), "DeleteConversation should succeed.");
                // File must NOT be deleted before JSON save commits.
                Assert(File.Exists(persistedPath), "Deleted conversation's attachment must stay until JSON save succeeds.");
                store.Save();
                Assert(!File.Exists(persistedPath), "Orphan attachment must be deleted after JSON save succeeds.");
                Assert(File.Exists(keptPath), "Still-referenced attachment must NOT be deleted.");

                conv2.Title = "退出前修改";
                store.ScheduleSave();
            }

            // Verify Dispose flushed latest pending state and left no .tmp files.
            var finalJson = await File.ReadAllTextAsync(Path.Combine(tempDir, "AiConversations.json"));
            using (var finalDoc = JsonDocument.Parse(finalJson))
            {
                var savedTitle = finalDoc.RootElement
                    .GetProperty("conversations")[0]
                    .GetProperty("title")
                    .GetString();
                Assert(savedTitle == "退出前修改",
                    $"AiConversationStore.Dispose must flush pending changes; got '{savedTitle}'.");
            }
            Assert(!Directory.EnumerateFiles(tempDir, "*.tmp", SearchOption.AllDirectories)
                    .Any(p => !string.Equals(Path.GetFileName(p), ".keep.tmp", StringComparison.OrdinalIgnoreCase)),
                "No leftover .tmp files should remain after save.");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestHistoricalAttachmentPruningAsync()
    {
        var tempDir = CreateTempDir("AiCoreP1_1C");
        try
        {
            using var store = new AiConversationStore(tempDir, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500));
            var messages = new List<AiConversationMessage>();
            var bigText1 = new string('甲', 600);
            var bigText2 = new string('乙', 600);

            // Turn 1 (oldest): binary + text + missing file
            var bin1 = new AiAttachment { FileName = "old1.png", Kind = AiAttachmentKind.Image, MediaType = "image/png", Size = 100, Data = new byte[100] };
            var txt1 = new AiAttachment { FileName = "old1.txt", Kind = AiAttachmentKind.Text, MediaType = "text/plain", Size = bigText1.Length, Text = bigText1 };
            var missingHist = new AiAttachment { FileName = "gone.png", Kind = AiAttachmentKind.Image, MediaType = "image/png", Size = 50, StorageFileName = $"{Guid.NewGuid():N}.bin", StorageDirectory = store.AttachmentsDirectory };
            await store.PersistAttachmentsAsync([bin1, txt1]);
            messages.Add(new AiConversationMessage { Role = "user", Content = "第一轮", Attachments = [bin1, txt1, missingHist] });
            messages.Add(new AiConversationMessage { Role = "assistant", Content = "回答1" });

            // Turn 2: binary + text (within budget if current has binary)
            var bin2 = new AiAttachment { FileName = "recent.png", Kind = AiAttachmentKind.Image, MediaType = "image/png", Size = 80, Data = new byte[80] };
            var txt2 = new AiAttachment { FileName = "recent.txt", Kind = AiAttachmentKind.Text, MediaType = "text/plain", Size = bigText2.Length, Text = bigText2 };
            await store.PersistAttachmentsAsync([bin2, txt2]);
            messages.Add(new AiConversationMessage { Role = "user", Content = "第二轮", Attachments = [bin2, txt2] });
            messages.Add(new AiConversationMessage { Role = "assistant", Content = "回答2" });

            // Turn 3 (current): binary
            var bin3 = new AiAttachment { FileName = "current.png", Kind = AiAttachmentKind.Image, MediaType = "image/png", Size = 60, Data = new byte[60] };
            await store.PersistAttachmentsAsync([bin3]);
            messages.Add(new AiConversationMessage { Role = "user", Content = "第三轮", Attachments = [bin3] });

            var built = await AiChatSettingsViewModel.BuildRequestMessagesAsync(
                [new AiChatMessage("system", "sys")],
                messages,
                store,
                maxBinaryAttachmentUserTurns: 2,
                maxHistoricalBinaryBytes: 1024,
                maxHistoricalTextChars: 700,
                historicalTextPreviewChars: 50);

            Assert(built.Length == 6, $"Expected 6 messages (1 sys + 5 conv), got {built.Length}");
            // Oldest turn (index 1): binary omitted, text truncated, missing degraded
            var turn1Contents = built[1].Contents!;
            Assert(turn1Contents[0] is AiTextContent t1b && t1b.Text.Contains("已省略原始二进制内容", StringComparison.Ordinal),
                "Oldest turn binary beyond 2-turn cap must be degraded to placeholder.");
            Assert(turn1Contents[1] is AiTextContent t1t && t1t.Text.Contains("已裁剪", StringComparison.Ordinal) && t1t.Text.Contains("前 50 字预览", StringComparison.Ordinal),
                "Oldest turn text exceeding budget must be truncated to preview.");
            Assert(turn1Contents[2] is AiTextContent, "Oldest missing attachment must not throw (turn omitted).");
            // Recent historical turn (index 3): binary kept, full text kept
            var turn2Contents = built[3].Contents!;
            Assert(turn2Contents[0] is AiDataContent, "Second most recent binary turn must remain AiDataContent.");
            Assert(turn2Contents[1] is AiTextContent t2t && t2t.Text.Contains(bigText2, StringComparison.Ordinal),
                "Most recent historical text within 700 chars must stay intact.");
            // Current turn (index 5): always full binary
            Assert(built[5].Contents![0] is AiDataContent, "Current turn binary must always be included.");

            // Historical missing binary within allowed turn budget degrades cleanly without throwing.
            var histMissingAllowed = new List<AiConversationMessage>
            {
                new() { Role = "user", Content = "历史缺失", Attachments = [missingHist] },
                new() { Role = "assistant", Content = "ok" },
                new() { Role = "user", Content = "新问题" }
            };
            var builtMissingHist = await AiChatSettingsViewModel.BuildRequestMessagesAsync(
                [], histMissingAllowed, store);
            Assert(builtMissingHist[0].Contents![0] is AiTextContent mht && mht.Text.Contains("本地文件缺失", StringComparison.Ordinal),
                "Missing historical file inside allowed turn budget must degrade to missing placeholder.");

            // Current turn missing binary must throw clear InvalidDataException.
            var currentMissing = new List<AiConversationMessage>
            {
                new() { Role = "user", Content = "当前缺失", Attachments = [missingHist] }
            };
            await AssertThrowsAsync<InvalidDataException>(
                () => AiChatSettingsViewModel.BuildRequestMessagesAsync([], currentMissing, store),
                "Missing current-turn attachment must throw InvalidDataException.");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private sealed class TurnClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private static async Task TestCaptureTurnDelayedFinalDoesNotResetSilenceAsync()
    {
        foreach (var duration in new[] { TimeSpan.FromMilliseconds(220), TimeSpan.FromSeconds(3) })
        {
            var clock = new TurnClock();
            var turn = new AiVoiceConversationService.CaptureTurn(duration, timeProvider: clock);
            var started = clock.GetTimestamp();
            turn.OnSpeechActivity();
            var delay = TimeSpan.FromMilliseconds(120);
            clock.Advance(delay);
            turn.OnText("你好世界", isFinal: true);
            clock.Advance(duration - delay - TimeSpan.FromTicks(1));
            Assert(turn.CheckCompletion(started) is null, "Final ended the turn too early.");
            clock.Advance(TimeSpan.FromTicks(1));
            Assert(turn.CheckCompletion(started) == AiVoiceConversationService.TurnWaitResult.SilenceAfterSpeech,
                "Delayed final moved the original silence deadline.");
            var result = await turn.WaitForSilenceAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(result == AiVoiceConversationService.TurnWaitResult.SilenceAfterSpeech &&
                   turn.GetText() == "你好世界", "Silence completion lost final text.");

            var partial = new AiVoiceConversationService.CaptureTurn(duration, timeProvider: clock);
            started = clock.GetTimestamp();
            partial.OnText("你", isFinal: false);
            clock.Advance(delay);
            partial.OnText("你好", isFinal: false);
            clock.Advance(duration - delay);
            Assert(partial.CheckCompletion(started) is null, "New partial must refresh the deadline.");
            partial.OnText("你好", isFinal: false);
            clock.Advance(delay);
            Assert(partial.CheckCompletion(started) == AiVoiceConversationService.TurnWaitResult.SilenceAfterSpeech,
                "Repeated identical partial must not refresh the deadline.");
        }
    }

    private static void TestSafeZipAndSpeechInstaller()
    {
        var tempDir = CreateTempDir("AiCoreP1_3A");
        try
        {
            var limits = new ZipExtractionLimits(MaxEntryCount: 16, MaxSingleEntryBytes: 1024, MaxTotalUncompressedBytes: 2048);

            // 1. ZipSlip rejected
            var zipSlipPath = Path.Combine(tempDir, "slip.zip");
            CreateZip(zipSlipPath, [("../evil.txt", Encoding.UTF8.GetBytes("bad"))]);
            var thrownSlip = false;
            try { SafeZipExtractor.ExtractToDirectorySafely(zipSlipPath, Path.Combine(tempDir, "out1"), limits); }
            catch (InvalidDataException) { thrownSlip = true; }
            Assert(thrownSlip, "ZipSlip archive must be rejected.");

            // 2. Duplicate entry rejected
            var dupPath = Path.Combine(tempDir, "dup.zip");
            CreateZip(dupPath, [("a.txt", [1]), ("a.txt", [2])]);
            var thrownDup = false;
            try { SafeZipExtractor.ExtractToDirectorySafely(dupPath, Path.Combine(tempDir, "out2"), limits); }
            catch (InvalidDataException) { thrownDup = true; }
            Assert(thrownDup, "Duplicate entry archive must be rejected.");

            // 3. ZipBomb byte cap rejected
            var bombPath = Path.Combine(tempDir, "bomb.zip");
            CreateZip(bombPath, [("big.bin", new byte[1500])]);
            var thrownBomb = false;
            try { SafeZipExtractor.ExtractToDirectorySafely(bombPath, Path.Combine(tempDir, "out3"), limits); }
            catch (InvalidDataException) { thrownBomb = true; }
            Assert(thrownBomb, "Oversized archive entry must be rejected.");

            // 4. Cancellation honored
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = false;
            try { SafeZipExtractor.ExtractToDirectorySafely(dupPath, Path.Combine(tempDir, "out4"), limits, cts.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Assert(canceled, "Canceled extraction must throw OperationCanceledException.");

            // 5. SpeechDependencyInstaller valid install + rollback on corrupted replacement
            var depRoot = Path.Combine(tempDir, "deps");
            var modelTarget = Path.Combine(depRoot, "SenseVoiceSmall ONNX (INT8 Quantized)");
            var validZip = Path.Combine(tempDir, "valid-model.zip");
            CreateZip(validZip,
            [
                ("SenseVoice/copyright.txt", Encoding.UTF8.GetBytes("Officially certified by SystemTools - SenseVoiceSmall")),
                ("SenseVoice/model_quant.onnx", [1, 2, 3]),
                ("SenseVoice/am.mvn", [4, 5]),
                ("SenseVoice/tokens.json", Encoding.UTF8.GetBytes("[]")),
                ("SenseVoice/config.yaml", Encoding.UTF8.GetBytes("a: 1"))
            ]);
            var stopCalls = 0;
            SpeechDependencyInstaller.InstallModelArchiveCore(
                validZip,
                depRoot,
                modelTarget,
                () => { stopCalls++; return Task.CompletedTask; },
                limits);
            Assert(stopCalls == 1, "Installer must invoke stopRunningWorkerAsync before swapping target directory.");
            Assert(SpeechDependencyInstaller.IsValidSpeechModelDirectory(modelTarget), "Valid model must be installed.");

            var badZip = Path.Combine(tempDir, "bad-model.zip");
            CreateZip(badZip, [("SenseVoice/copyright.txt", Encoding.UTF8.GetBytes("invalid"))]);
            var badRejected = false;
            try
            {
                SpeechDependencyInstaller.InstallModelArchiveCore(
                    badZip, depRoot, modelTarget, null, limits);
            }
            catch (InvalidDataException) { badRejected = true; }
            Assert(badRejected, "Corrupt replacement archive must fail validation.");
            Assert(SpeechDependencyInstaller.IsValidSpeechModelDirectory(modelTarget),
                "Existing installed model must remain intact after failed replacement.");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task TestVoskStopAndUnloadAsync()
    {
        using var speechService = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);
        // Safe no-op when no worker loaded and does not dispose service.
        await speechService.StopAndUnloadWorkerAsync();
        await speechService.StopAndUnloadWorkerAsync();
        Assert(!speechService.IsModelLoaded && !speechService.IsDictationActive,
            "Service state must remain clean after StopAndUnloadWorkerAsync.");
    }

    private static async Task TestVoskWorkerAutoUpdateAsync()
    {
        Assert(SpeechDependencyInstaller.VoskWorkerMd5 == "4e7e14f322f47eda53e83aed472ca5ae",
            "VoskWorkerMd5 must match uploaded package MD5.");
        Assert(SpeechDependencyInstaller.VoskWorkerUrl ==
               "https://livefile.xesimg.com/programme/python_assets/4e7e14f322f47eda53e83aed472ca5ae.zip",
            "VoskWorkerUrl must point to uploaded package URL.");

        var package = TrustedPackages.Get(SpeechDependencyInstaller.VoskWorkerMd5);
        Assert(package.Size == 51_397_659 &&
               package.Sha256 == "e53465d520b236961f06ba0e71e2685266d4d3a1c4ec51b84e8f69a666ca047f",
            "Worker verification catalog does not match the uploaded release.");

        // 1. Button text transitions
        Assert(SystemToolsSettingsViewModel.ResolveVoskWorkerButtonText(false, false, false) == "点击下载（51 MB）",
            "Uninstalled button text mismatch.");
        Assert(SystemToolsSettingsViewModel.ResolveVoskWorkerButtonText(true, true, false) == "点击更新（51 MB）",
            "Outdated installed button text must be 点击更新（51 MB）.");
        Assert(SystemToolsSettingsViewModel.ResolveVoskWorkerButtonText(true, true, true) == "正在自动更新…",
            "Auto-updating button text mismatch.");
        Assert(SystemToolsSettingsViewModel.ResolveVoskWorkerButtonText(true, false, false) == "已安装（最新）",
            "Up-to-date button text mismatch.");

        var tempDir = CreateTempDir("AiCoreP1_3C");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var depRoot = Path.Combine(tempDir, "deps");
            var workerDir = Path.Combine(depRoot, "VoskWorker");
            using var configHandler = new MainConfigHandler(Path.Combine(tempDir, "cfg"));
            using var speechService = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);

            var downloadCalls = 0;
            // 2. Not installed -> must NOT auto-download.
            using (var notInstalledUpdater = new VoskWorkerAutoUpdateService(
                       configHandler,
                       speechService,
                       NullLogger<VoskWorkerAutoUpdateService>.Instance,
                       () => depRoot,
                       () => workerDir,
                       SpeechDependencyInstaller.VoskWorkerUrl,
                       SpeechDependencyInstaller.VoskWorkerMd5,
                       TimeSpan.Zero,
                       (_, _, _, _, _, _) => { downloadCalls++; return Task.CompletedTask; }))
            {
                Assert(!await notInstalledUpdater.RunOnceAsync(), "Must skip when VoskWorker is not installed.");
                Assert(downloadCalls == 0, "Must never download for users without VoskWorker.");
                Assert(string.IsNullOrEmpty(configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5),
                    "Attempt marker must remain empty when never installed.");
            }

            // Seed legacy VoskWorker (all required files, no version marker).
            Directory.CreateDirectory(workerDir);
            string[] workerFiles =
            [
                "SystemTools.VoskWorker.exe",
                "SystemTools.VoskWorker.dll",
                "Vosk.dll",
                "libvosk.dll",
                "Microsoft.ML.OnnxRuntime.dll",
                "onnxruntime.dll",
                "KaldiNativeFbankSharp.dll",
                "kaldi-native-fbank.dll",
                "hostfxr.dll",
                "coreclr.dll"
            ];
            foreach (var f in workerFiles)
            {
                await File.WriteAllBytesAsync(Path.Combine(workerDir, f), [1, 2, 3]);
            }

            Assert(SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(workerDir),
                "Legacy VoskWorker without marker must be detected as needing update.");

            // 3. Offline network failure: records one-time attempt, keeps legacy worker, shows 点击更新, does not retry next launch.
            var failedCalls = 0;
            using (var failingUpdater = new VoskWorkerAutoUpdateService(
                       configHandler,
                       speechService,
                       NullLogger<VoskWorkerAutoUpdateService>.Instance,
                       () => depRoot,
                       () => workerDir,
                       SpeechDependencyInstaller.VoskWorkerUrl,
                       SpeechDependencyInstaller.VoskWorkerMd5,
                       TimeSpan.Zero,
                       (_, _, _, _, _, _) =>
                       {
                           failedCalls++;
                           throw new HttpRequestException("offline");
                       }))
            {
                Assert(!await failingUpdater.RunOnceAsync(), "Offline attempt should return false.");
                Assert(failedCalls == 1, "Expected 1 network attempt.");
                Assert(configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5 == SpeechDependencyInstaller.VoskWorkerMd5,
                    "Failed network attempt must record LastVoskWorkerAutoUpdateAttemptMd5.");
                Assert(SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(workerDir),
                    "Worker must still need update after failed attempt so UI shows 点击更新.");
                Assert(!await failingUpdater.RunOnceAsync(), "Second launch must not auto-retry failed MD5.");
                Assert(failedCalls == 1, "Must not re-attempt after offline failure recorded.");
            }

            // 4. Busy defer: does NOT record permanent attempt so next idle launch can succeed.
            configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5 = string.Empty;
            using (var busyUpdater = new VoskWorkerAutoUpdateService(
                       configHandler,
                       speechService,
                       NullLogger<VoskWorkerAutoUpdateService>.Instance,
                       () => depRoot,
                       () => workerDir,
                       SpeechDependencyInstaller.VoskWorkerUrl,
                       SpeechDependencyInstaller.VoskWorkerMd5,
                       TimeSpan.Zero,
                       (_, _, _, _, _, _) => throw new SpeechWorkerBusyException("busy")))
            {
                Assert(!await busyUpdater.RunOnceAsync(), "Busy worker should defer cleanly.");
                Assert(string.IsNullOrEmpty(configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5),
                    "Busy defer must not permanently suppress future idle auto-update.");
            }

            // 5. Successful silent upgrade via InstallWorkerArchiveCore writes marker & marks up-to-date.
            var newWorkerZip = Path.Combine(tempDir, "new-worker.zip");
            CreateZip(
                newWorkerZip,
                workerFiles.Select(f => ($"VoskWorker/{f}", new byte[] { 9, 8, 7 })).ToArray());
            var stateEvents = 0;
            using (var okUpdater = new VoskWorkerAutoUpdateService(
                       configHandler,
                       speechService,
                       NullLogger<VoskWorkerAutoUpdateService>.Instance,
                       () => depRoot,
                       () => workerDir,
                       SpeechDependencyInstaller.VoskWorkerUrl,
                       SpeechDependencyInstaller.VoskWorkerMd5,
                       TimeSpan.Zero,
                       (_, expectedMd5, root, target, canSwap, ct) =>
                       {
                           SpeechDependencyInstaller.InstallWorkerArchiveCore(
                               newWorkerZip,
                               root,
                               target,
                               stopRunningWorkerAsync: null,
                               SpeechDependencyInstaller.WorkerExtractionLimits,
                               packageMd5: expectedMd5,
                               canSwapNow: canSwap,
                               cancellationToken: ct);
                           return Task.CompletedTask;
                       }))
            {
                okUpdater.StateChanged += (_, _) => stateEvents++;
                Assert(await okUpdater.RunOnceAsync(), "Idle silent update must succeed.");
                Assert(stateEvents >= 2, $"Expected StateChanged start+end events, got {stateEvents}.");
                Assert(!okUpdater.IsUpdating, "IsUpdating must be false after completion.");
                Assert(SpeechDependencyInstaller.IsDownloadedWorkerUpToDate(workerDir),
                    "Marker file must mark downloaded worker as up-to-date.");
                Assert(!SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(workerDir),
                    "Up-to-date worker must no longer need update.");
                Assert(!okUpdater.ShouldAttemptSilentUpdate(),
                    "Up-to-date worker must not trigger auto-update again.");
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            TryDeleteDir(tempDir);
        }
    }

    private static void TestWaveformReduceMotionGating()
    {
        // Normal motion always keeps timer running.
        Assert(SystemTools.Views.VoiceWaveformControl.ShouldKeepTimerRunning(
                   reduceMotion: false, isListening: false, 0, 0, 0, 0, 0),
            "Normal motion mode must keep timer running.");
        // Reduce motion + idle + settled -> stops timer (0% idle CPU).
        Assert(!SystemTools.Views.VoiceWaveformControl.ShouldKeepTimerRunning(
                   reduceMotion: true, isListening: false, 0, 0, 0, 0, 0),
            "Reduce motion idle settled state must stop timer.");
        Assert(!SystemTools.Views.VoiceWaveformControl.ShouldKeepTimerRunning(
                   reduceMotion: true, isListening: false, 0, 0, 1, 1, 0),
            "Reduce motion paused settled state must stop timer.");
        // Reduce motion + active audio level -> runs timer to animate level decay.
        Assert(SystemTools.Views.VoiceWaveformControl.ShouldKeepTimerRunning(
                   reduceMotion: true, isListening: true, 0.4, 0.1, 0, 0, 0),
            "Reduce motion listening with changing audio level must run timer.");
        Assert(SystemTools.Views.VoiceWaveformControl.ShouldKeepTimerRunning(
                   reduceMotion: true, isListening: true, 0.3, 0.3, 0, 0, 0),
            "Reduce motion listening with sustained audio level must run timer.");
    }

    private static void TestStreamingRenderInterval()
    {
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(0) == 60, "0 chars -> 60ms");
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(500) == 60, "500 chars -> 60ms");
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(501) == 120, "501 chars -> 120ms");
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(1500) == 120, "1500 chars -> 120ms");
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(2500) == 200, "2500 chars -> 200ms");
        Assert(AiChatSettingsViewModel.GetStreamingRenderIntervalMs(4500) == 300, "4500 chars -> 300ms");
    }

    private static void TestWindowAndOverlayLayoutClamping()
    {
        // Floating window on 1366x768 @ 100% DPI -> clamps height <= 768 * 0.86
        var smallBounds = SystemTools.Views.AiChatFloatingWindow.CalculateInitialWindowBounds(
            new Avalonia.PixelRect(0, 0, 1366, 728), 1.0);
        Assert(smallBounds.Width <= 820 && smallBounds.Height <= 728 * 0.86 + 0.1,
            $"Small screen bounds exceeded: {smallBounds.Width}x{smallBounds.Height}");
        Assert(smallBounds.Position.X >= 0 && smallBounds.Position.Y >= 0,
            "Floating window position must stay inside working area.");

        // Floating window on 1920x1080 @ 150% DPI (1280x720 logical)
        var hiDpiBounds = SystemTools.Views.AiChatFloatingWindow.CalculateInitialWindowBounds(
            new Avalonia.PixelRect(0, 0, 1920, 1020), 1.5);
        Assert(hiDpiBounds.Width <= 820 && hiDpiBounds.Height <= (1020 / 1.5) * 0.86 + 0.1,
            $"HiDPI bounds exceeded: {hiDpiBounds.Width}x{hiDpiBounds.Height}");

        // Overlay top-docked @ 150% DPI: physical-pixel centering, expand downward
        var topLayout = SystemTools.Views.AiVoiceConversationOverlayWindow.CalculateOverlayLayout(
            anchorPosition: new Avalonia.PixelPoint(600, 10),
            anchorWidthDip: 400,
            anchorHeightDip: 60,
            desiredWidthDip: 480,
            desiredHeightDip: 260,
            workingArea: new Avalonia.PixelRect(0, 0, 1920, 1020),
            scaling: 1.5);
        Assert(!topLayout.ExpandUpward, "Top-docked overlay must expand downward.");
        Assert(topLayout.Position.X == 540, $"Expected 150% DPI centered X=540, got {topLayout.Position.X}.");
        Assert(topLayout.Position.Y == 10, $"Expected top Y=10, got {topLayout.Position.Y}.");

        // Overlay bottom-docked: must expand upward and stay inside screen
        var bottomLayout = SystemTools.Views.AiVoiceConversationOverlayWindow.CalculateOverlayLayout(
            anchorPosition: new Avalonia.PixelPoint(500, 960),
            anchorWidthDip: 400,
            anchorHeightDip: 60,
            desiredWidthDip: 480,
            desiredHeightDip: 500,
            workingArea: new Avalonia.PixelRect(0, 0, 1920, 1020),
            scaling: 1.0);
        Assert(bottomLayout.ExpandUpward, "Bottom-docked overlay must expand upward.");
        Assert(bottomLayout.Position.Y + bottomLayout.Height <= 1020,
            $"Bottom overlay clipped past bottom: y={bottomLayout.Position.Y}, h={bottomLayout.Height}");
        Assert(bottomLayout.Position.Y >= 12,
            $"Bottom overlay clipped past top: y={bottomLayout.Position.Y}");

        // Oversized approval card clamps to working area height
        var clamped = SystemTools.Views.AiVoiceConversationOverlayWindow.CalculateOverlayLayout(
            anchorPosition: new Avalonia.PixelPoint(500, 50),
            anchorWidthDip: 400,
            anchorHeightDip: 60,
            desiredWidthDip: 480,
            desiredHeightDip: 2000,
            workingArea: new Avalonia.PixelRect(0, 0, 1920, 800),
            scaling: 1.0);
        Assert(clamped.Height <= 800 - 24 + 0.1,
            $"Oversized overlay must clamp to working area height; got {clamped.Height}");
    }

    private static async Task TestUrlNormalizationAndConnectionTestAsync()
    {
        Assert(OpenAiCompatibleService.NormalizeBaseApiUri("https://api.deepseek.com/v1").ToString()
               == "https://api.deepseek.com/v1/", "Standard /v1 URL mismatch.");
        Assert(OpenAiCompatibleService.NormalizeBaseApiUri("https://api.deepseek.com/v1/chat/completions").ToString()
               == "https://api.deepseek.com/v1/", "Must strip /chat/completions suffix.");
        Assert(OpenAiCompatibleService.NormalizeBaseApiUri("https://api.deepseek.com/v1/CHAT/COMPLETIONS/").ToString()
               == "https://api.deepseek.com/v1/", "Must strip case-insensitive /chat/completions/ suffix.");
        Assert(OpenAiCompatibleService.NormalizeBaseApiUri("https://example.com/proxy/v1/models/").ToString()
               == "https://example.com/proxy/v1/", "Must strip /models/ suffix.");

        var tempDir = CreateTempDir("AiCoreP2_5A");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            using var server = new MockOpenAiServer();
            using var configHandler = new MainConfigHandler(tempDir);
            configHandler.Data.EnableAiService = true;
            // Deliberately include /chat/completions suffix to verify end-to-end normalization.
            configHandler.Data.AiApiUrl = server.BaseUrl + "/chat/completions";
            configHandler.Data.AiModel = "ping-model";
            configHandler.Data.AiApiKey = "sk-test";

            server.Handler = async ctx =>
            {
                Assert(ctx.Request.Url!.AbsolutePath == "/v1/chat/completions",
                    $"Expected normalized path /v1/chat/completions, got {ctx.Request.Url!.AbsolutePath}");
                await WriteJsonAsync(
                    ctx.Response,
                    "{\"id\":\"t1\",\"model\":\"ping-model\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}");
            };

            using var aiService = new OpenAiCompatibleService(configHandler);
            var okResult = await aiService.TestConnectionAsync();
            Assert(okResult.Model == "ping-model" && okResult.ReplyPreview == "OK",
                $"Unexpected test connection result: {okResult}");

            server.Handler = async ctx =>
            {
                ctx.Response.StatusCode = 401;
                var err = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"invalid key\"}}");
                await ctx.Response.OutputStream.WriteAsync(err);
                ctx.Response.Close();
            };
            await AssertThrowsAsync<HttpRequestException>(
                () => aiService.TestConnectionAsync(),
                "401 response must throw HttpRequestException.");
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            TryDeleteDir(tempDir);
        }
    }

    private static void TestPromptCleanupAndWakeSettings()
    {
        var promptService = new AiPromptService(CreateExactTimeService());
        var textPrompt = promptService.LoadSystemPrompt(false);
        var voicePrompt = promptService.LoadSystemPrompt(true);
        Assert(!textPrompt.Contains(@"\.", StringComparison.Ordinal) &&
               !voicePrompt.Contains(@"\.", StringComparison.Ordinal),
            "Prompts must not contain redundant '\\.' escapes.");
        Assert(voicePrompt.Contains("免除第 6 条", StringComparison.Ordinal) &&
               voicePrompt.Contains("50 字以内", StringComparison.Ordinal),
            "Voice wake prompt must exempt rule 6 to avoid conflicting with 50-char limit.");

        var config = new MainConfigData();
        Assert(Math.Abs(config.AiWakeWordConfidenceThreshold - 0.2) < 0.001, "Default threshold must be 0.2.");
        Assert(config.EnableAiWakeTone, "EnableAiWakeTone must default to true.");
        config.AiWakeWordConfidenceThreshold = 0.01;
        Assert(Math.Abs(config.AiWakeWordConfidenceThreshold - 0.1) < 0.001, "Lower threshold clamp must be 0.1.");
        config.AiWakeWordConfidenceThreshold = 1.5;
        Assert(Math.Abs(config.AiWakeWordConfidenceThreshold - 0.9) < 0.001, "Upper threshold clamp must be 0.9.");

        var chime = AiVoiceConversationService.BuildWakeChimeWavBytes();
        Assert(chime.Length > 44 && Encoding.ASCII.GetString(chime, 0, 4) == "RIFF" &&
               Encoding.ASCII.GetString(chime, 8, 4) == "WAVE",
            "Wake chime must be a valid RIFF/WAVE PCM buffer.");
    }

    private static void CreateZip(string path, IReadOnlyList<(string EntryName, byte[] Content)> entries)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            var entry = archive.CreateEntry(entryName);
            using var s = entry.Open();
            s.Write(content, 0, content.Length);
        }
    }

    private static async Task<TException> AssertThrowsAsync<TException>(Func<Task> action, string message)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }

        throw new InvalidOperationException(message);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = 200;
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static async Task WriteSseAsync(HttpListenerResponse response, string ssePayload)
    {
        var bytes = Encoding.UTF8.GetBytes(ssePayload);
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private sealed class MockOpenAiServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public MockOpenAiServer()
        {
            // A port released by TcpListener can still be reserved by HTTP.sys
            // or taken concurrently before HttpListener registers the prefix.
            for (var attempt = 0; ; attempt++)
            {
                var port = FindFreePort();
                BaseUrl = $"http://127.0.0.1:{port}/v1";
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try { _listener.Start(); break; }
                catch (HttpListenerException ex) when (attempt < 7 && ex.ErrorCode is 5 or 32 or 183 or 10048)
                {
                    _listener.Close();
                }
            }
            _loop = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }

        public Func<HttpListenerContext, Task> Handler { get; set; } =
            ctx => WriteJsonAsync(ctx.Response, "{\"data\":[]}");

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (_cts.IsCancellationRequested || !_listener.IsListening)
                {
                    break;
                }

                try
                {
                    await Handler(context);
                }
                catch
                {
                    try { context.Response.Abort(); } catch { }
                }
            }
        }

        private static int FindFreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }
}
