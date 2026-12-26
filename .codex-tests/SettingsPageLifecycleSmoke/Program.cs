using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Models.Ruleset;
using SystemTools;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;
using SystemTools.Triggers;

namespace SettingsPageLifecycleSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== SystemTools SettingsPage Lifecycle & Leak Smoke Tests ===");

        RunTest("1. ViewModel constructor does not subscribe or leak", TestVmConstructorZeroLeak);
        RunTest("2. ViewModel activate/edit/deactivate & Dispose unsubscribe all and allow GC", TestVmActivateEditDeactivateAndDisposeZeroLeak);
        RunTest("3. ViewModel symmetric reactivate and idempotency", TestVmSymmetricReactivateAndIdempotency);
        RunTest("4. ViewModel replacing HidingRules unsubscribes old Ruleset immediately", TestVmReplacingHidingRulesUnsubscribesOldRuleset);
        RunTest("5. ViewModel stale EntriesChanged generation cannot resurrect subscriptions", TestVmStaleGenerationCannotResurrect);
        RunTest("6. ViewModel removing current profile falls back to Default even if SelectedItem cleared", TestVmDeleteCurrentProfileFallsBackToDefault);
        RunTest("7. SettingsPageBase non-IDisposable contract & SystemToolsSettingsPage lifecycle", TestSettingsPageContractAndMainPageLifecycle);
        RunTest("8. FloatingWindowEditorSettingsPage lifecycle, profile switch, ruleset & removed RuleGroup cleanup", TestFloatingWindowEditorPageLifecycleAndCleanup);

        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"SystemTools_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static FloatingWindowProfileManager CreateProfileManager(string dir)
    {
        var ctor = typeof(FloatingWindowProfileManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(string)],
            modifiers: null)!;
        return (FloatingWindowProfileManager)ctor.Invoke([dir]);
    }

    private static (MainConfigHandler Config, FloatingWindowProfileManager ProfileManager, FloatingWindowService Service) CreateHarness(string dir)
    {
        var configDir = Path.Combine(dir, "config");
        var profilesDir = Path.Combine(dir, "profiles");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(profilesDir);

        var config = new MainConfigHandler(configDir);
        var profileManager = CreateProfileManager(profilesDir);
        var service = new FloatingWindowService(config, profileManager, null!);
        return (config, profileManager, service);
    }

    private static void SeedButtonEntry(FloatingWindowService service, string buttonId)
    {
        var entriesField = typeof(FloatingWindowService).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var entries = (Dictionary<FloatingWindowTrigger, FloatingWindowEntry>)entriesField.GetValue(service)!;
        var fakeTrigger = (FloatingWindowTrigger)RuntimeHelpers.GetUninitializedObject(typeof(FloatingWindowTrigger));
        var settingsProp = typeof(ClassIsland.Core.Abstractions.Automation.TriggerBase)
            .GetProperty("SettingsInternal", BindingFlags.Instance | BindingFlags.NonPublic)!;
        settingsProp.SetValue(fakeTrigger, new FloatingWindowTriggerConfig
        {
            ButtonId = buttonId,
            ButtonName = buttonId
        });
        entries[fakeTrigger] = new FloatingWindowEntry(
            buttonId,
            string.Empty,
            buttonId,
            false,
            false,
            buttonId,
            () => { },
            () => { });
    }

    private static int GetEventInvocationCount(object target, string eventName)
    {
        var type = target.GetType();
        while (type != null)
        {
            var field = type.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field != null && typeof(Delegate).IsAssignableFrom(field.FieldType))
            {
                var del = (Delegate?)field.GetValue(target);
                return del?.GetInvocationList().Length ?? 0;
            }

            type = type.BaseType;
        }

        throw new MissingFieldException(target.GetType().FullName, eventName);
    }

    private static void ForceGcAndAssertCollected<T>(WeakReference<T> weakRef, string label) where T : class
    {
        for (var i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!weakRef.TryGetTarget(out _))
            {
                return;
            }
        }

        throw new InvalidOperationException($"{label} was NOT collected by GC after 6 full GC cycles.");
    }

    private static void InvokeMethod(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                     ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        method.Invoke(target, args);
    }

    private static T InvokeMethod<T>(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                     ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        return (T)method.Invoke(target, args)!;
    }

    private static void SetField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        field.SetValue(target, value);
    }

    private static T GetField<T>(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        return (T)field.GetValue(target)!;
    }

    private static void TestVmConstructorZeroLeak()
    {
        var dir = CreateTempDir("SettingsVmCtor");
        try
        {
            var (config, _, service) = CreateHarness(dir);
            try
            {
                var weakVm = CreateUnsubscribedVm(config, service);
                ForceGcAndAssertCollected(weakVm, "Unsubscribed SystemToolsSettingsViewModel");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SystemToolsSettingsViewModel> CreateUnsubscribedVm(
        MainConfigHandler config,
        FloatingWindowService service)
    {
        var vm = new SystemToolsSettingsViewModel(config, service);
        Assert(GetEventInvocationCount(service, "EntriesChanged") == 0,
            "Constructor must not subscribe to FloatingWindowService.EntriesChanged.");
        return new WeakReference<SystemToolsSettingsViewModel>(vm);
    }

    private static void TestVmActivateEditDeactivateAndDisposeZeroLeak()
    {
        foreach (var useDispose in new[] { false, true })
        {
            var dir = CreateTempDir(useDispose ? "SettingsVmDispose" : "SettingsVmDeactivate");
            try
            {
                var (config, profileManager, service) = CreateHarness(dir);
                try
                {
                    SeedButtonEntry(service, "BtnA");
                    SeedButtonEntry(service, "BtnB");

                    var row0 = new RowRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };
                    var row1 = new RowRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };
                    var btnA = new ButtonRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };
                    var btnB = new ButtonRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };

                    var profile = profileManager.CurrentProfile;
                    profile.FloatingWindowButtonRows = [["BtnA"], ["BtnB"]];
                    profile.FloatingWindowRowRulesets = [row0, row1];
                    profile.FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
                    {
                        ["BtnA"] = btnA,
                        ["BtnB"] = btnB
                    };
                    profileManager.SaveProfile();

                    var defaultPath = Path.Combine(profileManager.ProfilesDirectory, "Default.json");

                    var weakVm = RunActivateEditTeardown(
                        config,
                        service,
                        row0,
                        row1,
                        btnA,
                        btnB,
                        useDispose,
                        defaultPath);

                    Assert(GetEventInvocationCount(service, "EntriesChanged") == 0, "EntriesChanged leaked after teardown.");
                    Assert(GetEventInvocationCount(row0, "PropertyChanged") == 0, "row0.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(row0.HidingRules, "PropertyChanged") == 0, "row0.HidingRules.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(row1, "PropertyChanged") == 0, "row1.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(row1.HidingRules, "PropertyChanged") == 0, "row1.HidingRules.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 0, "btnA.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(btnA.HidingRules, "PropertyChanged") == 0, "btnA.HidingRules.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(btnB, "PropertyChanged") == 0, "btnB.PropertyChanged leaked.");
                    Assert(GetEventInvocationCount(btnB.HidingRules, "PropertyChanged") == 0, "btnB.HidingRules.PropertyChanged leaked.");

                    var contentBefore = File.ReadAllText(defaultPath);
                    row0.IsVisible = false;
                    btnA.IsVisible = false;
                    var contentAfter = File.ReadAllText(defaultPath);
                    Assert(contentBefore == contentAfter,
                        "Mutating ruleset after teardown must NOT rewrite profile JSON on disk.");

                    ForceGcAndAssertCollected(
                        weakVm,
                        useDispose ? "Disposed SystemToolsSettingsViewModel" : "Deactivated SystemToolsSettingsViewModel");
                }
                finally
                {
                    config.Dispose();
                }
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SystemToolsSettingsViewModel> RunActivateEditTeardown(
        MainConfigHandler config,
        FloatingWindowService service,
        RowRulesetConfig row0,
        RowRulesetConfig row1,
        ButtonRulesetConfig btnA,
        ButtonRulesetConfig btnB,
        bool useDispose,
        string defaultPath)
    {
        var vm = new SystemToolsSettingsViewModel(config, service);
        vm.ActivateFloatingWindowSync();

        Assert(GetEventInvocationCount(service, "EntriesChanged") == 1, "Expected EntriesChanged count = 1 when active.");
        Assert(GetEventInvocationCount(row0, "PropertyChanged") == 1, "Expected row0 subscription = 1.");
        Assert(GetEventInvocationCount(row0.HidingRules, "PropertyChanged") == 1, "Expected row0.HidingRules subscription = 1.");
        Assert(GetEventInvocationCount(row1, "PropertyChanged") == 1, "Expected row1 subscription = 1.");
        Assert(GetEventInvocationCount(row1.HidingRules, "PropertyChanged") == 1, "Expected row1.HidingRules subscription = 1.");
        Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 1, "Expected btnA subscription = 1.");
        Assert(GetEventInvocationCount(btnA.HidingRules, "PropertyChanged") == 1, "Expected btnA.HidingRules subscription = 1.");
        Assert(GetEventInvocationCount(btnB, "PropertyChanged") == 1, "Expected btnB subscription = 1.");
        Assert(GetEventInvocationCount(btnB.HidingRules, "PropertyChanged") == 1, "Expected btnB.HidingRules subscription = 1.");

        // Edit while active -> should persist.
        row1.HideOnRule = true;
        var activeJson = File.ReadAllText(defaultPath);
        Assert(activeJson.Contains("\"hideOnRule\": true", StringComparison.OrdinalIgnoreCase) ||
               activeJson.Contains("\"hideOnRule\":true", StringComparison.OrdinalIgnoreCase),
            "Expected editing row1 while active to persist profile.");

        // Add and remove row to exercise dynamic tracking.
        vm.AddFloatingTriggerRow();
        var addedRuleset = vm.FloatingTriggerRows[^1].RowRuleset;
        Assert(GetEventInvocationCount(addedRuleset, "PropertyChanged") == 1, "Added row ruleset should be subscribed.");
        Assert(vm.RemoveFloatingTriggerRow(vm.FloatingTriggerRows[^1]), "RemoveFloatingTriggerRow failed.");
        Assert(GetEventInvocationCount(addedRuleset, "PropertyChanged") == 0, "Removed row ruleset should be unsubscribed.");

        if (useDispose)
        {
            vm.Dispose();
        }
        else
        {
            vm.DeactivateFloatingWindowSync();
        }

        return new WeakReference<SystemToolsSettingsViewModel>(vm);
    }

    private static void TestVmSymmetricReactivateAndIdempotency()
    {
        var dir = CreateTempDir("SettingsVmReactivate");
        try
        {
            var (config, profileManager, service) = CreateHarness(dir);
            try
            {
                SeedButtonEntry(service, "BtnA");
                var row0 = new RowRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };
                var btnA = new ButtonRulesetConfig { IsVisible = true, HidingRules = new Ruleset() };
                profileManager.CurrentProfile.FloatingWindowButtonRows = [["BtnA"]];
                profileManager.CurrentProfile.FloatingWindowRowRulesets = [row0];
                profileManager.CurrentProfile.FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
                {
                    ["BtnA"] = btnA
                };
                profileManager.SaveProfile();
                var defaultPath = Path.Combine(profileManager.ProfilesDirectory, "Default.json");

                var vm = new SystemToolsSettingsViewModel(config, service);

                vm.ActivateFloatingWindowSync();
                vm.ActivateFloatingWindowSync();
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 1, "Double Activate must stay at 1.");
                Assert(GetEventInvocationCount(row0, "PropertyChanged") == 1, "Double Activate must keep row0 at 1.");
                Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 1, "Double Activate must keep btnA at 1.");

                vm.DeactivateFloatingWindowSync();
                vm.DeactivateFloatingWindowSync();
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 0, "Double Deactivate must stay at 0.");
                Assert(GetEventInvocationCount(row0, "PropertyChanged") == 0, "Double Deactivate must keep row0 at 0.");
                Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 0, "Double Deactivate must keep btnA at 0.");

                vm.ActivateFloatingWindowSync();
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 1, "Reactivate must restore EntriesChanged = 1.");
                Assert(GetEventInvocationCount(row0, "PropertyChanged") == 1, "Reactivate must restore row0 = 1.");
                Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 1, "Reactivate must restore btnA = 1.");

                row0.HideOnRule = true;
                var json = File.ReadAllText(defaultPath);
                Assert(json.Contains("\"hideOnRule\": true", StringComparison.OrdinalIgnoreCase) ||
                       json.Contains("\"hideOnRule\":true", StringComparison.OrdinalIgnoreCase),
                    "Reactivated ViewModel must persist changes again.");

                vm.DeactivateFloatingWindowSync();
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 0, "Final Deactivate must drop EntriesChanged to 0.");
                Assert(GetEventInvocationCount(row0, "PropertyChanged") == 0, "Final Deactivate must drop row0 to 0.");
                Assert(GetEventInvocationCount(btnA, "PropertyChanged") == 0, "Final Deactivate must drop btnA to 0.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void TestVmReplacingHidingRulesUnsubscribesOldRuleset()
    {
        var dir = CreateTempDir("SettingsVmReplaceRuleset");
        try
        {
            var (config, profileManager, service) = CreateHarness(dir);
            try
            {
                SeedButtonEntry(service, "BtnA");
                var oldRowRules = new Ruleset();
                var newRowRules = new Ruleset();
                var oldBtnRules = new Ruleset();
                var newBtnRules = new Ruleset();

                var row0 = new RowRulesetConfig { HidingRules = oldRowRules };
                var btnA = new ButtonRulesetConfig { HidingRules = oldBtnRules };
                profileManager.CurrentProfile.FloatingWindowButtonRows = [["BtnA"]];
                profileManager.CurrentProfile.FloatingWindowRowRulesets = [row0];
                profileManager.CurrentProfile.FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
                {
                    ["BtnA"] = btnA
                };

                var vm = new SystemToolsSettingsViewModel(config, service);
                vm.ActivateFloatingWindowSync();

                Assert(GetEventInvocationCount(oldRowRules, "PropertyChanged") == 1, "oldRowRules should start at 1.");
                Assert(GetEventInvocationCount(oldBtnRules, "PropertyChanged") == 1, "oldBtnRules should start at 1.");

                row0.HidingRules = newRowRules;
                btnA.HidingRules = newBtnRules;

                Assert(GetEventInvocationCount(oldRowRules, "PropertyChanged") == 0, "oldRowRules was not unsubscribed after replacement.");
                Assert(GetEventInvocationCount(newRowRules, "PropertyChanged") == 1, "newRowRules was not subscribed after replacement.");
                Assert(GetEventInvocationCount(oldBtnRules, "PropertyChanged") == 0, "oldBtnRules was not unsubscribed after replacement.");
                Assert(GetEventInvocationCount(newBtnRules, "PropertyChanged") == 1, "newBtnRules was not subscribed after replacement.");

                vm.DeactivateFloatingWindowSync();
                Assert(GetEventInvocationCount(newRowRules, "PropertyChanged") == 0, "newRowRules leaked after deactivate.");
                Assert(GetEventInvocationCount(newBtnRules, "PropertyChanged") == 0, "newBtnRules leaked after deactivate.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void TestVmStaleGenerationCannotResurrect()
    {
        var dir = CreateTempDir("SettingsVmGen");
        try
        {
            var (config, profileManager, service) = CreateHarness(dir);
            try
            {
                var row0 = new RowRulesetConfig { HidingRules = new Ruleset() };
                profileManager.CurrentProfile.FloatingWindowButtonRows = [[]];
                profileManager.CurrentProfile.FloatingWindowRowRulesets = [row0];

                var weakVm = RunStaleGenerationScenario(config, service, row0);
                Assert(GetEventInvocationCount(row0, "PropertyChanged") == 0, "Stale generation resurrected row0 subscription.");
                Assert(GetEventInvocationCount(row0.HidingRules, "PropertyChanged") == 0, "Stale generation resurrected HidingRules subscription.");
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 0, "EntriesChanged must stay 0.");
                ForceGcAndAssertCollected(weakVm, "ViewModel after stale generation check");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SystemToolsSettingsViewModel> RunStaleGenerationScenario(
        MainConfigHandler config,
        FloatingWindowService service,
        RowRulesetConfig row0)
    {
        var vm = new SystemToolsSettingsViewModel(config, service);
        vm.ActivateFloatingWindowSync();
        var staleGen = GetField<int>(vm, "_floatingSyncGeneration");

        vm.DeactivateFloatingWindowSync();
        var refreshedWhileInactive = InvokeMethod<bool>(vm, "TryRefreshFloatingTriggersForGeneration", staleGen);
        Assert(!refreshedWhileInactive, "TryRefreshFloatingTriggersForGeneration must reject stale generation when inactive.");

        // Reactivate and verify the previous generation is STILL rejected.
        vm.ActivateFloatingWindowSync();
        var refreshedWithOldGen = InvokeMethod<bool>(vm, "TryRefreshFloatingTriggersForGeneration", staleGen);
        Assert(!refreshedWithOldGen, "TryRefreshFloatingTriggersForGeneration must reject stale generation after reactivation.");
        vm.DeactivateFloatingWindowSync();

        return new WeakReference<SystemToolsSettingsViewModel>(vm);
    }

    private static void TestVmDeleteCurrentProfileFallsBackToDefault()
    {
        var dir = CreateTempDir("SettingsVmDeleteProfile");
        try
        {
            var (config, profileManager, service) = CreateHarness(dir);
            try
            {
                var defaultProfile = new FloatingWindowProfile { Name = "Default" };
                var tempProfile = new FloatingWindowProfile { Name = "Temp" };
                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "Default.json"), JsonSerializer.Serialize(defaultProfile));
                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "Temp.json"), JsonSerializer.Serialize(tempProfile));

                Assert(profileManager.SwitchProfile("Temp", saveCurrentIfExists: false), "Failed to switch to Temp profile.");
                var vm = new SystemToolsSettingsViewModel(config, service);
                vm.RefreshFloatingWindowProfiles();
                Assert(vm.CurrentFloatingWindowProfileName == "Temp", "Expected current profile Temp.");

                // Simulate ComboBox TwoWay clearing SelectedFloatingWindowProfile.
                vm.SelectedFloatingWindowProfile = null!;
                vm.RemoveFloatingWindowProfile("Temp");

                Assert(vm.CurrentFloatingWindowProfileName == "Default",
                    $"Expected fallback to Default, got {vm.CurrentFloatingWindowProfileName}.");
                Assert(vm.SelectedFloatingWindowProfile == "Default",
                    $"Expected SelectedFloatingWindowProfile = Default, got {vm.SelectedFloatingWindowProfile}.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void TestSettingsPageContractAndMainPageLifecycle()
    {
        var settingsPageTypes = typeof(SystemToolsSettingsPage).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(SettingsPageBase).IsAssignableFrom(t))
            .ToList();
        Assert(settingsPageTypes.Count >= 6, $"Expected at least 6 SettingsPageBase types, found {settingsPageTypes.Count}.");
        foreach (var type in settingsPageTypes)
        {
            Assert(!typeof(IDisposable).IsAssignableFrom(type),
                $"Settings page {type.FullName} must NOT implement IDisposable (root DI container would retain it forever).");
            Assert(!typeof(IAsyncDisposable).IsAssignableFrom(type),
                $"Settings page {type.FullName} must NOT implement IAsyncDisposable.");
        }

        var dir = CreateTempDir("MainPageLifecycle");
        try
        {
            var (config, _, service) = CreateHarness(dir);
            try
            {
                var weakPage = RunMainPageScenario(config, service);
                Assert(GetEventInvocationCount(config.Data, "RestartPropertyChanged") == 0,
                    "RestartPropertyChanged leaked after SystemToolsSettingsPage detach and suppression helpers.");
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 0,
                    "EntriesChanged should remain 0.");
                ForceGcAndAssertCollected(weakPage, "SystemToolsSettingsPage");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<SystemToolsSettingsPage> RunMainPageScenario(
        MainConfigHandler config,
        FloatingWindowService service)
    {
        var page = (SystemToolsSettingsPage)RuntimeHelpers.GetUninitializedObject(typeof(SystemToolsSettingsPage));
        var vm = new SystemToolsSettingsViewModel(config, service);
        SetField(page, "<ViewModel>k__BackingField", vm);

        InvokeMethod(page, "AttachEventListeners");
        InvokeMethod(page, "AttachEventListeners");
        Assert(GetEventInvocationCount(config.Data, "RestartPropertyChanged") == 1,
            "AttachEventListeners must be idempotent with count = 1.");

        // Suppressing restart prompt while attached must not invoke RequestRestart or duplicate subscription.
        InvokeMethod(page, "SetFaceRecognitionEnabledWithoutRestart", true);
        InvokeMethod(page, "SetWindowsHelloEnabledWithoutRestart", true);
        Assert(GetEventInvocationCount(config.Data, "RestartPropertyChanged") == 1,
            "Suppression helpers must keep RestartPropertyChanged count at 1.");

        InvokeMethod(page, "DetachEventListeners");
        InvokeMethod(page, "DetachEventListeners");
        Assert(GetEventInvocationCount(config.Data, "RestartPropertyChanged") == 0,
            "DetachEventListeners must drop RestartPropertyChanged count to 0.");

        // Calling suppression helpers AFTER detach must NEVER re-subscribe to RestartPropertyChanged.
        InvokeMethod(page, "SetFaceRecognitionEnabledWithoutRestart", false);
        InvokeMethod(page, "SetWindowsHelloEnabledWithoutRestart", false);
        Assert(GetEventInvocationCount(config.Data, "RestartPropertyChanged") == 0,
            "Suppression helpers must NOT resurrect RestartPropertyChanged after detach.");

        return new WeakReference<SystemToolsSettingsPage>(page);
    }

    private static void TestFloatingWindowEditorPageLifecycleAndCleanup()
    {
        var dir = CreateTempDir("FloatingEditorLifecycle");
        try
        {
            var (config, profileManager, service) = CreateHarness(dir);
            try
            {
                var firstProfile = new FloatingWindowProfile { Name = "First" };
                var secondProfile = new FloatingWindowProfile { Name = "Second" };
                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "First.json"), JsonSerializer.Serialize(firstProfile));
                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "Second.json"), JsonSerializer.Serialize(secondProfile));
                profileManager.SwitchProfile("First", saveCurrentIfExists: false);
                var loadedFirst = profileManager.CurrentProfile;

                var oldGlobalRules = new Ruleset();
                var newGlobalRules = new Ruleset();
                config.Data.FloatingWindowRuleset = oldGlobalRules;

                var drawerRuleset = new Ruleset();
                var groupA = new RuleGroup();
                var ruleA1 = new Rule();
                groupA.Rules.Add(ruleA1);
                var groupB = new RuleGroup();
                var ruleB1 = new Rule();
                groupB.Rules.Add(ruleB1);
                drawerRuleset.Groups.Add(groupA);
                drawerRuleset.Groups.Add(groupB);

                var baseSettingsCount = GetEventInvocationCount(config.Data, "PropertyChanged");
                var weakPage = RunFloatingEditorScenario(
                    config,
                    profileManager,
                    service,
                    loadedFirst,
                    oldGlobalRules,
                    newGlobalRules,
                    drawerRuleset,
                    groupA,
                    ruleA1,
                    groupB,
                    ruleB1,
                    baseSettingsCount);

                Assert(GetEventInvocationCount(loadedFirst, "PropertyChanged") == 0, "First profile leaked.");
                Assert(GetEventInvocationCount(profileManager.CurrentProfile, "PropertyChanged") == 0, "Second profile leaked.");
                Assert(GetEventInvocationCount(config.Data, "PropertyChanged") == baseSettingsCount, "Settings.PropertyChanged leaked.");
                Assert(GetEventInvocationCount(oldGlobalRules, "PropertyChanged") == 0, "oldGlobalRules leaked.");
                Assert(GetEventInvocationCount(newGlobalRules, "PropertyChanged") == 0, "newGlobalRules leaked.");
                Assert(GetEventInvocationCount(service, "EntriesChanged") == 0, "EntriesChanged leaked.");
                Assert(GetEventInvocationCount(drawerRuleset, "PropertyChanged") == 0, "drawerRuleset.PropertyChanged leaked.");
                Assert(GetEventInvocationCount(drawerRuleset.Groups, "CollectionChanged") == 0, "drawerRuleset.Groups leaked.");
                Assert(GetEventInvocationCount(groupA, "PropertyChanged") == 0, "Removed groupA.PropertyChanged leaked.");
                Assert(GetEventInvocationCount(groupA.Rules, "CollectionChanged") == 0, "Removed groupA.Rules leaked.");
                Assert(GetEventInvocationCount(ruleA1, "PropertyChanged") == 0, "Removed ruleA1 leaked.");
                Assert(GetEventInvocationCount(groupB, "PropertyChanged") == 0, "groupB.PropertyChanged leaked.");
                Assert(GetEventInvocationCount(groupB.Rules, "CollectionChanged") == 0, "groupB.Rules leaked.");
                Assert(GetEventInvocationCount(ruleB1, "PropertyChanged") == 0, "ruleB1 leaked.");

                ForceGcAndAssertCollected(weakPage, "FloatingWindowEditorSettingsPage");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<FloatingWindowEditorSettingsPage> RunFloatingEditorScenario(
        MainConfigHandler config,
        FloatingWindowProfileManager profileManager,
        FloatingWindowService service,
        FloatingWindowProfile loadedFirst,
        Ruleset oldGlobalRules,
        Ruleset newGlobalRules,
        Ruleset drawerRuleset,
        RuleGroup groupA,
        Rule ruleA1,
        RuleGroup groupB,
        Rule ruleB1,
        int baseSettingsCount)
    {
        var page = (FloatingWindowEditorSettingsPage)RuntimeHelpers.GetUninitializedObject(typeof(FloatingWindowEditorSettingsPage));
        var vm = new SystemToolsSettingsViewModel(config, service);
        SetField(page, "<ViewModel>k__BackingField", vm);
        SetField(page, "_rulesetPropertyListeners", new List<INotifyPropertyChanged>());
        SetField(page, "_rulesetGroupCollections", new List<INotifyCollectionChanged>());
        SetField(page, "_rulesetRuleCollections", new List<INotifyCollectionChanged>());

        InvokeMethod(page, "AttachPageEventListeners", false);
        InvokeMethod(page, "AttachPageEventListeners", false);
        Assert(GetEventInvocationCount(loadedFirst, "PropertyChanged") == 1, "Expected loadedFirst count = 1.");
        Assert(GetEventInvocationCount(config.Data, "PropertyChanged") == baseSettingsCount + 1, "Expected Settings.PropertyChanged count = base + 1.");
        Assert(GetEventInvocationCount(oldGlobalRules, "PropertyChanged") == 1, "Expected oldGlobalRules count = 1.");
        Assert(GetEventInvocationCount(vm, "ProfileChanged") == 1, "Expected vm.ProfileChanged count = 1.");
        Assert(GetEventInvocationCount(service, "EntriesChanged") == 1, "Expected EntriesChanged count = 1.");

        // Switch profile -> old profile unsubscribed, new profile subscribed.
        Assert(profileManager.SwitchProfile("Second", saveCurrentIfExists: false), "Failed to switch to Second.");
        var loadedSecond = profileManager.CurrentProfile;
        page.ReattachProfilePropertyChanged();
        Assert(GetEventInvocationCount(loadedFirst, "PropertyChanged") == 0, "loadedFirst was not unsubscribed after profile switch.");
        Assert(GetEventInvocationCount(loadedSecond, "PropertyChanged") == 1, "loadedSecond was not subscribed after profile switch.");

        // Replace global FloatingWindowRuleset -> old ruleset unsubscribed, new ruleset subscribed.
        config.Data.FloatingWindowRuleset = newGlobalRules;
        InvokeMethod(page, "OnSettingsPropertyChanged", config.Data, new PropertyChangedEventArgs(nameof(MainConfigData.FloatingWindowRuleset)));
        Assert(GetEventInvocationCount(oldGlobalRules, "PropertyChanged") == 0, "oldGlobalRules was not unsubscribed after replacement.");
        Assert(GetEventInvocationCount(newGlobalRules, "PropertyChanged") == 1, "newGlobalRules was not subscribed after replacement.");

        // Attach drawer ruleset (target Window to avoid requiring IAppHost.Host in headless smoke test),
        // remove groupA, verify groupA & ruleA1 unsubscribed immediately.
        var targetEnumType = typeof(FloatingWindowEditorSettingsPage).GetNestedType("RulesetTargetType", BindingFlags.NonPublic)!;
        SetField(page, "_currentRulesetTarget", Enum.Parse(targetEnumType, "Window"));
        InvokeMethod(page, "AttachRulesetListeners", drawerRuleset);
        Assert(GetEventInvocationCount(drawerRuleset, "PropertyChanged") == 1, "drawerRuleset count should be 1.");
        Assert(GetEventInvocationCount(groupA.Rules, "CollectionChanged") == 1, "groupA.Rules count should be 1.");
        Assert(GetEventInvocationCount(groupB.Rules, "CollectionChanged") == 1, "groupB.Rules count should be 1.");

        drawerRuleset.Groups.Remove(groupA);
        Assert(GetEventInvocationCount(groupA, "PropertyChanged") == 0, "Removed groupA.PropertyChanged was not unsubscribed.");
        Assert(GetEventInvocationCount(groupA.Rules, "CollectionChanged") == 0, "Removed groupA.Rules.CollectionChanged was not unsubscribed.");
        Assert(GetEventInvocationCount(ruleA1, "PropertyChanged") == 0, "Removed ruleA1.PropertyChanged was not unsubscribed.");
        Assert(GetEventInvocationCount(groupB, "PropertyChanged") == 1, "groupB should remain subscribed.");
        Assert(GetEventInvocationCount(groupB.Rules, "CollectionChanged") == 1, "groupB.Rules should remain subscribed.");
        Assert(GetEventInvocationCount(ruleB1, "PropertyChanged") == 1, "ruleB1 should remain subscribed.");

        // Detach -> everything drops to 0.
        InvokeMethod(page, "DetachPageEventListeners", false);
        Assert(GetEventInvocationCount(loadedSecond, "PropertyChanged") == 0, "loadedSecond should be 0 after detach.");
        Assert(GetEventInvocationCount(newGlobalRules, "PropertyChanged") == 0, "newGlobalRules should be 0 after detach.");
        Assert(GetEventInvocationCount(groupB.Rules, "CollectionChanged") == 0, "groupB.Rules should be 0 after detach.");

        // Reattach -> everything comes back to 1.
        InvokeMethod(page, "AttachPageEventListeners", false);
        Assert(GetEventInvocationCount(loadedSecond, "PropertyChanged") == 1, "loadedSecond should be 1 after reattach.");
        Assert(GetEventInvocationCount(config.Data, "PropertyChanged") == baseSettingsCount + 1, "Settings.PropertyChanged should be base + 1 after reattach.");
        Assert(GetEventInvocationCount(newGlobalRules, "PropertyChanged") == 1, "newGlobalRules should be 1 after reattach.");
        Assert(GetEventInvocationCount(vm, "ProfileChanged") == 1, "vm.ProfileChanged should be 1 after reattach.");
        Assert(GetEventInvocationCount(service, "EntriesChanged") == 1, "EntriesChanged should be 1 after reattach.");

        // Final detach.
        InvokeMethod(page, "DetachPageEventListeners", false);
        return new WeakReference<FloatingWindowEditorSettingsPage>(page);
    }
}
