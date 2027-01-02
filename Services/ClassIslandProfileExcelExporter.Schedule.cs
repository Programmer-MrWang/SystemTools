using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassIsland.Shared.Models.Profile;
using NPOI.SS.UserModel;
using SystemTools.Models;

namespace SystemTools.Services;

public sealed partial class ClassIslandProfileExcelExporter
{
    internal static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    internal static (DateOnly From, DateOnly To) ScheduleRange(ProfileExportSource source, ProfileExcelExportOptions options)
    {
        var from = options.ScheduleStart ?? Monday(source.Today);
        var to = options.ScheduleEnd ?? DateOnly.FromDayNumber(Math.Min(from.DayNumber + 6, DateOnly.MaxValue.DayNumber));
        if (to < from) throw new InvalidDataException("结束日期不能早于开始日期。");
        return (from, to);
    }

    // Evaluate on the host thread. Never enumerate its observable collections from
    // the Excel writer. The returned IDs refer to the immutable export snapshot.
    public async Task<ProfileExcelExportOptions> PrepareScheduleAsync(
        ProfileExportSource source, ProfileExcelExportOptions options)
    {
        if (!options.ExportSchedule) return options;
        if (lessonsService == null || profileService == null)
            throw new InvalidOperationException("当前宿主无法计算日程，请在 ClassIsland 中导出。");
        var (from, to) = ScheduleRange(source, options);
        var resolved = new Dictionary<DateOnly, Guid[]>();
        for (var start = from.DayNumber; start <= to.DayNumber; start += 14)
        {
            var first = start;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (profileService.Profile.Id != source.LiveProfileId)
                    throw new InvalidOperationException("导出期间档案已切换，请重新导出。");
                for (var i = first; i <= Math.Min(first + 13, to.DayNumber); i++)
                {
                    var date = DateOnly.FromDayNumber(i);
                    resolved.Add(date, lessonsService.GetScheduleItemsByDate(date).Keys.ToArray());
                }

                if (first + 13 < to.DayNumber) return;
                var current = profileService.Profile;
                if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(source.Profile.ScheduleItems),
                        JsonSerializer.SerializeToElement(current.ScheduleItems)) ||
                    !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(source.Profile.OrderedSchedulesV2),
                        JsonSerializer.SerializeToElement(current.OrderedSchedulesV2)))
                    throw new InvalidOperationException("导出期间日程已变化，请重新导出。");
            }, DispatcherPriority.Background);
        }
        return options with { ResolvedDays = resolved };
    }

    private static string Dates(IEnumerable<DateOnly> dates) =>
        string.Join("、", dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    private static string DescribeRule(TimeRule rule) => rule.Type switch
    {
        TimeRule.TimeRuleType.Weekly when rule.WeekDay is >= 0 and < 7 =>
            $"{WeekDayNames[rule.WeekDay]} " + (rule.WeekCountDiv == 0 ? "每周" :
                $"每 {rule.WeekCountDivTotal} 周的第 {rule.WeekCountDiv} 周"),
        TimeRule.TimeRuleType.Date => "指定日期",
        TimeRule.TimeRuleType.Loop => $"每 {rule.LoopCycleDays} 天，偏移 {rule.LoopOffsetDays} 天",
        _ => "未知规则"
    };

    private static void WriteScheduleSheets(IWorkbook workbook, WorkbookStyles styles, ProfileExportSource source,
        IReadOnlyDictionary<string, ClassIslandSubject> subjects, ProfileExcelExportOptions options)
    {
        var profile = source.Profile;
        var days = options.ResolvedDays ?? throw new InvalidOperationException("请先计算所选日期的实际日程。");
        var rules = workbook.CreateSheet("日程规则");
        WriteHeaderRow(rules, styles, "科目", "教师", "地点", "开始", "结束", "状态", "启用规则",
            "有效范围", "指定日期", "排除日期", "附加日期", "替换目标日期", "替换目标 ID", "日程 ID");
        var row = 1;
        foreach (var (id, item) in profile.ScheduleItems.OrderBy(entry => entry.Value.StartTime))
        {
            var subject = subjects.GetValueOrDefault(item.SubjectId.ToString());
            var r = item.EnableRule;
            var range = r.RestrictsEnableRange ? $"{r.RangeStart:yyyy-MM-dd} 至 {r.RangeEnd:yyyy-MM-dd}" : "不限";
            var enabled = r.Type == TimeRule.TimeRuleType.Date ? Dates(r.EnableDates) : "";
            WriteBodyRow(rules, styles, row, subject?.Name ?? "未指定", subject?.TeacherName ?? "", item.Location,
                FormatTime(item.StartTime), FormatTime(item.EndTime), item.IsEnabled ? "启用" : "停用",
                DescribeRule(r), range, enabled, Dates(r.ExcludedDates), Dates(r.AdditionalDates),
                item.ReplacementTarget?.Date.ToString("yyyy-MM-dd") ?? "",
                item.ReplacementTarget?.ScheduleItemId.ToString() ?? "", id.ToString());
            rules.GetRow(row++).HeightInPoints = 48;
        }
        SetWidths(rules, [22, 17, 20, 12, 12, 11, 32, 31, 34, 34, 34, 20, 46, 46]);
        rules.CreateFreezePane(1, 1);
        if (profile.OrderedSchedulesV2.Count > 0)
        {
            var orders = workbook.CreateSheet("调课记录");
            WriteHeaderRow(orders, styles, "日期", "当日安排", "课程来源日期");
            row = 1;
            foreach (var (date, order) in profile.OrderedSchedulesV2.OrderBy(x => x.Key))
            {
                WriteBodyRow(orders, styles, row++, date.ToString("yyyy-MM-dd"), order.SetEmpty ? "当日无课" : "使用指定日期的原始课程",
                    order.SetEmpty ? "" : order.SourceDate.ToString("yyyy-MM-dd"));
            }
            SetWidths(orders, [20, 36, 25]);
            orders.CreateFreezePane(1, 1);
        }

        var (from, to) = ScheduleRange(source, options);
        for (var week = Monday(from).DayNumber; week <= to.DayNumber; week += 7)
        {
            var first = Math.Max(week, from.DayNumber);
            var last = Math.Min(week + 6, to.DayNumber);
            var dates = Enumerable.Range(first, last - first + 1).Select(DateOnly.FromDayNumber).ToArray();
            var sheet = workbook.CreateSheet($"周表 {dates[0]:yyyy-MM-dd}");
            var columns = new List<string[]>();
            var headers = new List<string> { "节次" };
            foreach (var date in dates)
            {
                var dateText = $"{WeekDayNames[(int)date.DayOfWeek]}\n{date:MM-dd}";
                if (profile.OrderedSchedulesV2.TryGetValue(date.ToDateTime(TimeOnly.MinValue), out var order))
                    dateText += order.SetEmpty ? "\n当日无课" : $"\n调自 {order.SourceDate:MM-dd}";
                headers.Add(dateText);
                if (!days.TryGetValue(date, out var ids)) throw new InvalidDataException($"未能计算 {date:yyyy-MM-dd} 的日程。");
                columns.Add(ids.Select(id =>
                {
                    var item = profile.ScheduleItems[id];
                    var subject = subjects.GetValueOrDefault(item.SubjectId.ToString());
                    var label = subject?.Name ?? "未指定科目";
                    if (!item.IsEnabled) label = "停用 · " + label;
                    if (item.ReplacementTarget != null) label = "调课 · " + label;
                    return string.Join("\n", new[] { label, $"{FormatTime(item.StartTime)}–{FormatTime(item.EndTime)}",
                        subject?.TeacherName, item.Location }.Where(value => !string.IsNullOrWhiteSpace(value)));
                }).ToArray());
            }
            WriteBlockTitleRow(sheet, styles, 0, $"{source.ProfileName}    {dates[0]:yyyy-MM-dd} 至 {dates[^1]:yyyy-MM-dd}", headers.Count);
            var count = Math.Max(1, columns.Max(c => c.Length));
            var body = new List<string[]>();
            for (var i = 0; i < count; i++)
                body.Add([ (i + 1).ToString(), .. columns.Select(c => i < c.Length ? c[i] : i == 0 ? "无课" : "") ]);
            WriteTable(sheet, styles, 1, headers, body);
            sheet.GetRow(0).HeightInPoints = 34;
            sheet.GetRow(1).HeightInPoints = 70;
            for (var i = 0; i < count; i++) sheet.GetRow(i + 2).HeightInPoints = 98;
            SetWidths(sheet, [10, .. Enumerable.Repeat(23, dates.Length)]);
            sheet.CreateFreezePane(1, 2);
            sheet.HorizontallyCenter = true;
            sheet.FitToPage = true;
            sheet.PrintSetup.Landscape = true;
            sheet.PrintSetup.FitWidth = 1;
            sheet.PrintSetup.FitHeight = 1;
        }
    }

    private static void SetWidths(ISheet sheet, int[] widths)
    {
        for (var i = 0; i < widths.Length; i++) sheet.SetColumnWidth(i, widths[i] * 256);
    }
}
