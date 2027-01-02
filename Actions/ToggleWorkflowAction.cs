using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared;
using Microsoft.Extensions.Logging;
using System;
using Avalonia.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SystemTools.Settings;
using Workflow = ClassIsland.Core.Models.Automation.Workflow;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.ToggleWorkflow", "开关自动化", "\uE051", false)]
public class ToggleWorkflowAction(ILogger<ToggleWorkflowAction> logger) : ActionBase<ToggleWorkflowSettings>
{
    private readonly ILogger<ToggleWorkflowAction> _logger = logger;

    private readonly record struct Snapshot(Guid Id, bool Enabled);
    private static readonly ActionSnapshots<Snapshot> Previous = new();

    internal static Workflow? Resolve(IReadOnlyList<Workflow> workflows, ToggleWorkflowSettings settings)
    {
        if (settings.TargetWorkflowId != Guid.Empty)
            return Unique(workflows.Where(w => w.ActionSet.Guid == settings.TargetWorkflowId));

        if (!string.IsNullOrWhiteSpace(settings.TargetWorkflowName))
            return Unique(workflows.Where(w => w.ActionSet.Name == settings.TargetWorkflowName));

        return settings.TargetWorkflowIndex >= 0 && settings.TargetWorkflowIndex < workflows.Count
            ? workflows[settings.TargetWorkflowIndex] : null;

        static Workflow? Unique(IEnumerable<Workflow> candidates)
        {
            var matches = candidates.Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
    }

    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            InterruptCancellationToken.ThrowIfCancellationRequested();
            var service = IAppHost.GetService<IAutomationService>();
            var target = Resolve(service.Workflows, Settings)
                ?? throw new InvalidOperationException("目标自动化已删除或有多个同名项，请重新选择。");
            var set = target.ActionSet;
            var before = set.IsEnabled;
            if (IsRevertable && Settings.RevertToOriginal)
                Previous.Save(ActionSet, ActionItem, InterruptCancellationToken, new Snapshot(set.Guid, before), set.Guid);

            var enabled = Settings.EnableMode ?? !before;
            if (enabled == before) return;
            set.IsEnabled = enabled;
            service.SaveConfig($"通过行动{(enabled ? "启用" : "禁用")}自动化“{set.Name}”");
            _logger.LogInformation("已更新自动化 {Name} 的启用状态为 {Enabled}", set.Name, enabled);
        });
    }

    protected override async Task OnRevert()
    {
        await base.OnRevert();
        if (!Previous.TryTake(ActionSet, ActionItem, out var saved)) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var service = IAppHost.GetService<IAutomationService>();
            var target = Resolve(service.Workflows, new ToggleWorkflowSettings { TargetWorkflowId = saved.Id });
            if (target == null || target.ActionSet.IsEnabled == saved.Enabled) return;
            target.ActionSet.IsEnabled = saved.Enabled;
            service.SaveConfig($"已恢复自动化“{target.ActionSet.Name}”的启用状态");
        });
    }
}
