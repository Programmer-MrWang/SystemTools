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
using SystemTools.Services;
using SystemTools.Shared;

namespace AiCoreSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        RunTest("P0-1 Local route blocks reverse/negation, questions, generic short keywords, and keeps full tools", TestLocalActionRouteSafetyAndTools);
        await RunAsyncTest("P0-2 Dictation stop/send preserves delayed trailing final result and cancel discards stale events", TestDictationStopPreservesTrailingFinalAsync);
        await RunAsyncTest("P0-3 OpenAI compatible service handles empty args, finish_reason, missing index, reasoning, array content, and timeouts", TestOpenAiCompatibleProtocolAndTimeoutsAsync);
        await RunAsyncTest("P0-4 Profile patch partitioning preserves RFC 6902 order and enforces policy before confirmation", TestProfilePatchOrderingAndEarlyPolicyAsync);
        await RunAsyncTest("M2 CaptureTurn enforces no-speech timeout, silence completion, and max turn duration", TestCaptureTurnTimeoutsAsync);
        RunTest("M3 ChildProcessJob and VoskSpeechService.ShutdownProcess terminate child processes synchronously", TestChildProcessJobAndShutdown);
        RunTest("M4 KeywordSpeechService rapid lifecycle and empty recognizer fallback stay safe", TestKeywordSpeechLifecycleSafety);
        await RunAsyncTest("M5 AiChatSettingsViewModel syncs config across windows and retains tool side-effect audit record", TestViewModelConfigSyncAndToolAuditRetentionAsync);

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
            null!,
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
        var backup = IActionService.ActionInfos.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        try
        {
            IActionService.ActionInfos.Clear();
            RegisterAction("SystemTools.FullscreenClock", "沉浸式时钟");
            RegisterAction("SystemTools.ShowDesktop", "显示桌面");
            RegisterAction("SystemTools.ClearAllNotifications", "清除全部提醒");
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

            // 3. Valid direct commands still route directly.
            (string Input, string ExpectedId)[] validDirect =
            [
                ("显示桌面", "SystemTools.ShowDesktop"),
                ("请帮我显示桌面", "SystemTools.ShowDesktop"),
                ("帮我打开沉浸式时钟", "SystemTools.FullscreenClock"),
                ("请帮我打开沉浸式时钟吧", "SystemTools.FullscreenClock"),
                ("打开显示桌面", "SystemTools.ShowDesktop"),
                ("清除全部提醒", "SystemTools.ClearAllNotifications")
            ];
            foreach (var (input, expectedId) in validDirect)
            {
                var route = service.ResolveLocalRoute(input);
                Assert(route is not null && route.ActionId == expectedId && route.CanExecuteDirectly,
                    $"Valid direct input '{input}' expected direct route to {expectedId}, got {route}");
            }

            // 4. Non-direct route hint keeps ALL 4 discovery + execution tools.
            var cancelRoute = service.ResolveLocalRoute("请帮我取消关机计划");
            Assert(cancelRoute is not null && cancelRoute.ActionId == "SystemTools.CancelShutdown" && !cancelRoute.CanExecuteDirectly,
                "Expected non-direct hint for '请帮我取消关机计划'.");
            using var routeCtxDoc = JsonDocument.Parse(cancelRoute!.ContextMessage);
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
            var store = new AiConversationStore();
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

        // Case 3: Continuous background noise keeps refreshing activity -> MaxDurationReached
        var noisyTurn = new AiVoiceConversationService.CaptureTurn(
            silenceDuration: TimeSpan.FromMilliseconds(120),
            noSpeechTimeout: TimeSpan.FromMilliseconds(500),
            maxTurnDuration: TimeSpan.FromMilliseconds(180));
        using var noiseCts = new CancellationTokenSource();
        var noiseTask = Task.Run(async () =>
        {
            while (!noiseCts.IsCancellationRequested)
            {
                noisyTurn.OnSpeechActivity();
                await Task.Delay(25);
            }
        });
        try
        {
            var noisyResult = await noisyTurn.WaitForSilenceAsync(CancellationToken.None);
            Assert(noisyResult == AiVoiceConversationService.TurnWaitResult.MaxDurationReached,
                $"Expected MaxDurationReached, got {noisyResult}");
        }
        finally
        {
            noiseCts.Cancel();
            try { await noiseTask; } catch { }
        }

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

            var store = new AiConversationStore();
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
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public MockOpenAiServer()
        {
            var port = FindFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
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
