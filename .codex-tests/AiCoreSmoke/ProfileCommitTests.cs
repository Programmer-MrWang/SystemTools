using System.ComponentModel;
using System.Text.Json;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    private sealed class ProfileObserver
    {
        internal int Writes;
        internal void LoadProfileAsync(Profile profile, bool named)
        {
            var name = profile.Name;
            if (named) profile.PropertyChanged += ProfileOnPropertyChanged;
            else profile.PropertyChanged += (_, _) => { GC.KeepAlive(name); Writes++; };
        }
        private void ProfileOnPropertyChanged(object? sender, PropertyChangedEventArgs args) => Writes++;
    }

    private static async Task<string> ApplyProfilePatchAsync(ClassIslandProfileAiService service,
        object[] operations, Func<ProfileModificationPreview, Task<bool>>? confirm = null)
    {
        var json = await service.ExecuteToolAsync(
            new AiToolCall("read", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
            _ => Task.FromResult(false), CancellationToken.None);
        using var doc = JsonDocument.Parse(json);
        var request = JsonSerializer.Serialize(new
        {
            summary = "检查档案同步", baseRevision = doc.RootElement.GetProperty("revision"), operations
        });
        return await service.ExecuteToolAsync(
            new AiToolCall("patch", ClassIslandProfileAiService.PatchProfileToolName, request),
            confirm ?? (_ => Task.FromResult(true)), CancellationToken.None);
    }

    private static async Task TestProfileTransactionAsync()
    {
        foreach (var named in new[] { true, false })
        {
            var p = new Profile();
            var host = new ProfileObserver();
            host.LoadProfileAsync(p, named);
            var ui = 0;
            p.PropertyChanged += (_, _) => ui++;
            using (var batch = ClassIslandProfileAiService.PauseProfileAutoSave(p, host))
            {
                Assert(batch != null, "Failed to identify profile autosave.");
                p.Name = "Test";
                p.IsTempClassPlanGroupEnabled = true;
                Assert(ui == 2 && host.Writes == 0, "Wrong listener was suppressed.");
            }
            p.Name = "Next";
            Assert(ui == 3 && host.Writes == 1, "Autosave not restored exactly once.");
        }

        var temp = CreateTempDir("ProfileBackup");
        var profile = new Profile { Name = "old" };
        try
        {
            ClassIslandProfileAiService.SaveBackup(temp, profile);
            var copy = JsonSerializer.Deserialize<Profile>(File.ReadAllText(
                Path.Combine(temp, "ProfileBackups", $"{profile.Id:N}.json")));
            Assert(copy?.Name == "old" && copy.Id == profile.Id, "Original snapshot not recoverable.");
        }
        finally { TryDeleteDir(temp); }

        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var plan = new ClassPlan { Name = "existing", TimeLayoutId = oldId, IsEnabled = true };
        profile.TimeLayouts.Add(oldId, new TimeLayout { Name = "old" });
        profile.ClassPlans.Add(planId, plan);
        profile.Subjects.Add(subject, new Subject { Name = "old" });
        var original = JsonSerializer.SerializeToNode(profile);
        var saves = 0;
        var fail = true;
        var dangling = false;
        profile.TimeLayouts.CollectionChanged += (_, _) =>
        {
            if (!profile.TimeLayouts.ContainsKey(plan.TimeLayoutId)) dangling = true;
        };
        profile.PropertyChanged += (_, e) =>
        {
            if (fail && saves == 1 && e.PropertyName == nameof(Profile.Name)) throw new IOException("Transient error");
        };
        var fileName = "test.json";
        var service = new ClassIslandProfileAiService(() => profile, () => fileName, () =>
        {
            saves++;
            if (fail && saves == 1) throw new IOException("Simulated first write failure.");
        }, () => false, () => new ManagementPolicy(), () => new ManagementCredentialConfig(),
            NullLogger<ClassIslandProfileAiService>.Instance);
        object[] changes =
        [
            new { op = "add", path = $"/TimeLayouts/{newId}", value = new { Name = "new", Layouts = Array.Empty<object>() } },
            new { op = "replace", path = $"/ClassPlans/{planId}/TimeLayoutId", value = newId },
            new { op = "remove", path = $"/TimeLayouts/{oldId}" },
            new { op = "replace", path = $"/Subjects/{subject}/Name", value = "updated" },
            new { op = "replace", path = "/Name", value = "new" },
            new { op = "replace", path = "/TempClassPlanId", value = planId }
        ];
        var result = await ApplyProfilePatchAsync(service, changes);
        Assert(result.Contains("rolled_back") && saves == 2 && !dangling &&
            System.Text.Json.Nodes.JsonNode.DeepEquals(original, JsonSerializer.SerializeToNode(profile)),
            "Interrupted rollback did not restore the complete graph. " + result);
        fail = false;
        await ApplyProfilePatchAsync(service, changes, _ =>
        {
            fileName = "changed.json";
            return Task.FromResult(true);
        });
        Assert(saves == 2 && profile.Name == "old", "Profile switched during confirmation.");
        result = await ApplyProfilePatchAsync(service, changes);
        Assert(result.Contains("applied") && saves == 3 && !dangling && ReferenceEquals(profile.ClassPlans[planId], plan) &&
            plan.TimeLayoutId == newId && !profile.TimeLayouts.ContainsKey(oldId), result);
    }
}
