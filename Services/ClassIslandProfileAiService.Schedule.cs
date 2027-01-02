using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;

namespace SystemTools.Services;

public sealed partial class ClassIslandProfileAiService
{
    private sealed record ScheduleQuery(DateOnly? StartDate, DateOnly? EndDate);

    private void AppendResolvedSchedule(JsonObject document, string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return;
        var query = JsonSerializer.Deserialize<ScheduleQuery>(arguments, ToolJsonOptions);
        if (query?.StartDate == null && query?.EndDate == null) return;
        if (query?.StartDate is not { } start)
            throw new InvalidDataException("请提供日程起始日期。");
        var end = query.EndDate ?? start;
        if (end < start || end.DayNumber - start.DayNumber >= 366)
            throw new InvalidDataException("日程起止日期无效。单次查询最多 366 天，较长时段请分段查询。");
        if (_getProfile().ScheduleType != ScheduleType.Schedule) return;
        if (_resolveDay == null) throw new InvalidOperationException("宿主日程服务不可用。");
        var dates = new JsonObject();
        for (var day = start.DayNumber; day <= end.DayNumber; day++)
        {
            var date = DateOnly.FromDayNumber(day);
            dates[date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)] =
                JsonSerializer.SerializeToNode(_resolveDay(date));
        }
        document["resolvedScheduleItemIds"] = dates;
    }

    // Mirror ProfileSettingsWindow.CanEditScheduleItems on both 2.2 hosts.
    // A schedule item combines time, subject and class-plan data in one editor.
    private static bool ScheduleEditingDisabled(ManagementPolicy policy) =>
        policy.DisableProfileEditing || policy.DisableProfileClassPlanEditing ||
        policy.DisableProfileTimeLayoutEditing || policy.DisableProfileSubjectsEditing;

    private static bool IsSchedulePath(string path) =>
        IsPathWithin(path, "/ScheduleType") || IsPathWithin(path, "/ScheduleItems") ||
        IsPathWithin(path, "/OrderedSchedulesV2");

    private static void ValidateTimeRule(TimeRule rule, string label)
    {
        if (rule == null || !Enum.IsDefined(rule.Type) || rule.EnableDates == null ||
            rule.ExcludedDates == null || rule.AdditionalDates == null)
            throw new InvalidDataException($"{label} 的启用规则不完整。");
        if (rule.RestrictsEnableRange && rule.RangeStart > rule.RangeEnd)
            throw new InvalidDataException($"{label} 的日期范围无效。");
        switch (rule.Type)
        {
            case TimeRule.TimeRuleType.Weekly when rule.WeekDay is < 0 or > 6 ||
                rule.WeekCountDivTotal < 1 || rule.WeekCountDiv < 0 || rule.WeekCountDiv > rule.WeekCountDivTotal ||
                (rule.WeekCountDiv > 0 && rule.WeekCountDivTotal < 2):
                throw new InvalidDataException($"{label} 的星期或多周轮换规则无效。");
            case TimeRule.TimeRuleType.Date when rule.EnableDates.Count == 0 && rule.AdditionalDates.Count == 0:
                throw new InvalidDataException($"{label} 缺少指定的启用日期。");
            case TimeRule.TimeRuleType.Loop when rule.LoopCycleDays < 1 || rule.LoopOffsetDays < 0 ||
                rule.LoopOffsetDays >= rule.LoopCycleDays:
                throw new InvalidDataException($"{label} 的循环天数或偏移无效。");
        }
    }

    private static void ValidateSchedule(Profile profile, JsonObject patched)
    {
        if (!Enum.IsDefined(profile.ScheduleType) || profile.ScheduleItems == null || profile.OrderedSchedulesV2 == null)
            throw new InvalidDataException("日程模式或日程集合无效。");
        var items = GetRequiredObject(patched, nameof(Profile.ScheduleItems));
        foreach (var (id, item) in profile.ScheduleItems)
        {
            if (id == Guid.Empty || item == null || !TryGetGuidEntry(items, id, out var raw) || raw == null)
                throw new InvalidDataException("日程项目缺少有效的标识。");
            if (item.SubjectId != Guid.Empty && !profile.Subjects.ContainsKey(item.SubjectId))
                throw new InvalidDataException($"日程 {id} 引用了不存在的科目。");
            // ScheduleItem setters coerce backwards ranges. Validate the original
            // JSON too, so the user never approves a silently shortened class.
            if (raw["StartTime"]?.Deserialize<TimeSpan>() != item.StartTime ||
                raw["EndTime"]?.Deserialize<TimeSpan>() != item.EndTime ||
                item.StartTime < TimeSpan.Zero || item.StartTime >= item.EndTime || item.EndTime >= TimeSpan.FromDays(1))
                throw new InvalidDataException($"日程 {id} 的起止时间无效。");
            if (raw["EnableRule"] is not JsonObject rule)
                throw new InvalidDataException($"日程 {id} 缺少启用规则。");
            ValidateTimeRule(item.EnableRule, $"日程 {id}");
            ValidateRawRule(rule);
            if (item.ReplacementTarget is { } replacement &&
                (!profile.ScheduleItems.TryGetValue(replacement.ScheduleItemId, out var original) ||
                 original == null || original.ReplacementTarget != null || replacement.Date == default ||
                 replacement.Date.TimeOfDay != TimeSpan.Zero))
                throw new InvalidDataException($"日程 {id} 的临时替换目标或日期无效。");
        }
        foreach (var (_, raw) in GetRequiredObject(patched, nameof(Profile.ClassPlans)))
            if (raw?["TimeRule"] is JsonObject rule) ValidateRawRule(rule);
        foreach (var (date, order) in profile.OrderedSchedulesV2)
            if (order == null || date == default || date.TimeOfDay != TimeSpan.Zero ||
                (!order.SetEmpty && (order.SourceDate == default || order.SourceDate.TimeOfDay != TimeSpan.Zero)))
                throw new InvalidDataException("调课记录必须使用有效的整日日期。");
    }

    private static void ValidateRawRule(JsonObject rule)
    {
        if (rule["RestrictsEnableRange"]?.GetValue<bool>() == true &&
            (rule["RangeStart"]?.Deserialize<DateOnly>() is not { } start ||
             rule["RangeEnd"]?.Deserialize<DateOnly>() is not { } end || start > end))
            throw new InvalidDataException("启用日期范围不完整或顺序错误。");
        if (rule["Type"]?.GetValue<int>() == (int)TimeRule.TimeRuleType.Date && rule["EnableDates"] == null)
            throw new InvalidDataException("指定日期规则缺少 EnableDates。");
    }
}
