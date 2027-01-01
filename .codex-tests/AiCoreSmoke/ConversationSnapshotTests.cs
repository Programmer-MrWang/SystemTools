using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using SystemTools.Models;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task TestDetachedHistorySnapshotAsync()
    {
        var folder = CreateTempDir("DetachedHistory");
        try
        {
            using var store = new AiConversationStore(folder, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            var conversation = store.CreateConversation();
            var image = new AiAttachment
            {
                Kind = AiAttachmentKind.Image, FileName = "legacy.png", MediaType = "image/png", Data = [1, 2, 3], Size = 3
            };
            var file = new AiAttachment
            {
                Kind = AiAttachmentKind.Text, FileName = "note.txt", MediaType = "text/plain", Text = "note", Size = 4
            };
            await store.PersistAttachmentsAsync([file]);
            var message = new AiConversationMessage
            {
                Content = "before", DraftContent = "unsent", IsEditing = true, Attachments = [image, file]
            };
            message.AppendToolExecutions([new AiToolExecution(message.Id, DateTimeOffset.Now, AiToolOutcome.ProfileSaved, false)]);
            conversation.Messages.Add(message);
            conversation.Messages.Add(new AiConversationMessage { Role = "assistant", Content = "old" });
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var expected = JsonSerializer.SerializeToNode(new { store.ActiveConversationId, store.Conversations }, options);
            var snapshot = store.CaptureSnapshot(1);

            // All of these can change while the background writer is still busy.
            conversation.Title = "after";
            image.Data![0] = 9;
            file.FileName = "changed.txt";
            message.Content = "after";
            message.AppendToolExecutions([new AiToolExecution(message.Id, DateTimeOffset.Now, AiToolOutcome.ActionsDenied, true)]);
            message.Attachments.Clear();
            conversation.Messages.Clear();
            store.CreateConversation();
            var serialized = await Task.Run(() => JsonSerializer.SerializeToNode(snapshot.Document, options));
            Assert(JsonNode.DeepEquals(expected, serialized), "Snapshot has a changed wire format or refers to live UI objects.");
            Assert(snapshot.ReferencedFiles.SetEquals([file.StorageFileName!]), "The snapshot must retain the original attachment set.");
        }
        finally
        {
            TryDeleteDir(folder);
        }
    }

    private static async Task TestHistoryWriteOrderingAsync()
    {
        var folder = CreateTempDir("HistoryOrder");
        var path = Path.Combine(folder, "AiConversations.json");
        try
        {
            using var store = new AiConversationStore(folder, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            var conversation = store.CreateConversation();
            var attachment = new AiAttachment { Kind = AiAttachmentKind.Text, FileName = "saved.txt", Text = "saved" };
            await store.PersistAttachmentsAsync([attachment]);
            var savedFile = store.TryResolveAttachmentPath(attachment)!;
            conversation.Messages.Add(new AiConversationMessage { Content = "original", Attachments = [attachment] });
            store.Save();
            var writes = store.DiskWriteCount;

            // Queue a real UI snapshot but hold the file lock until a newer removal has been registered.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var ioLock = typeof(AiConversationStore).GetField("_ioLock", flags)!.GetValue(store)!;
            var queue = typeof(AiConversationStore).GetMethod("CaptureSnapshotOnUiThreadAndQueueDrain", flags)!;
            lock (ioLock)
            {
                conversation.Title = "in flight";
                store.ScheduleSave();
                queue.Invoke(store, null);
                store.DeleteConversation(conversation);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.DiskWriteCount == writes) await Task.Delay(10, timeout.Token);
            Assert(File.Exists(savedFile), "A stale save deleted a still-referenced attachment.");
            writes = store.DiskWriteCount;
            var backup = Path.Combine(folder, "previous.json");
            File.Move(path, backup);
            Directory.CreateDirectory(path); // A directory at the target path reliably forces an atomic rename failure.
            Console.WriteLine("[TEST] Simulating an unwritable conversation file. One save error is expected.");
            store.Save();
            Assert(store.DiskWriteCount == writes && File.Exists(savedFile), "A failed save consumed a pending deletion.");
            Directory.Delete(path);
            File.Move(backup, path);
            store.Save();
            Assert(!File.Exists(savedFile) && store.DiskWriteCount == writes + 1,
                "Successful retry after a stale snapshot must collect the orphan.");
            Assert(!Directory.EnumerateFiles(folder, "*.tmp").Any(), "A failed save left an incomplete temporary file.");

            var latest = store.CreateConversation();
            for (var i = 0; i < 40; i++)
            {
                latest.Title = $"revision-{i}";
                store.ScheduleSave();
                queue.Invoke(store, null);
            }
            latest.Title = "final";
            store.ScheduleSave();
            store.Dispose();
            using var loaded = new AiConversationStore(folder, TimeSpan.Zero, TimeSpan.Zero);
            Assert(loaded.Conversations.Single().Title == "final", "Shutdown lost the newest revision.");
        }
        finally
        {
            TryDeleteDir(folder);
        }
    }
}
