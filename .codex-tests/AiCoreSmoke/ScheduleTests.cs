using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using NPOI.SS.UserModel;
using SystemTools.Services;
using SystemTools.Models;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static readonly DateOnly TestMonday = new(2027, 1, 4);

    private static async Task TestSchedulePolicyAsync()
    {
        foreach (var policy in new[]
                 {
                     new ManagementPolicy { DisableProfileSubjectsEditing = true },
                     new ManagementPolicy { DisableProfileTimeLayoutEditing = true },
                     new ManagementPolicy { DisableProfileClassPlanEditing = true },
                     new ManagementPolicy { DisableProfileEditing = true }
                 })
        {
            var profile = BuildSchedule(out var math, out _, out _);
            var active = policy;
            var confirmations = 0;
            var saves = 0;
            var service = new ClassIslandProfileAiService(() => profile, () => "Fixture.json", () => saves++,
                () => false, () => active, () => new ManagementCredentialConfig(),
                NullLogger<ClassIslandProfileAiService>.Instance);
            var location = new { op = "replace", path = $"/ScheduleItems/{math}/Location", value = "Room A" };
            object[] edits = [location,
                new { op = "replace", path = "/ScheduleType", value = 0 },
                new { op = "add", path = "/OrderedSchedulesV2/2027-01-10T00:00:00", value = new { SetEmpty = true } }];
            foreach (var change in edits)
            {
                var result = await ApplyProfilePatchAsync(service, [change],
                    _ => { confirmations++; return Task.FromResult(true); });
                Assert(confirmations == 0 && saves == 0, "Restricted schedule edit reached approval: " + result);
            }

            var read = await service.ExecuteToolAsync(
                new AiToolCall("read", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
                _ => Task.FromResult(false), default);
            using var doc = JsonDocument.Parse(read);
            Assert(doc.RootElement.GetProperty("writeRestrictions").GetProperty("scheduleEditingDisabled").GetBoolean(),
                "AI did not receive the host schedule restriction.");

            active = new ManagementPolicy();
            var changed = await ApplyProfilePatchAsync(service, [location], _ =>
            {
                confirmations++;
                active = policy;
                return Task.FromResult(true);
            });
            Assert(confirmations == 1 && saves == 0 && profile.ScheduleItems[math].Location == "一教 203", changed);
            active = new ManagementPolicy();
            var allowed = await ApplyProfilePatchAsync(service, [location]);
            Assert(saves == 1 && profile.ScheduleItems[math].Location == "Room A", allowed);
        }
    }

    private static async Task TestSchedulePatchAsync()
    {
        var profile = new Profile { ScheduleType = ScheduleType.Schedule };
        profile.Migrations.Add(new ProfileMigration { Id = "host-migration" });
        var policy = new ManagementPolicy();
        var saves = 0;
        var confirmations = 0;
        var fail = false;
        var service = new ClassIslandProfileAiService(() => profile, () => "Example.json", () =>
        {
            saves++;
            if (fail) { fail = false; throw new IOException("Test save failure."); }
        }, () => false, () => policy, () => new ManagementCredentialConfig(),
            NullLogger<ClassIslandProfileAiService>.Instance);
        var id = Guid.NewGuid();
        var path = $"/ScheduleItems/{id}";
        async Task<string> Patch(string op, string key, object value) =>
            await ApplyProfilePatchAsync(service, [new { op, path = key, value }],
                preview => { confirmations++; return Task.FromResult(true); });
        var item = new ScheduleItem
        {
            StartTime = TimeSpan.FromHours(8),
            EndTime = TimeSpan.FromHours(9),
            Location = "101",
            EnableRule = new TimeRule { Type = TimeRule.TimeRuleType.Loop, LoopCycleDays = 3, LoopOffsetDays = 1 }
        };
        await Patch("replace", "/Migrations/0/Id", "not-allowed");
        await Patch("replace", "/ScheduleType", 80);
        await Patch("add", "/ScheduleItems", new { });
        await Patch("add", "/OrderedSchedulesV2/2027-01-09T12:00:00", new { SetEmpty = true });
        policy.DisableProfileTimeLayoutEditing = true;
        await Patch("add", path, item);
        policy.DisableProfileTimeLayoutEditing = false;
        policy.DisableProfileClassPlanEditing = true;
        await Patch("replace", "/ScheduleType", 0);
        policy.DisableProfileClassPlanEditing = false;
        Assert(confirmations == 0 && saves == 0, "Invalid or restricted changes reached approval.");
        var added = await Patch("add", path, item);
        Assert(saves == 1 && profile.ScheduleItems.ContainsKey(id), added);
        var live = profile.ScheduleItems[id];
        var watched = live.EnableRule.ExcludedDates;
        var changes = 0;
        watched.CollectionChanged += (_, _) => changes++;
        var invalid = new (string Property, object Value)[]
        {
            ("EnableRule/LoopOffsetDays", 3), ("EnableRule/LoopCycleDays", 0),
            ("EnableRule/Type", -1), ("EndTime", "07:30:00"), ("SubjectId", Guid.NewGuid()),
            ("ReplacementTarget", new { ScheduleItemId = id, Date = "2027-01-05" })
        };
        foreach (var (key, value) in invalid) await Patch("add", path + "/" + key, value);
        Assert(confirmations == 1 && saves == 1, "Invalid rule was confirmed.");
        var edited = await Patch("add", path + "/EnableRule/ExcludedDates/-", "2027-01-06");
        Assert(saves == 2 && watched.Count == 1 && ReferenceEquals(live, profile.ScheduleItems[id]) &&
            ReferenceEquals(watched, live.EnableRule.ExcludedDates) && changes > 0, edited);
        fail = true;
        var rolledBack = await Patch("replace", path + "/EnableRule/ExcludedDates/0", "2027-01-07");
        Assert(rolledBack.Contains("rolled_back") && watched.Single() == TestMonday.AddDays(2) &&
            profile.Migrations.Single().Id == "host-migration", rolledBack);
        var ordered = await Patch("add", "/OrderedSchedulesV2/2027-01-10T00:00:00",
            new { SetEmpty = false, SourceDate = "2027-01-04" });
        Assert(profile.OrderedSchedulesV2.Count == 1, ordered);
    }

    private static Profile BuildSchedule(out Guid math, out Guid replacement, out Guid loop)
    {
        var profile = new Profile { Name = "七年级一班", ScheduleType = ScheduleType.Schedule };
        var mathSubject = Guid.NewGuid();
        var readingSubject = Guid.NewGuid();
        profile.Subjects[mathSubject] = new Subject { Name = "数学", TeacherName = "林老师" };
        profile.Subjects[readingSubject] = new Subject { Name = "语文", TeacherName = "陈老师" };
        math = Guid.NewGuid();
        replacement = Guid.NewGuid();
        loop = Guid.NewGuid();
        profile.ScheduleItems[math] = new ScheduleItem
        {
            SubjectId = mathSubject, Location = "一教 203", StartTime = new TimeSpan(8, 0, 0), EndTime = new TimeSpan(8, 45, 0),
            EnableRule = new TimeRule { WeekDay = 1, AdditionalDates = [TestMonday.AddDays(1)] }
        };
        profile.ScheduleItems[replacement] = new ScheduleItem
        {
            SubjectId = readingSubject, Location = "图书馆", StartTime = new TimeSpan(8, 0, 0), EndTime = new TimeSpan(8, 45, 0),
            EnableRule = new TimeRule { Type = TimeRule.TimeRuleType.Date, EnableDates = [TestMonday] },
            ReplacementTarget = new ScheduleItemReplacementTarget(math, TestMonday.ToDateTime(TimeOnly.MinValue))
        };
        profile.ScheduleItems[loop] = new ScheduleItem
        {
            SubjectId = readingSubject, Location = "一教 203", StartTime = new TimeSpan(9, 0, 0), EndTime = new TimeSpan(9, 45, 0),
            EnableRule = new TimeRule
            {
                Type = TimeRule.TimeRuleType.Loop, LoopCycleDays = 2, LoopOffsetDays = 0,
                ExcludedDates = [TestMonday.AddDays(4)], AdditionalDates = [TestMonday.AddDays(5)]
            }
        };
        profile.OrderedSchedulesV2[TestMonday.AddDays(2).ToDateTime(TimeOnly.MinValue)] =
            new OrderedScheduleV2 { SourceDate = TestMonday.ToDateTime(TimeOnly.MinValue) };
        profile.OrderedSchedulesV2[TestMonday.AddDays(3).ToDateTime(TimeOnly.MinValue)] = new OrderedScheduleV2 { SetEmpty = true };
        return profile;
    }

    private static Task TestScheduleWorkbookAsync()
    {
        var profile = BuildSchedule(out var math, out var replacement, out var loop);
        var source = new ProfileExportSource
        {
            FilePath = "demo.json", Today = TestMonday.AddDays(3),
            Profile = JsonSerializer.SerializeToElement(profile).Deserialize<ClassIslandProfileDocument>()!
        };
        var exporter = new ClassIslandProfileExcelExporter(NullLogger<ClassIslandProfileExcelExporter>.Instance);
        var days = Enumerable.Range(0, 8).ToDictionary(i => TestMonday.AddDays(i), i => i switch
        {
            0 => new[] { replacement, loop }, 1 or 7 => new[] { math }, 2 => [math, loop], _ => []
        });
        foreach (var xlsx in new[] { true, false })
        {
            var options = new ProfileExcelExportOptions { ExportSchedule = true, UseXlsx = xlsx, ResolvedDays = days };
            CheckWorkbook(exporter.BuildWorkbook(source, options));
            var multi = exporter.BuildExportFiles(source, options with { ExportSubject = true, SeparateFiles = true, ScheduleEnd = TestMonday.AddDays(7) });
            Assert(multi.Count == 2, "Expected separate schedule and subject workbooks.");
            using var book = WorkbookFactory.Create(new MemoryStream(multi.Single(f => f.FileName.Contains("_日程.")).Content));
            Assert(book.GetSheet("周表 2027-01-11") != null && book.GetSheet("周表 2027-01-11").GetRow(1).LastCellNum == 2,
                "Partial second week contains dates outside the user's selection.");
        }
        return Task.CompletedTask;
    }

    private static void CheckWorkbook(byte[] data)
    {
        using var workbook = WorkbookFactory.Create(new MemoryStream(data));
        var week = workbook.GetSheet("周表 2027-01-04");
        Assert(workbook.GetSheet("日程规则").LastRowNum == 3 && workbook.GetSheet("调课记录").LastRowNum == 2,
            "Missing detailed rules or date overrides.");
        var monday = week.GetRow(2).GetCell(1).StringCellValue;
        Assert(monday.Contains("语文") && monday.Contains("图书馆") && monday.Contains("陈老师") &&
            week.GetRow(2).GetCell(3).StringCellValue.Contains("数学") &&
            week.GetRow(1).GetCell(4).StringCellValue.Contains("无课") && week.PrintSetup.Landscape &&
            week.PrintSetup.FitWidth == 1, "Incorrect week contents or print layout.");
    }
}
