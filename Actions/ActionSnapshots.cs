using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using ClassIsland.Shared.Models.Automation;

namespace SystemTools.Actions;

/// <summary>Host providers are recreated for revert. The live group and item survive both calls.</summary>
internal sealed class ActionSnapshots<T>
{
    private sealed record Entry(ActionItem Item, Guid Target, T Before);

    private sealed class Invocation
    {
        internal CancellationToken Token;
        internal readonly List<Entry> Items = [];
    }

    private readonly ConditionalWeakTable<ActionSet, Invocation> _sets = new();

    internal void Save(ActionSet set, ActionItem item, CancellationToken token, T before, Guid target = default)
    {
        var run = _sets.GetOrCreateValue(set);
        lock (run)
        {
            if (run.Token != token)
            {
                run.Items.Clear();
                run.Token = token;
            }
            if (!run.Items.Exists(entry => ReferenceEquals(entry.Item, item)))
                run.Items.Add(new Entry(item, target, before));
        }
    }

    internal bool TryTake(ActionSet set, ActionItem item, out T before)
    {
        before = default!;
        if (!_sets.TryGetValue(set, out var run)) return false;
        lock (run)
        {
            var index = run.Items.FindIndex(entry => ReferenceEquals(entry.Item, item));
            if (index < 0) return false;
            var saved = run.Items[index];
            run.Items.RemoveAt(index);

            // ClassIsland reverts in forward order. When a later item changed the
            // same target, pass the original value along to its restoration.
            var next = run.Items.FindIndex(index,
                entry => entry.Target == saved.Target && set.ActionItems.Contains(entry.Item));
            if (next >= 0)
            {
                run.Items[next] = run.Items[next] with { Before = saved.Before };
                return false;
            }

            before = saved.Before;
            return true;
        }
    }
}
