using System;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using SystemTools.Rules;

namespace SystemTools;

public partial class Plugin
{
    private static bool HandleUsingTimeLayoutRule(object? settings)
    {
        if (settings is not UsingTimeLayoutRuleSettings ruleSettings ||
            !Guid.TryParse(ruleSettings.TimeLayoutId, out var timeLayoutId))
        {
            return false;
        }

        var profile = IAppHost.TryGetService<IProfileService>()?.Profile;
        return profile != null && MatchesTimeLayout(profile, timeLayoutId, ruleSettings.IncludeTemporaryCopies);
    }

    internal static bool MatchesTimeLayout(ClassIsland.Shared.Models.Profile.Profile profile, Guid id, bool includeCopies)
    {
        if (!profile.TimeLayouts.TryGetValue(id, out var selected)) return false;
        if (selected.IsActivated) return true;
        if (includeCopies)
        {
            foreach (var item in profile.TimeLayouts.Values)
                if (item.IsActivated && item.IsOverlay && item.OverlaySourceId == id) return true;
        }
        return false;
    }
}
