using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;

namespace SystemTools.Services;

public sealed partial class ClassIslandProfileAiService
{
    private ActionSecurityDecision EvaluatePatch(bool managed, ManagementCredentialConfig credentials, bool scheduled)
    {
        var policy = _getPolicy();
        var decision = AiActionSecurityPolicy.EvaluateProfilePatch(managed, policy, credentials);
        if (decision.IsBlocked || !scheduled) return decision;
        if (policy.DisableSettingsEditing || policy.DisableProfileTimeLayoutEditing)
            throw new InvalidOperationException("管理策略已禁止修改定时自动行动。");
        if (string.IsNullOrWhiteSpace(credentials.AdminCredential) || _authorize == null)
            throw new InvalidOperationException("修改定时自动行动必须先配置可用的 ClassIsland 管理员凭据。");
        return new ActionSecurityDecision(false, null, AuthorizeLevel.Admin, true);
    }

    private void EnsureApprovalCurrent(ProfileModificationPreview preview)
    {
        EnsureCurrentWritePolicy(preview.Operations);
        var credentials = _getCredentialConfig();
        var managed = _isManagementEnabled();
        var decision = EvaluatePatch(managed, credentials, preview.ScheduledActions.Count > 0);
        if (!preview.Approval.IsCurrent(credentials, managed, decision))
            throw new InvalidOperationException("审批期间管理策略或凭据已变化，请重新读取档案并确认。");
    }

    // A different active plan can change which actions run without changing a single
    // ActionSet. Include routing fields but leave ordinary lesson/subject edits alone.
    private static object PlanSelection(Profile p) => new
    {
        p.IsOverlayClassPlanEnabled, p.OverlayClassPlanId, p.TempClassPlanId, p.TempClassPlanSetupTime,
        p.SelectedClassPlanGroupId, p.TempClassPlanGroupId, p.TempClassPlanGroupExpireTime,
        p.IsTempClassPlanGroupEnabled, p.TempClassPlanGroupType, p.OrderedSchedules, p.ScheduleType, p.OrderedSchedulesV2,
        Groups = p.ClassPlanGroups.Select(g => new { g.Key, g.Value.IsGlobal }),
        Plans = p.ClassPlans.Select(c => new
        {
            c.Key, c.Value.TimeLayoutId, c.Value.TimeRule, c.Value.IsEnabled, c.Value.AssociatedGroup,
            c.Value.IsOverlay, c.Value.OverlaySourceId, c.Value.OverlaySetupTime
        })
    };

    private static TimeLayoutItem[] Events(TimeLayout? layout) =>
        layout?.Layouts.Where(x => x.TimeType == 3 || x.ActionSet != null).ToArray() ?? [];

    private IReadOnlyList<string> ReviewScheduledActions(Profile before, Profile after)
    {
        var routingChanged = !AreJsonEquivalent(PlanSelection(before), PlanSelection(after));
        var lines = new List<string>();
        foreach (var id in before.TimeLayouts.Keys.Union(after.TimeLayouts.Keys))
        {
            before.TimeLayouts.TryGetValue(id, out var oldLayout);
            after.TimeLayouts.TryGetValue(id, out var newLayout);
            var oldEvents = Events(oldLayout);
            var newEvents = Events(newLayout);
            if (oldEvents.Length == 0 && newEvents.Length == 0) continue;
            if (!routingChanged && AreJsonEquivalent(oldEvents, newEvents) &&
                oldLayout?.IsOverlay == newLayout?.IsOverlay && oldLayout?.OverlaySourceId == newLayout?.OverlaySourceId)
                continue;

            Append("变更前", oldLayout, oldEvents);
            Append("变更后", newLayout, newEvents);

            void Append(string phase, TimeLayout? layout, TimeLayoutItem[] events)
            {
                foreach (var point in events)
                {
                    var set = point.ActionSet;
                    if (set?.ActionItems is not { Count: > 0 } items)
                    {
                        if (point.TimeType == 3 || set != null)
                            throw new InvalidDataException("定时行动组为空或格式无效，无法预览。");
                        continue;
                    }
                    if (_actionService == null) throw new InvalidOperationException("无法读取定时行动的参数契约。");
                    // The host dispatches the group directly at the time point, even when
                    // its workflow-level IsEnabled flag is false.
                    var state = point.TimeType != 3 ? "非行动时间点" :
                        set.IsEnabled ? "到点自动执行" : "到点仍会执行（行动组开关不生效）";
                    for (var index = 0; index < items.Count; index++)
                    {
                        if (lines.Count >= MaximumEffectiveChanges)
                            throw new InvalidDataException("一次涉及的定时行动过多，请拆分修改。");
                        var item = items[index] ?? throw new InvalidDataException("定时行动不能为空。");
                        var policy = AiActionSecurityPolicy.EvaluateAction(item.Id, _isManagementEnabled(),
                            _getPolicy(), _getCredentialConfig());
                        if (policy.IsBlocked) throw new InvalidOperationException(policy.BlockReason);
                        var action = _actionService.ValidateScheduledAction(item, index);
                        lines.Add($"{phase} · {layout!.Name} ({id}) · {point.StartTime:c} · {state}\n" +
                            $"  {action.Index}. {action.Name} ({action.Id})  参数 {action.SettingsJson}");
                    }
                }
            }
        }
        return lines;
    }
}
