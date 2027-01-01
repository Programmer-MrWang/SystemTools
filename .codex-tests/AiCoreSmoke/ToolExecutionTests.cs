using System.Net;
using System.Text.Json;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools;
using SystemTools.Models;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static Task SendToolCallAsync(HttpListenerResponse response, string name, string arguments)
    {
        var call = new { index = 0, id = "call_1", type = "function", function = new { name, arguments } };
        var choice = new { delta = new { tool_calls = new[] { call } }, finish_reason = "tool_calls" };
        var json = JsonSerializer.Serialize(new { choices = new[] { choice } });
        return WriteSseAsync(response, "data: " + json + "\n\ndata: [DONE]\n\n");
    }

    private static async Task TestToolExecutionHistoryAsync()
    {
        foreach (var (mode, expected) in new[]
                 {
                     ("complete", AiToolOutcome.ProfileSaved), ("partial", AiToolOutcome.ProfileSaved),
                     ("cancel", AiToolOutcome.ProfileSaved), ("retry", AiToolOutcome.ProfileSaved),
                     ("denied", AiToolOutcome.ProfileDenied), ("rollback", AiToolOutcome.ProfileRolledBack),
                     ("uncertain", AiToolOutcome.ProfileUncertain), ("retryDenied", AiToolOutcome.ProfileDenied),
                     ("retryRollback", AiToolOutcome.ProfileRolledBack)
                 })
        {
            var retry = mode.StartsWith("retry", StringComparison.Ordinal);
            var profile = new Profile { Name = "original" };
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.DefaultGroupGuid, new ClassPlanGroup { Name = "default" });
            profile.ClassPlanGroups.TryAdd(ClassPlanGroup.GlobalGroupGuid, new ClassPlanGroup { Name = "global", IsGlobal = true });
            var saves = 0;
            var service = new ClassIslandProfileAiService(
                () => profile, () => "Test.json",
                () =>
                {
                    saves++;
                    if (mode == "uncertain" || expected == AiToolOutcome.ProfileRolledBack && saves == 1)
                        throw new IOException("simulated write failure");
                },
                () => false, () => new ManagementPolicy(), () => new ManagementCredentialConfig(),
                NullLogger<ClassIslandProfileAiService>.Instance);
            using var scenario = new ChatScenario(service, confirmProfile: _ => Task.FromResult(expected != AiToolOutcome.ProfileDenied));
            var chat = scenario.Chat;
            var read = await service.ExecuteToolAsync(
                new AiToolCall("read", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
                _ => Task.FromResult(false), CancellationToken.None);
            using var doc = JsonDocument.Parse(read);
            var args = JsonSerializer.Serialize(new
            {
                baseRevision = doc.RootElement.GetProperty("revision").GetString(),
                summary = "temporary patch description",
                operations = new[] { new { op = "replace", path = "/Name", value = "temporary new name" } }
            });

            var followUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var partialSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.ConversationContentChanged += (_, _) =>
            {
                if (scenario.Conversation.Messages.LastOrDefault()?.Content == "I was")
                    partialSeen.TrySetResult();
            };
            var hits = 0;
            scenario.Server.Handler = async context =>
            {
                if (++hits == 1)
                {
                    await SendToolCallAsync(context.Response, ClassIslandProfileAiService.PatchProfileToolName, args);
                    return;
                }
                followUp.TrySetResult();
                if (mode == "cancel")
                {
                    context.Response.ContentType = "text/event-stream";
                    context.Response.SendChunked = true;
                    var chunk = "data: {\"choices\":[{\"delta\":{\"content\":\"I was\"}}]}\n\n";
                    await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(chunk));
                    await context.Response.OutputStream.FlushAsync();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    context.Response.Close();
                    return;
                }
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var complete = mode is "complete" or "retryDenied" or "retryRollback";
                await SendTextAsync(context.Response, complete ? "done" : "I was", complete);
            };

            Task generation;
            if (retry)
            {
                scenario.Conversation.Messages.Add(new AiConversationMessage { Content = "change profile" });
                var old = new AiConversationMessage { Role = "assistant", Content = "original reply" };
                scenario.Conversation.Messages.Add(old);
                generation = chat.RetryAssistantMessageAsync(old);
            }
            else
            {
                chat.InputText = "change profile";
                generation = chat.SendAsync();
            }
            try
            {
                await followUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
                scenario.Store.Save();
                var saved = scenario.Reopen().Messages[0];
                Assert(saved.ToolExecutions is [{ Outcome: var actual }] && actual == expected, $"Missing result during {mode}.");
                Assert(saved.ToolExecutions!.Single().IsRetry == retry, "Wrong source of execution.");
                if (mode == "cancel")
                {
                    await partialSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    chat.StopGeneration();
                }
            }
            finally
            {
                release.TrySetResult();
            }
            await generation.WaitAsync(TimeSpan.FromSeconds(5));
            scenario.Store.Save();
            var history = scenario.Reopen().Messages;
            Assert(history[0].ToolExecutions?.Single().Outcome == expected && history[0].HasToolExecutions &&
                   history[0].ToolExecutionText.Contains(AiToolExecution.Describe(expected)), $"Lost {mode} after reload.");
            var expectedSaves = expected switch
            {
                AiToolOutcome.ProfileDenied => 0,
                AiToolOutcome.ProfileRolledBack or AiToolOutcome.ProfileUncertain => 2,
                _ => 1
            };
            Assert(saves == expectedSaves, $"Unexpected save count during {mode}.");
            Assert(history.Count == 2 && history[1].Content == (mode switch
            {
                "complete" => "done",
                _ when retry => "original reply",
                _ => "I was"
            }), $"Reply mismatch after {mode}.");
            var json = File.ReadAllText(Path.Combine(scenario.Folder, "AiConversations.json"));
            Assert(!json.Contains("temporary patch description") && !json.Contains("temporary new name"),
                "Tool arguments must not leak into the saved receipt.");
            var request = await AiChatSettingsViewModel.BuildRequestMessagesAsync([], history, scenario.Store);
            Assert(request.Length == 2 && request[0].Content == "change profile" && request.All(m => m.Role != "tool"),
                "Receipts must not become extra API messages.");
        }
    }
}
