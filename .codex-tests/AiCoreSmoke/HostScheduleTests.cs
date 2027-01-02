using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    // Exercise the shipped host's calendar against in-memory fixtures. No startup,
    // real profile, system time modification, or user configuration is involved.
    private static async Task TestHostScheduleAsync(string directory, string output)
    {
        Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }
        AssemblyLoadContext.Default.Resolving += Resolve;
        try
        {
            var host = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, "ClassIsland.dll"));
            object Make(string name) => RuntimeHelpers.GetUninitializedObject(host.GetType("ClassIsland." + name, true)!);
            static void Set(object obj, string field, object value) =>
                (obj.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingFieldException(field)).SetValue(obj, value);

            var profiles = (IProfileService)Make("Services.ProfileService");
            var lessons = (ILessonsService)Make("Services.LessonsService");
            var settings = Make("Models.Settings");
            var service = Make("Services.SettingsService");
            Set(settings, "_singleWeekStartTime", TestMonday.ToDateTime(TimeOnly.MinValue));
            Set(settings, "_multiWeekRotationMaxCycle", 4);
            Set(settings, "_multiWeekRotationOffset", new System.Collections.ObjectModel.ObservableCollection<int>([-1,-1,0,0,0]));
            Set(service, "_settings", settings);
            Set(lessons, "<SettingsService>k__BackingField", service);
            Set(lessons, "<ProfileService>k__BackingField", profiles);
            profiles.CurrentProfilePath = "schedule-fixture.json";
            profiles.Profile = BuildSchedule(out var math, out var replacement, out var loop);
            var exporter = new ClassIslandProfileExcelExporter(NullLogger<ClassIslandProfileExcelExporter>.Instance,
                profiles, lessons);
            var source = exporter.LoadCurrentProfile();
            var options = await exporter.PrepareScheduleAsync(source, new ProfileExcelExportOptions
            {
                ExportSchedule = true, ScheduleStart = TestMonday, ScheduleEnd = TestMonday.AddDays(6)
            });
            var days = options.ResolvedDays!;
            Assert(days[TestMonday].SequenceEqual(new[] { replacement, loop }) &&
                days[TestMonday.AddDays(1)].SequenceEqual(new[] { math }) &&
                days[TestMonday.AddDays(2)].SequenceEqual(new[] { math, loop }) &&
                days[TestMonday.AddDays(3)].Length == 0 && days[TestMonday.AddDays(4)].Length == 0 &&
                days[TestMonday.AddDays(5)].SequenceEqual(new[] { loop }), "Host calendar differs from the fixture.");
            var ai = new ClassIslandProfileAiService(() => profiles.Profile, () => profiles.CurrentProfilePath,
                () => throw new InvalidOperationException(), () => false, () => new ManagementPolicy(),
                () => new ManagementCredentialConfig(), NullLogger<ClassIslandProfileAiService>.Instance,
                resolveDay: day => lessons.GetScheduleItemsByDate(day).Keys.ToArray());
            var response = await ai.ExecuteToolAsync(new AiToolCall("week", ClassIslandProfileAiService.ReadProfileToolName,
                """{"startDate":"2027-01-04","endDate":"2027-01-10"}"""), _ => Task.FromResult(false), default);
            using var doc = JsonDocument.Parse(response);
            foreach (var (day, ids) in days)
                Assert(doc.RootElement.GetProperty("resolvedScheduleItemIds").GetProperty(day.ToString("yyyy-MM-dd"))
                    .Deserialize<Guid[]>()!.SequenceEqual(ids), "AI and Excel dates differ.");
            var bytes = exporter.BuildWorkbook(source, options);
            CheckWorkbook(bytes);
            Directory.CreateDirectory(output);
            File.WriteAllBytes(Path.Combine(output, "ScheduleExample.xlsx"), bytes);
            Console.WriteLine("Verified seven dates against " +
                host.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        }
        finally { AssemblyLoadContext.Default.Resolving -= Resolve; }
    }
}
