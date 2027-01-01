using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SystemTools.Models;
using SystemTools.Services;

namespace SystemTools;

public partial class AiChatSettingsViewModel
{
    // Facts belong to the request, independently of the lifetime of the model's reply.
    private sealed class ToolExecutionLog(
        AiChatSettingsViewModel owner,
        AiConversationMessage request,
        PendingRegeneration? pending)
    {
        private readonly List<AiToolOutcome> _outcomes = [];
        private ActionExecutionPreview? _action;

        public bool ActionApproved { get; private set; }
        public bool ActionDenied => _outcomes.Contains(AiToolOutcome.ActionsDenied);
        public bool KeepOriginalOnRetry => NeedsAttention || ActionDenied || _outcomes.Contains(AiToolOutcome.ProfileDenied);
        public bool NeedsAttention => _outcomes.Any(x => x is
            AiToolOutcome.ProfileRolledBack or AiToolOutcome.ProfileUncertain or
            AiToolOutcome.ActionsPartial or AiToolOutcome.ActionsUncertain or AiToolOutcome.ActionsFailed);

        public string Summary => string.Join("。", _outcomes.Select(AiToolExecution.Describe));

        public async Task<bool> ConfirmActionAsync(ActionExecutionPreview preview)
        {
            _action = preview;
            ActionApproved = await owner._confirmActionExecutionAsync(preview);
            return ActionApproved;
        }

        public Task RecordActionAsync(string? status)
        {
            var dispatched = _action?.WasDispatched == true;
            _action = null;
            return status switch
            {
                "completed" => RecordAsync(AiToolOutcome.ActionsCompleted),
                "partially_completed" => RecordAsync(AiToolOutcome.ActionsPartial),
                "failed" => RecordAsync(AiToolOutcome.ActionsFailed),
                "denied" => RecordAsync(AiToolOutcome.ActionsDenied),
                _ when dispatched => RecordAsync(AiToolOutcome.ActionsUncertain),
                _ => Task.CompletedTask
            };
        }

        public Task RecordProfileAsync(string? status) => status switch
        {
            "applied" => RecordAsync(AiToolOutcome.ProfileSaved),
            "rolled_back" => RecordAsync(AiToolOutcome.ProfileRolledBack),
            "possibly_applied" => RecordAsync(AiToolOutcome.ProfileUncertain),
            "denied" => RecordAsync(AiToolOutcome.ProfileDenied),
            _ => Task.CompletedTask
        };

        private Task RecordAsync(AiToolOutcome outcome)
        {
            _outcomes.Add(outcome);
            var result = new AiToolExecution(request.Id, DateTimeOffset.Now, outcome, pending is not null);
            return RunOnUiThreadAsync(() =>
            {
                request.AppendToolExecutions([result]);
                pending?.Original.AppendToolExecutions([result]);
                owner.TrySaveStore();
            });
        }
    }
}
