using System;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using SystemTools.Rules;

namespace SystemTools;

public partial class Plugin
{
    private static bool HandleUsingClassPlanRule(object? settings)
    {
        if (settings is not UsingClassPlanRuleSettings ruleSettings ||
            !Guid.TryParse(ruleSettings.ClassPlanId, out var classPlanId))
        {
            return false;
        }

        var profile = IAppHost.TryGetService<IProfileService>()?.Profile;
        return profile != null && MatchesClassPlan(profile, classPlanId, ruleSettings.IncludeTemporaryCopies);
    }

    internal static bool MatchesClassPlan(ClassIsland.Shared.Models.Profile.Profile profile, Guid id, bool includeCopies)
    {
        if (!profile.ClassPlans.TryGetValue(id, out var selected)) return false;
        if (selected.IsActivated) return true;
        if (includeCopies)
        {
            foreach (var item in profile.ClassPlans.Values)
                if (item.IsActivated && item.IsOverlay && item.OverlaySourceId == id) return true;
        }
        return false;
    }
}
