using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.Shared;
using ClassIsland.Shared.Models.Automation;
using ClassIsland.Shared.Models.Management;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools.Actions;
using SystemTools.Controls;
using SystemTools.Models;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    // ClassIsland resolves generic action settings from the keyed provider even when
    // the ActionInfo attribute has no SettingsType. A name-only fake misses this.
    private static ServiceProvider RegisterActionProviders()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAction<ShowDesktopAction, ShortcutKeyNotificationSettingsControl>();
        services.AddAction<ClearAllNotificationsAction, ShortcutKeyNotificationSettingsControl>();
        services.AddAction<FullscreenClockAction, FullscreenClockSettingsControl>();
        var provider = services.BuildServiceProvider();
        IAppHost.Host = CreateProxy<IHost>((method, _) => method.Name == "get_Services" ? provider : null);
        return provider;
    }

    private static async Task TestActionDispatchAsync()
    {
        var backup = IActionService.ActionInfos.ToArray();
        var oldHost = IAppHost.Host;
        try
        {
            IActionService.ActionInfos.Clear();
            using var providers = RegisterActionProviders();
            await TestActionDispatchCoreAsync();
        }
        finally
        {
            IAppHost.Host = oldHost;
            IActionService.ActionInfos.Clear();
            foreach (var (key, value) in backup) IActionService.ActionInfos[key] = value;
        }
    }

    private static async Task TestActionDispatchCoreAsync()
    {
        var approvals = 0;
        var dispatches = 0;
        var requests = 0;
        var allow = true;
        var mode = "complete";
        Task DispatchAsync(ActionSet set)
        {
            dispatches++;
            if (mode == "throw") throw new IOException("Simulated lost host response");
            if (mode == "complete")
                foreach (var item in set.ActionItems) item.SetEndRunning();
            if (mode == "partial") set.ActionItems[0].SetEndRunning();
            return Task.CompletedTask;
        }

        var service = new ClassIslandActionAiService(DispatchAsync, _ => Task.CompletedTask, () => false,
            () => new ManagementPolicy(), () => new ManagementCredentialConfig(),
            NullLogger<ClassIslandActionAiService>.Instance);
        using var scenario = new ChatScenario(actions: service, confirmAction: _ =>
        {
            approvals++;
            return Task.FromResult(allow);
        });
        var chat = scenario.Chat;
        var messages = scenario.Conversation.Messages;
        var emptySystemMessages = 0;
        scenario.Server.Handler = async context =>
        {
            requests++;
            using var body = await JsonDocument.ParseAsync(context.Request.InputStream);
            Assert(body.RootElement.GetProperty("messages").EnumerateArray()
                .Count(m => m.GetProperty("role").GetString() == "system") == 1, "Gateway received more than one system message.");
            emptySystemMessages += body.RootElement.GetProperty("messages").EnumerateArray().Count(m =>
                m.GetProperty("role").GetString() == "system" && string.IsNullOrWhiteSpace(m.GetProperty("content").GetString()));
            await SendTextAsync(context.Response, "model answer");
        };

        const string command = "打开沉浸式时钟";
        scenario.Config.Data.AiModel = "";
        chat.InputText = command;
        await chat.SendAsync();
        Assert(approvals == 1 && dispatches == 1 && messages.Count == 2, $"Direct route failed: {chat.StatusText}");
        var oldReply = messages[1];
        allow = false;
        await chat.RetryAssistantMessageAsync(oldReply);
        Assert(approvals == 2 && dispatches == 1 && messages[1] == oldReply, "Retry must ask again and respect denial.");
        allow = true;
        await chat.RetryAssistantMessageAsync(oldReply);
        Assert(approvals == 3 && dispatches == 2 && messages[1] != oldReply, "Approved retry must execute exactly once.");
        chat.BeginEditUserMessage(messages[0]);
        messages[0].DraftContent = "请帮我打开沉浸式时钟";
        await chat.CommitEditedUserMessageAsync(messages[0]);
        Assert(approvals == 4 && dispatches == 3 && requests == 0 && !messages[0].IsEditing,
            "Edit must reuse the direct path without a configured model.");

        foreach (var (result, expected) in new[] { ("failed", AiToolOutcome.ActionsFailed), ("throw", AiToolOutcome.ActionsUncertain) })
        {
            mode = result;
            oldReply = messages[1];
            await chat.RetryAssistantMessageAsync(oldReply);
            Assert(messages[1] == oldReply && messages[0].ToolExecutions!.Last().Outcome == expected,
                $"Failed direct action changed the old reply or misreported {result}.");
        }
        scenario.Store.Save();
        var saved = scenario.Reopen();
        Assert(saved.Messages[0].ToolExecutions!.Select(x => x.Outcome).SequenceEqual(new[]
            {
                AiToolOutcome.ActionsCompleted, AiToolOutcome.ActionsDenied, AiToolOutcome.ActionsCompleted,
                AiToolOutcome.ActionsCompleted, AiToolOutcome.ActionsFailed, AiToolOutcome.ActionsUncertain
            }), "Missing or duplicated direct action records.");

        chat.BeginEditUserMessage(messages[0]);
        messages[0].DraftContent = "显示桌面时发出提醒";
        await chat.CommitEditedUserMessageAsync(messages[0]);
        Assert(messages[0].IsEditing && messages[1] == oldReply && chat.StatusText.Contains("模型"),
            "A model-dependent edit without a model must keep the old reply and the edit buffer.");
        scenario.Config.Data.AiModel = "mock";
        await chat.CommitEditedUserMessageAsync(messages[0]);
        await chat.RetryAssistantMessageAsync(messages[1]);
        Assert(requests == 2 && messages[1].Content == "model answer" && approvals == 6, "Settings actions need the model.");
        chat.InputText = "沉浸式时钟？";
        await chat.SendAsync();
        Assert(requests == 3 && approvals == 6, "Question was misrouted.");
        Assert(chat.TryBeginAttachmentUpdate(), "Expected attachment lease.");
        chat.AddPendingAttachments([new AiAttachment
        {
            FileName = "note.txt", Kind = AiAttachmentKind.Text, Text = "test", Size = 4, MediaType = "text/plain"
        }]);
        chat.EndAttachmentUpdate();
        chat.InputText = command;
        await chat.SendAsync();
        await chat.RetryAssistantMessageAsync(messages.Last());
        Assert(requests == 5 && approvals == 6 && emptySystemMessages == 0,
            "Attachment-bearing commands must use the model without an empty system message.");

        // The simulated model requests a two-item batch, then stops streaming halfway through the reply.
        mode = "partial";
        var calls = 0;
        scenario.Server.Handler = ctx => ++calls == 1
            ? SendToolCallAsync(ctx.Response, ClassIslandActionAiService.ExecuteActionsToolName, JsonSerializer.Serialize(new
            {
                summary = "test",
                actions = new[] { new { id = "SystemTools.ShowDesktop" }, new { id = "SystemTools.ShowDesktop" } }
            }))
            : SendTextAsync(ctx.Response, "incomplete", false);
        chat.InputText = "显示桌面时发出提醒";
        await chat.SendAsync();
        Assert(calls == 2 && approvals == 7 && dispatches == 6 &&
               messages[^2].ToolExecutions?.Single().Outcome == AiToolOutcome.ActionsPartial,
            $"Wrong partial action result: {chat.StatusText}");
        scenario.Server.Handler = ctx => SendTextAsync(ctx.Response, "trimmed");
        await chat.RetryAssistantMessageAsync(messages[1]);
        scenario.Store.Save();
        var trimmed = scenario.Reopen();
        Assert(trimmed.Messages.Count == 2 &&
               trimmed.Messages[0].ToolExecutions!.Last().Outcome == AiToolOutcome.ActionsPartial &&
               trimmed.Messages[0].ToolExecutionText.Contains("已被替换"),
            "Replacing an earlier reply erased a later execution result.");
    }
}
