using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using SystemTools.Helpers;
using ClassIsland.Shared;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools.Services;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task WithProvidersAsync(Func<Task> run)
    {
        var backup = IActionService.ActionInfos.ToArray();
        var host = IAppHost.Host;
        try
        {
            IActionService.ActionInfos.Clear();
            using var providers = RegisterActionProviders();
            await run();
        }
        finally
        {
            IAppHost.Host = host;
            IActionService.ActionInfos.Clear();
            foreach (var (key, value) in backup) IActionService.ActionInfos[key] = value;
        }
    }

    private static async Task TestImmediateAuthorizationAsync()
    {
        var users = new ManagementCredentialConfig { UserCredential = "test" };
        var open = new ManagementPolicy();
        var locked = new ManagementPolicy { DisableSettingsEditing = true };
        var personal = new ManagementCredentialConfig();
        foreach (var id in new[] { "SystemTools.TriggerCustomTrigger", "SystemTools.Delete", "SystemTools.Shutdown" })
        {
            Assert(AiActionSecurityPolicy.EvaluateAction(id, false, open, users).IsBlocked, "User-only fallback.");
            Assert(AiActionSecurityPolicy.EvaluateAction(id, true, open, personal).IsBlocked, "Managed fallback.");
            Assert(AiActionSecurityPolicy.EvaluateAction(id, false, new() { DisableProfileEditing = true }, personal).IsBlocked,
                "Restricted local environment treated as personal.");
            Assert(AiActionSecurityPolicy.EvaluateAction(id, false, open, personal) is
                { IsBlocked: false, RequiresHostAuthorization: false, RequiredAuthorizeLevel: AuthorizeLevel.Admin },
                "Personal confirmation no longer permitted.");
        }
        foreach (var id in new[] { "SystemTools.BackgroundPlayAudio", "SystemTools.ChangeWallpaper",
            "SystemTools.ToggleFloatingWindowProfile", "SystemTools.EnableVoiceWakeAi", "SystemTools.BlackScreenHtml",
            "SystemTools.TriggerCustomTrigger", "SystemTools.Delete", "Some.Plugin" })
            Assert(AiActionSecurityPolicy.EvaluateAction(id, false, locked, personal).IsBlocked, id);

        await WithProvidersAsync(async () =>
        {
            const string id = "SystemTools.TriggerCustomTrigger";
            RegisterAction(id, "测试通知");
            var credentials = new ManagementCredentialConfig { AdminCredential = "admin-a" };
            var managed = false;
            var dispatched = 0;
            var requested = 0;
            Func<Task<bool>> authorize = () => Task.FromResult(true);
            Task<bool> Authorize()
            {
                requested++;
                return authorize();
            }
            Task<bool> Management(AuthorizeLevel level, CancellationToken token)
            {
                Assert(level == AuthorizeLevel.Admin, "Wrong authorization level.");
                return AiUiOperation.RunAsync(_ => Authorize(), token);
            }
            var service = new ClassIslandActionAiService(set =>
            {
                dispatched++;
                foreach (var item in set.ActionItems) item.SetEndRunning();
                return Task.CompletedTask;
            }, _ => Task.CompletedTask, () => managed, () => open, () => credentials,
                NullLogger<ClassIslandActionAiService>.Instance, Management);
            var args = JsonSerializer.Serialize(new { summary = "测试", actions = new[] { new { id } } });
            Task<string> Run(Func<ActionExecutionPreview, Task<bool>> confirm, CancellationToken token = default) =>
                service.ExecuteToolAsync(new AiToolCall("a", ClassIslandActionAiService.ExecuteActionsToolName, args),
                    confirm, new HashSet<string> { id }, new HashSet<string> { id }, new HashSet<string>(), token);

            await Run(_ => { open.DisableSettingsEditing = true; return Task.FromResult(true); });
            Assert(requested == 0 && dispatched == 0, "Policy changed during preview.");
            open.DisableSettingsEditing = false;
            authorize = () => { credentials.AdminCredential = "admin-b"; return Task.FromResult(true); };
            await Run(_ => Task.FromResult(true));
            Assert(requested == 1 && dispatched == 0, "Credentials changed during authorization.");
            var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            authorize = () => late.Task;
            using var cancel = new CancellationTokenSource();
            var waiting = Run(_ => Task.FromResult(true), cancel.Token);
            cancel.Cancel();
            try { await waiting.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Ignored cancellation"); }
            catch (OperationCanceledException) { }
            late.SetResult(true);
            Assert(dispatched == 0, "Late authorization must not execute.");
            authorize = () => Task.FromResult(true);
            await Run(_ => Task.FromResult(true));
            Assert(dispatched == 1, "Expected exactly one approved dispatch.");
        });
    }

    private static Task TestScheduledAuthorizationAsync() => WithProvidersAsync(async () =>
    {
        var layout = Guid.NewGuid();
        var profile = new Profile();
        profile.TimeLayouts.Add(layout, new TimeLayout { Name = "测试时间表" });
        var credentials = new ManagementCredentialConfig();
        var policy = new ManagementPolicy();
        var authorization = 0;
        var allowed = true;
        var saves = 0;
        Task<bool> Management(AuthorizeLevel level, CancellationToken token)
        {
            Assert(level == AuthorizeLevel.Admin, "Wrong authorization level.");
            authorization++;
            return Task.FromResult(allowed);
        }

        var service = new ClassIslandProfileAiService(() => profile, () => "Sample.json", () => saves++,
            () => false, () => policy, () => credentials, NullLogger<ClassIslandProfileAiService>.Instance,
            Management, CreateActionAiService());
        var path = $"/TimeLayouts/{layout}/Layouts";
        object Insert(string id) => new
        {
            op = "add", path = path + "/-", value = new
            {
                TimeType = 3, StartTime = "09:15:00", EndTime = "09:15:00",
                ActionSet = new { Actions = new[] { new { Id = id, Settings = new { notifyOnExecute = true } } } }
            }
        };
        var confirmations = 0;
        ProfileModificationPreview? preview = null;
        Func<Task<bool>> confirm = () => Task.FromResult(true);
        async Task<string> Patch(object operation, CancellationToken token = default)
        {
            var json = await service.ExecuteToolAsync(
                new AiToolCall("read", ClassIslandProfileAiService.ReadProfileToolName, "{}"),
                _ => Task.FromResult(false), token);
            using var doc = JsonDocument.Parse(json);
            var request = JsonSerializer.Serialize(new
            {
                summary = "测试", baseRevision = doc.RootElement.GetProperty("revision"), operations = new[] { operation }
            });
            return await service.ExecuteToolAsync(
                new AiToolCall("patch", ClassIslandProfileAiService.PatchProfileToolName, request),
                p => { preview = p; confirmations++; return confirm(); }, token);
        }

        var add = Insert("SystemTools.ShowDesktop");
        await Patch(add);
        credentials.UserCredential = "user";
        await Patch(add);
        credentials.AdminCredential = "admin";
        await Patch(Insert("unknown"));
        await Patch(Insert("SystemTools.FullscreenClock")); // no settings accepted
        await Patch(new { op = "add", path = $"/TimeLayouts/{layout.ToString().ToUpperInvariant()}", value = new { } });
        Assert(confirmations == 0 && saves == 0, "An unverified change reached confirmation.");
        allowed = false;
        var denial = await Patch(add);
        Assert(authorization == 1 && saves == 0 && preview!.RequiresHostAuthorization &&
            preview.ScheduledActionDetails.Contains("09:15:00") &&
            preview.ScheduledActionDetails.Contains("SystemTools.ShowDesktop") &&
            preview.ScheduledActionDetails.Contains("notifyOnExecute"), "Missing timed action preview. " + denial);
        allowed = true;
        var ok = await Patch(add);
        Assert(authorization == 2 && saves == 1 && profile.TimeLayouts[layout].Layouts.Count == 1, ok);
        var liveSet = profile.TimeLayouts[layout].Layouts[0].ActionSet;
        Assert(liveSet != null && !ReferenceEquals(liveSet, preview!.CandidateProfile.TimeLayouts[layout].Layouts[0].ActionSet),
            "The approval snapshot shares the live ActionSet.");
        var changeTime = new { op = "replace", path = path + "/0/StartTime", value = "10:45:00" };
        confirm = () => { policy.DisableSettingsEditing = true; return Task.FromResult(true); };
        await Patch(changeTime);
        Assert(saves == 1 && authorization == 2 && preview!.ScheduledActionDetails.Contains("10:45:00"),
            "Changed policy or time ignored.");
        policy.DisableSettingsEditing = false;
        confirm = () => Task.FromResult(true);
        await Patch(new { op = "replace", path = "/Name", value = "日常修改" });
        Assert(authorization == 2 && saves == 2, "Unrelated edit demanded administrator authentication.");
        using var cancellation = new CancellationTokenSource();
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm = () => blocked.Task;
        var pending = Patch(changeTime, cancellation.Token);
        cancellation.Cancel();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Canceled patch was accepted."); }
        catch (OperationCanceledException) { }
        blocked.SetResult(true);
        confirm = () => Task.FromResult(true);
        var changed = await Patch(changeTime).WaitAsync(TimeSpan.FromSeconds(2));
        Assert(authorization == 3 && saves == 3, "Canceled approval kept the write lock. " + changed);
    });
}
