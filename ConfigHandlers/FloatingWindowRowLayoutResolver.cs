using System;
using System.Collections.Generic;
using System.Linq;
using ClassIsland.Core.Models.Ruleset;

namespace SystemTools.ConfigHandlers;

internal readonly record struct IndexedButtonRow(int OriginalRowIndex, List<string> ButtonIds);

internal readonly record struct IndexedEntryRow<T>(int OriginalRowIndex, List<T> Entries);

internal static class FloatingWindowRowLayoutResolver
{
    public static List<IndexedButtonRow> ResolveConfiguredRows(
        FloatingWindowProfile profile,
        IReadOnlyList<string> validButtonIds)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(validButtonIds);

        var distinctValidIds = validButtonIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var validSet = new HashSet<string>(distinctValidIds, StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        var configuredSlots = new List<IndexedButtonRow>();
        var configuredRows = profile.FloatingWindowButtonRows;
        if (configuredRows != null)
        {
            for (var originalIndex = 0; originalIndex < configuredRows.Count; originalIndex++)
            {
                var rawRow = configuredRows[originalIndex];
                var filtered = new List<string>();
                if (rawRow != null)
                {
                    foreach (var id in rawRow)
                    {
                        if (id != null && validSet.Contains(id) && seenIds.Add(id))
                        {
                            filtered.Add(id);
                        }
                    }
                }

                configuredSlots.Add(new IndexedButtonRow(originalIndex, filtered));
            }
        }

        var buttonRulesets = profile.FloatingWindowButtonRulesets;
        var missingIds = distinctValidIds
            .Where(id => !seenIds.Contains(id))
            .Where(id => buttonRulesets == null || !buttonRulesets.ContainsKey(id))
            .ToList();

        if (missingIds.Count > 0)
        {
            if (configuredSlots.Count == 0)
            {
                configuredSlots.Add(new IndexedButtonRow(0, missingIds));
            }
            else
            {
                configuredSlots[0].ButtonIds.AddRange(missingIds);
            }
        }

        // Only drop empty rows AFTER preserving each surviving row's OriginalRowIndex.
        return configuredSlots.Where(r => r.ButtonIds.Count > 0).ToList();
    }

    public static HashSet<int> EvaluateHiddenRows(
        IReadOnlyList<RowRulesetConfig>? rowConfigs,
        Func<Ruleset, bool>? isRulesetSatisfied)
    {
        var hidden = new HashSet<int>();
        if (rowConfigs == null || rowConfigs.Count == 0)
        {
            return hidden;
        }

        for (var i = 0; i < rowConfigs.Count; i++)
        {
            var cfg = rowConfigs[i];
            if (cfg == null)
            {
                continue;
            }

            var shouldHide = !cfg.IsVisible ||
                             (cfg.HideOnRule &&
                              cfg.HidingRules != null &&
                              isRulesetSatisfied != null &&
                              isRulesetSatisfied(cfg.HidingRules));
            if (shouldHide)
            {
                hidden.Add(i);
            }
        }

        return hidden;
    }

    public static HashSet<string> EvaluateHiddenButtons(
        IEnumerable<string> validButtonIds,
        IReadOnlyDictionary<string, ButtonRulesetConfig>? buttonConfigs,
        Func<Ruleset, bool>? isRulesetSatisfied)
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (validButtonIds == null || buttonConfigs == null || buttonConfigs.Count == 0)
        {
            return hidden;
        }

        foreach (var id in validButtonIds)
        {
            if (string.IsNullOrEmpty(id) || !buttonConfigs.TryGetValue(id, out var cfg) || cfg == null)
            {
                continue;
            }

            var shouldHide = !cfg.IsVisible ||
                             (cfg.HideOnRule &&
                              cfg.HidingRules != null &&
                              isRulesetSatisfied != null &&
                              isRulesetSatisfied(cfg.HidingRules));
            if (shouldHide)
            {
                hidden.Add(id);
            }
        }

        return hidden;
    }

    public static List<IndexedEntryRow<T>> ResolveVisibleRows<T>(
        FloatingWindowProfile profile,
        IReadOnlyList<string> validButtonIds,
        IReadOnlyDictionary<string, T> entriesById,
        IReadOnlySet<string> hiddenButtonIds,
        IReadOnlySet<int> hiddenRowIndices)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(validButtonIds);
        ArgumentNullException.ThrowIfNull(entriesById);
        ArgumentNullException.ThrowIfNull(hiddenButtonIds);
        ArgumentNullException.ThrowIfNull(hiddenRowIndices);

        var rows = new List<IndexedEntryRow<T>>();
        foreach (var row in ResolveConfiguredRows(profile, validButtonIds))
        {
            // CRITICAL: Always check OriginalRowIndex, never a compressed loop counter.
            if (hiddenRowIndices.Contains(row.OriginalRowIndex))
            {
                continue;
            }

            var items = new List<T>();
            foreach (var id in row.ButtonIds)
            {
                if (!hiddenButtonIds.Contains(id) && entriesById.TryGetValue(id, out var entry))
                {
                    items.Add(entry);
                }
            }

            if (items.Count > 0)
            {
                rows.Add(new IndexedEntryRow<T>(row.OriginalRowIndex, items));
            }
        }

        return rows;
    }

    public static bool HasAnyVisibleButton(
        FloatingWindowProfile profile,
        IReadOnlyList<string> validButtonIds,
        IReadOnlySet<string> hiddenButtonIds,
        IReadOnlySet<int> hiddenRowIndices)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(validButtonIds);
        ArgumentNullException.ThrowIfNull(hiddenButtonIds);
        ArgumentNullException.ThrowIfNull(hiddenRowIndices);

        if (validButtonIds.Count == 0)
        {
            return false;
        }

        foreach (var row in ResolveConfiguredRows(profile, validButtonIds))
        {
            if (hiddenRowIndices.Contains(row.OriginalRowIndex))
            {
                continue;
            }

            foreach (var id in row.ButtonIds)
            {
                if (!hiddenButtonIds.Contains(id))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
