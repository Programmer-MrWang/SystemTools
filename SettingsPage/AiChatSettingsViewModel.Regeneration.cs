using System.Collections.ObjectModel;
using System.Linq;
using SystemTools.Models;

namespace SystemTools;

public partial class AiChatSettingsViewModel
{
    private PendingRegeneration? _preview;

    // Only this window previews an in-flight edit. Other windows and all saves see the committed history.
    public ObservableCollection<AiConversationMessage>? VisibleMessages =>
        _preview is { } preview && ReferenceEquals(preview.Conversation, SelectedConversation)
            ? preview.Messages
            : SelectedConversation?.Messages;

    private void SetPreview(PendingRegeneration? preview)
    {
        _preview = preview;
        OnPropertyChanged(nameof(VisibleMessages));
        ConversationContentChanged?.Invoke(this, System.EventArgs.Empty);
    }

    private sealed class PendingRegeneration
    {
        private readonly int _index;
        private readonly AiConversationMessage _original;
        private readonly string? _edit;
        private readonly int _count;

        public AiConversation Conversation { get; }
        public AiConversationMessage Original => _original;
        public AiConversationMessage Request { get; }
        public ObservableCollection<AiConversationMessage> Messages { get; }

        public PendingRegeneration(AiConversation conversation, int index, string? edit)
        {
            Conversation = conversation;
            _index = index;
            _edit = edit;
            _original = conversation.Messages[index];
            _count = conversation.Messages.Count;
            // Borrow the original attachments for reading. Only the committed conversation owns them.
            Request = new AiConversationMessage
            {
                Id = _original.Id,
                Role = "user",
                Content = edit ?? _original.Content,
                Attachments = _original.Attachments
            };
            if (_original.ToolExecutions is { Count: > 0 } executions)
            {
                Request.AppendToolExecutions(executions);
            }
            Messages = new ObservableCollection<AiConversationMessage>(conversation.Messages.Take(index)) { Request };
        }

        public bool TryCommit(AiConversationMessage reply, AiChatSettingsViewModel owner)
        {
            if (Conversation.Messages.Count != _count ||
                !ReferenceEquals(Conversation.Messages[_index], _original))
            {
                owner.StatusText = "对话已改变，已保留当前记录。";
                return false;
            }

            if (_edit is not null)
            {
                _original.Content = _edit;
                _original.DraftContent = _edit;
                _original.IsEditing = false;
                if (Conversation.Messages.Take(_index).All(m => !m.IsUser))
                {
                    Conversation.Title = CreateConversationTitle(
                        _edit.Length == 0 ? _original.Attachments[0].FileName : _edit);
                }
            }

            // Replacing text cannot undo a tool already run in a later turn.
            var earlierExecutions = Conversation.Messages.Skip(_index + 1)
                .SelectMany(message => message.ToolExecutions ?? []).ToArray();
            if (earlierExecutions.Length > 0)
            {
                _original.AppendToolExecutions(earlierExecutions);
            }
            var removed = RemoveMessagesAfter(Conversation, _index);
            Conversation.Messages.Add(reply);
            if (!owner._useTransientConversation && removed.Count > 0)
            {
                owner._store.ScheduleDeleteAttachments(removed);
            }
            return true;
        }
    }
}
