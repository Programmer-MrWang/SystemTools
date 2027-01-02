using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools;
using SystemTools.ConfigHandlers;
using SystemTools.Models;
using SystemTools.Services;
using ClassIsland.Shared.Models.Profile;

namespace AiCoreSmoke;

internal static partial class Program
{
    // Use a real store, HTTP client and dispatcher, without loading the user's profile or executing actions.
    private sealed class ChatScenario : IDisposable
    {
        public string Folder { get; } = CreateTempDir("ChatHistory");
        public MockOpenAiServer Server { get; } = new();
        public MainConfigHandler Config { get; }
        public AiConversationStore Store { get; }
        public AiChatOperationGate Gate { get; } = new();
        public AiChatSettingsViewModel Chat { get; }
        public AiConversation Conversation => Chat.SelectedConversation!;
        private readonly OpenAiCompatibleService _client;
        private readonly VoskSpeechService _speech = new(NullLogger<VoskSpeechService>.Instance);

        public ChatScenario(
            ClassIslandProfileAiService? profile = null,
            ClassIslandActionAiService? actions = null,
            Func<ProfileModificationPreview, Task<bool>>? confirmProfile = null,
            Func<ActionExecutionPreview, Task<bool>>? confirmAction = null)
        {
            Config = new MainConfigHandler(Folder);
            Config.Data.EnableAiService = true;
            Config.Data.AiApiUrl = Server.BaseUrl;
            Config.Data.AiModel = "mock";
            Config.Data.ShareAiRepliesWithClassIslandNotifications = false;
            Store = OpenStore();
            _client = new OpenAiCompatibleService(Config);
            Chat = new AiChatSettingsViewModel(
                Store, _client, new AiPromptService(CreateExactTimeService()), Gate, _speech, Config,
                (SystemToolsNotificationProvider)RuntimeHelpers.GetUninitializedObject(typeof(SystemToolsNotificationProvider)),
                profile ?? CreateProfileAiService(new Profile()), actions ?? CreateActionAiService(),
                confirmProfile ?? (_ => Task.FromResult(false)),
                confirmAction ?? (_ => Task.FromResult(false)));
        }

        public AiChatSettingsViewModel OpenAnotherWindow() =>
            new(Store, _client, new AiPromptService(CreateExactTimeService()), Gate, _speech, Config,
                (SystemToolsNotificationProvider)RuntimeHelpers.GetUninitializedObject(typeof(SystemToolsNotificationProvider)),
                CreateProfileAiService(new Profile()), CreateActionAiService(),
                _ => Task.FromResult(false), _ => Task.FromResult(false));

        private AiConversationStore OpenStore() =>
            new(Folder, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));

        public AiConversation Reopen()
        {
            using var other = OpenStore();
            Assert(other.LastLoadError is null, $"Reload failed: {other.LastLoadError}");
            return other.Conversations.Single(c => c.Id == Conversation.Id);
        }

        public void Dispose()
        {
            Chat.Dispose();
            Store.Dispose();
            _client.Dispose();
            Server.Dispose();
            _speech.Dispose();
            Config.Dispose();
            TryDeleteDir(Folder);
        }
    }

    private static Task SendTextAsync(HttpListenerResponse response, string text, bool complete = true)
    {
        var chunk = new { choices = new[] { new { delta = new { content = text }, finish_reason = complete ? "stop" : null } } };
        return WriteSseAsync(response, "data: " + JsonSerializer.Serialize(chunk) + "\n\n" +
                                       (complete ? "data: [DONE]\n\n" : ""));
    }

    private static async Task TestAttachmentSendLifetimeAsync()
    {
        foreach (var mode in new[] { "stop", "close", "next draft" })
        {
            using var scenario = new ChatScenario();
            var calls = 0;
            scenario.Server.Handler = context =>
            {
                calls++;
                return SendTextAsync(context.Response, "answer");
            };
            var chat = scenario.Chat;
            chat.InputText = "first message";
            Assert(chat.TryBeginAttachmentUpdate(), "Expected attachment lease.");
            chat.AddPendingAttachments([new AiAttachment
            {
                Kind = AiAttachmentKind.Text, FileName = "example.txt", MediaType = "text/plain", Text = "text", Size = 4
            }]);
            chat.EndAttachmentUpdate();
            var entered = false;
            chat.PropertyChanged += (_, e) =>
            {
                if (entered || e.PropertyName != nameof(chat.IsGenerating) || !chat.IsGenerating) return;
                entered = true;
                if (mode == "close") chat.Dispose();
                else if (mode == "stop") chat.StopGeneration();
                else chat.InputText = "next draft";
            };

            await chat.SendAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert(entered && !scenario.Gate.IsBusy && !chat.IsGenerating, $"Stuck generation on {mode}.");
            if (mode == "next draft")
            {
                Assert(calls == 1 && scenario.Conversation.Messages[0].Content == "first message" &&
                       chat.InputText == "next draft", "Saving an attachment cleared the next composer draft.");
                continue;
            }

            Assert(calls == 0 && scenario.Conversation.Messages.Count == 0, $"Request escaped after {mode}.");
            if (mode == "stop")
            {
                Assert(chat.InputText == "first message" && chat.PendingAttachments.Count == 1, "Lost cancelled draft.");
                await chat.SendAsync();
                Assert(calls == 1 && scenario.Conversation.Messages.Count == 2, "Could not resend cancelled draft.");
            }
        }
    }

    private static async Task TestRegenerationBoundariesAsync()
    {
        using var scenario = new ChatScenario();
        var chat = scenario.Chat;
        var store = scenario.Store;
        var conversation = scenario.Conversation;
        conversation.Title = "keep this title";
        var file = new AiAttachment
        {
            Kind = AiAttachmentKind.Text, MediaType = "text/plain", FileName = "used.txt", Size = 4, Text = "data"
        };
        await store.PersistAttachmentsAsync([file]);
        var path = store.TryResolveAttachmentPath(file)!;
        var target = new AiConversationMessage { Content = "second", Attachments = [file] };
        var answer = new AiConversationMessage { Role = "assistant", Content = "old" };
        conversation.Messages.Add(new AiConversationMessage { Content = "first" });
        conversation.Messages.Add(new AiConversationMessage { Role = "assistant", Content = "unchanged" });
        conversation.Messages.Add(target);
        conversation.Messages.Add(answer);
        store.Save();

        var original = JsonSerializer.Serialize(conversation);
        var storageName = file.StorageFileName;
        file.StorageFileName = $"{Guid.NewGuid():N}.txt";
        await chat.RetryAssistantMessageAsync(answer);
        Assert(chat.StatusText.Contains("缺失") && !chat.IsGenerating && !scenario.Gate.IsBusy,
            "Missing target attachment must abort before dispatch.");
        file.StorageFileName = storageName;
        Assert(JsonSerializer.Serialize(conversation) == original && File.Exists(path), "Read failure changed history.");

        scenario.Server.Handler = context => SendTextAsync(context.Response, "new answer");
        chat.BeginEditUserMessage(target);
        target.DraftContent = "new follow-up";
        await chat.CommitEditedUserMessageAsync(target);
        store.Save();
        var saved = scenario.Reopen();
        Assert(saved.Title == "keep this title" && saved.Messages.Count == 4 &&
               saved.Messages[1].Content == "unchanged" && saved.Messages[2].Content == "new follow-up" &&
               saved.Messages[3].Content == "new answer" && File.Exists(path),
            "Editing a later question must keep the prefix, title and target attachment.");

        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Server.Handler = async context =>
        {
            arrived.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SendTextAsync(context.Response, "discard me");
        };
        var retry = chat.RetryAssistantMessageAsync(conversation.Messages.Last());
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(chat.VisibleMessages?.Last().IsStreaming == true && !conversation.Messages.Last().IsStreaming,
                "The temporary response should be visible but not committed.");
            Assert(!chat.CanChangeConversation && scenario.Gate.TryAcquireGeneration(new object()) is null,
                "Second window must not be able to modify a pending generation.");
            store.ScheduleSave();
            var writes = store.DiskWriteCount;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.DiskWriteCount == writes) await Task.Delay(15, timeout.Token);
            Assert(JsonSerializer.Serialize(scenario.Reopen()) == JsonSerializer.Serialize(saved),
                "Automatic save serialized an uncommitted answer.");
            chat.Dispose();
        }
        finally
        {
            release.TrySetResult();
        }

        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        store.Save();
        Assert(!scenario.Gate.IsBusy && File.Exists(path) &&
               JsonSerializer.Serialize(scenario.Reopen()) == JsonSerializer.Serialize(saved),
            "Closing the window must cancel the replacement and preserve the last committed version.");
    }

    private static async Task TestRegenerationAsync(bool edit)
    {
        using var scenario = new ChatScenario();
        var chat = scenario.Chat;
        var store = scenario.Store;
        var conversation = scenario.Conversation;
        var attachment = new AiAttachment
        {
            FileName = "later.txt", Kind = AiAttachmentKind.Text, MediaType = "text/plain", Text = "later", Size = 5
        };
        await store.PersistAttachmentsAsync([attachment]);
        var path = store.TryResolveAttachmentPath(attachment)!;
        var user = new AiConversationMessage { Content = "first" };
        var answer = new AiConversationMessage { Role = "assistant", Content = "old reply" };
        conversation.Title = "original title";
        conversation.Messages.Add(user);
        conversation.Messages.Add(answer);
        conversation.Messages.Add(new AiConversationMessage { Content = "later", Attachments = [attachment] });
        conversation.Messages.Add(new AiConversationMessage { Role = "assistant", Content = "last reply" });
        store.Save();
        var original = JsonSerializer.Serialize(conversation);

        Task Regenerate()
        {
            if (!edit) return chat.RetryAssistantMessageAsync(answer);
            chat.BeginEditUserMessage(user);
            user.DraftContent = "edited";
            return chat.CommitEditedUserMessageAsync(user);
        }

        void AssertUnchanged(string stage)
        {
            Assert(JsonSerializer.Serialize(conversation) == original, $"History changed {stage}.");
            store.Save();
            Assert(File.Exists(path), $"Later attachment was deleted {stage}.");
            Assert(JsonSerializer.Serialize(scenario.Reopen()) == original, $"Persisted history changed {stage}.");
        }

        foreach (var outcome in new[] { "HTTP 500", "cancel", "partial", "length", "content_filter", "success" })
        {
            var started = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scenario.Server.Handler = async context =>
            {
                using var body = await JsonDocument.ParseAsync(context.Request.InputStream);
                started.TrySetResult(body.RootElement.GetProperty("messages").Clone());
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (outcome is "HTTP 500" or "cancel")
                {
                    context.Response.StatusCode = 500;
                    context.Response.Close();
                }
                else if (outcome is "length" or "content_filter")
                {
                    var truncated = new { choices = new[] { new { delta = new { content = "fragment" }, finish_reason = outcome } } };
                    await WriteSseAsync(context.Response, "data: " + JsonSerializer.Serialize(truncated) + "\n\n" +
                        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }
                else
                {
                    await SendTextAsync(context.Response, "replacement", outcome == "success");
                }
            };
            var pending = Regenerate();
            try
            {
                var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var nonSystem = request.EnumerateArray().Where(m => m.GetProperty("role").GetString() != "system").ToList();
                Assert(nonSystem.Count == 1 && nonSystem.Single().GetProperty("content").GetString() == (edit ? "edited" : "first"),
                    "Replacement request must only include the prefix ending at the target user.");
                AssertUnchanged($"during {outcome}");
                if (outcome == "cancel") chat.StopGeneration();
            }
            finally
            {
                release.TrySetResult();
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!chat.IsGenerating && !scenario.Gate.IsBusy, "Generation gate leaked.");
            if (outcome == "success") break;
            AssertUnchanged($"after {outcome}");
            Assert(!edit || user.IsEditing && user.DraftContent == "edited", "Lost the edit buffer on failure.");
        }

        store.Save();
        var saved = scenario.Reopen();
        Assert(saved.Messages.Count == 2 && saved.Messages[0].Id == user.Id &&
               saved.Messages[0].Content == (edit ? "edited" : "first") && saved.Messages[1].Content == "replacement",
            "Successful replacement was not committed.");
        Assert(saved.Title == (edit ? "edited" : "original title") && !user.IsEditing, "Incorrect title or edit state.");
        Assert(!File.Exists(path), "Unreferenced attachment should be removed after successful replacement.");
    }
}
