using SystemTools.Models;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task TestLastConversationAsync()
    {
        using var scenario = new ChatScenario();
        using var other = scenario.OpenAnotherWindow();
        var first = scenario.Conversation;
        Assert(ReferenceEquals(other.SelectedConversation, first), "The windows did not share a conversation.");
        other.InputText = "remove this draft";
        Assert(other.TryBeginAttachmentUpdate(), "Unable to add a draft.");
        var file = new AiAttachment { FileName = "draft.txt", Text = "draft", Kind = AiAttachmentKind.Text };
        other.AddPendingAttachments([file]);
        other.EndAttachmentUpdate();
        var observedEmptyList = false;
        var changes = 0;
        scenario.Store.Conversations.CollectionChanged += (_, _) =>
        {
            observedEmptyList |= scenario.Store.Conversations.Count == 0;
            changes++;
        };
        await scenario.Chat.DeleteConversationAsync(first);
        Assert(!observedEmptyList && changes == 1, "Deletion exposed a transient empty list to the history view.");
        Assert(!scenario.Store.DeleteConversation(first, replaceIfLast: true) && changes == 1, "A stale delete replaced the current conversation.");
        Assert(scenario.Store.Conversations.Count == 1 && scenario.Conversation != first &&
            ReferenceEquals(scenario.Conversation, other.SelectedConversation), "Orphaned second window.");
        Assert(other.InputText == "" && other.PendingAttachments.Count == 0, "Deleted draft moved to the new conversation.");
        scenario.Server.Handler = ctx => SendTextAsync(ctx.Response, "received");
        other.InputText = "new conversation";
        Assert(other.CanSend, "Second window still disabled.");
        await other.SendAsync();
        Assert(scenario.Conversation.Messages.Last().Content == "received", "No shared reply after deletion.");
        var area = new Avalonia.PixelRect(-1920, 0, 1920, 1080);
        Assert(SystemTools.Views.AiChatFloatingWindow.CalculateInitialWindowBounds(area, 0) ==
            SystemTools.Views.AiChatFloatingWindow.CalculateInitialWindowBounds(area, 1),
            "Invalid monitor scale was treated as 10%.");
    }
}
