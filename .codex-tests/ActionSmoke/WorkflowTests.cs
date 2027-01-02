using ClassIsland.Core.Models.Automation;
using ClassIsland.Shared.Models.Automation;
using SystemTools.Actions;
using SystemTools.Settings;

namespace ActionSmoke;

internal static partial class Program
{
    private static Task SnapshotTest(string root)
    {
        var saved = new ActionSnapshots<int>();
        var a = new ActionItem();
        var b = new ActionItem();
        var c = new ActionItem();
        var group = new ActionSet { ActionItems = [a, b, c] };
        var clone = new ActionSet { Guid = group.Guid, ActionItems = [new ActionItem()] };
        using var run = new CancellationTokenSource();
        using var next = new CancellationTokenSource();
        var firstTarget = Guid.NewGuid();
        var another = Guid.NewGuid();
        saved.Save(group, a, run.Token, 10, firstTarget);
        saved.Save(group, b, run.Token, 20, another);
        saved.Save(group, c, run.Token, 30, firstTarget);
        saved.Save(clone, clone.ActionItems[0], run.Token, 40);
        Check(!saved.TryTake(group, a, out _), "Should defer until final change to the same target.");
        Check(saved.TryTake(group, b, out var second) && second == 20, "Unrelated target was overwritten.");
        Check(saved.TryTake(group, c, out var last) && last == 10, "Didn't restore first value.");
        Check(!saved.TryTake(group, c, out _) && saved.TryTake(clone, clone.ActionItems[0], out var other) && other == 40,
            "Revert ran twice or affected a different flow with the same ID.");
        saved.Save(group, c, run.Token, 50);
        saved.Save(group, a, next.Token, 60);
        Check(!saved.TryTake(group, c, out _) && saved.TryTake(group, a, out var v) && v == 60,
            "Stale invocation lost its isolation.");
        return Task.CompletedTask;
    }

    private static Task LookupTest(string root)
    {
        var first = new Workflow { ActionSet = new ActionSet { Name = "A" } };
        var second = new Workflow { ActionSet = new ActionSet { Name = "B" } };
        Workflow[] current = [second, first];
        var legacy = new ToggleWorkflowSettings { TargetWorkflowName = "A", TargetWorkflowIndex = 0 };
        Check(ToggleWorkflowAction.Resolve(current, legacy) == first, "Old index took precedence over the name.");
        var configured = new ToggleWorkflowSettings
        {
            TargetWorkflowId = first.ActionSet.Guid, TargetWorkflowName = "A", TargetWorkflowIndex = 0
        };
        first.ActionSet.Name = "B";
        Check(ToggleWorkflowAction.Resolve(current, configured) == first, "ID lost after rename.");
        Check(ToggleWorkflowAction.Resolve(current, legacy) == null, "Reused a stale index.");
        legacy.TargetWorkflowName = "B";
        Check(ToggleWorkflowAction.Resolve(current, legacy) == null, "Ambiguous duplicate name.");
        legacy.TargetWorkflowName = "";
        Check(ToggleWorkflowAction.Resolve(current, legacy) == second, "Index-only compatibility failed.");
        Check(ToggleWorkflowAction.Resolve([second], configured) == null, "Deleted ID resolved to unrelated workflow.");
        return Task.CompletedTask;
    }
}
