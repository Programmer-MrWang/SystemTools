using System.Reflection;
using System.Text;
using System.Text.Json;
using ClassIsland.Core.Models.Ruleset;
using SystemTools;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;

namespace FloatingWindowRowRulesSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== SystemTools FloatingWindow Row Rules Smoke Tests ===");

        RunTest("Inactive button positions and rules survive editor refresh, row insertion and profile reload", TestInactiveButtons);
        RunTest("Empty row 0 hidden does not shift row 1 or hide floating window", TestEmptyRow0HiddenDoesNotShiftRow1);
        RunTest("Button-hidden row 0 double compression does not shift row 1", TestButtonHiddenRow0DoubleCompression);
        RunTest("Unconfigured missing button lands in original row 0 and obeys row 0 rule", TestMissingButtonLandsInOriginalRow0);
        RunTest("HasAnyVisibleButton and ResolveVisibleRows parity matrix", TestParityMatrixAndNullGuards);
        RunTest("Row shrink and profile switch clear stale hidden rows and hidden buttons", TestStaleHiddenStateClearedOnShrinkAndSwitch);
        RunTest("ViewModel removing row 0, middle row, or last row preserves exact ruleset references", TestViewModelRemoveRowsPreservesRulesets);
        RunTest("ViewModel inserting row into shorter FloatingWindowRowRulesets avoids out-of-range", TestViewModelInsertRowIntoShortProfile);
        RunTest("ViewModel RefreshFloatingTriggers replaces null row ruleset entries safely", TestViewModelRefreshReplacesNullRowRuleset);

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

    private static Type ResolverType =>
        typeof(FloatingWindowProfile).Assembly.GetType("SystemTools.ConfigHandlers.FloatingWindowRowLayoutResolver", throwOnError: true)!;

    private static HashSet<int> EvaluateHiddenRows(IReadOnlyList<RowRulesetConfig>? rowConfigs, Func<Ruleset, bool>? evaluator)
    {
        var method = ResolverType.GetMethod("EvaluateHiddenRows", BindingFlags.Public | BindingFlags.Static)!;
        return (HashSet<int>)method.Invoke(null, [rowConfigs, evaluator])!;
    }

    private static HashSet<string> EvaluateHiddenButtons(IEnumerable<string> validIds, IReadOnlyDictionary<string, ButtonRulesetConfig>? buttonConfigs, Func<Ruleset, bool>? evaluator)
    {
        var method = ResolverType.GetMethod("EvaluateHiddenButtons", BindingFlags.Public | BindingFlags.Static)!;
        return (HashSet<string>)method.Invoke(null, [validIds, buttonConfigs, evaluator])!;
    }

    private static List<(int OriginalRowIndex, List<string> Entries)> ResolveVisibleRows(
        FloatingWindowProfile profile,
        IReadOnlyList<string> validIds,
        IReadOnlyDictionary<string, string> entriesById,
        IReadOnlySet<string> hiddenButtons,
        IReadOnlySet<int> hiddenRows)
    {
        var method = ResolverType.GetMethod("ResolveVisibleRows", BindingFlags.Public | BindingFlags.Static)!.MakeGenericMethod(typeof(string));
        var raw = (System.Collections.IEnumerable)method.Invoke(null, [profile, validIds, entriesById, hiddenButtons, hiddenRows])!;
        var result = new List<(int, List<string>)>();
        foreach (var item in raw)
        {
            var itemType = item!.GetType();
            var idx = (int)itemType.GetProperty("OriginalRowIndex")!.GetValue(item)!;
            var entries = (List<string>)itemType.GetProperty("Entries")!.GetValue(item)!;
            result.Add((idx, entries));
        }
        return result;
    }

    private static bool HasAnyVisibleButton(
        FloatingWindowProfile profile,
        IReadOnlyList<string> validIds,
        IReadOnlySet<string> hiddenButtons,
        IReadOnlySet<int> hiddenRows)
    {
        var method = ResolverType.GetMethod("HasAnyVisibleButton", BindingFlags.Public | BindingFlags.Static)!;
        return (bool)method.Invoke(null, [profile, validIds, hiddenButtons, hiddenRows])!;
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

    private static (MainConfigHandler Config, FloatingWindowProfileManager ProfileManager, FloatingWindowService Service, SystemToolsSettingsViewModel Vm) CreateViewModelHarness(string dir)
    {
        var configDir = Path.Combine(dir, "config");
        var profilesDir = Path.Combine(dir, "profiles");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(profilesDir);

        var config = new MainConfigHandler(configDir);
        var profileManager = CreateProfileManager(profilesDir);
        var service = new FloatingWindowService(config, profileManager, null!);
        var vm = new SystemToolsSettingsViewModel(config, service);
        return (config, profileManager, service, vm);
    }

    private static void TestInactiveButtons()
    {
        var dir = CreateTempDir("FwMissing");
        var previous = GlobalConstants.MainConfig;
        try
        {
            var (config, manager, _, vm) = CreateViewModelHarness(dir);
            using (config)
            using (vm)
            {
                config.Data.ShowFloatingWindow = true;
                var profile = manager.CurrentProfile;
                profile.FloatingWindowButtonRows = [[], ["offline", "another"]];
                profile.FloatingWindowButtonRulesets["offline"] = new ButtonRulesetConfig { IsVisible = false };
                profile.FloatingWindowButtonRulesets["manually-hidden"] = new ButtonRulesetConfig { HideOnRule = true };
                vm.RefreshFloatingTriggers();
                vm.InsertFloatingTriggerRow(0);
                manager.SaveProfile();
                Assert(manager.SwitchProfile("dEfAuLt"), "Case-insensitive lookup failed.");
                var loaded = manager.CurrentProfile;
                Assert(config.Data.ShowFloatingWindow && loaded.Name == "Default" &&
                    loaded.FloatingWindowButtonRows[2].SequenceEqual(new[] { "offline", "another" }) &&
                    !loaded.FloatingWindowButtonRulesets["offline"].IsVisible &&
                    loaded.FloatingWindowButtonRulesets["manually-hidden"].HideOnRule, "Missing trigger lost state.");
            }
        }
        finally { GlobalConstants.MainConfig = previous; CleanupTempDir(dir); }
    }

    private static void TestEmptyRow0HiddenDoesNotShiftRow1()
    {
        var profile = new FloatingWindowProfile
        {
            FloatingWindowButtonRows = [[], ["B", "C"]],
            FloatingWindowRowRulesets =
            [
                new RowRulesetConfig { IsVisible = false },
                new RowRulesetConfig { IsVisible = true }
            ]
        };
        var validIds = new[] { "B", "C" };
        var entries = validIds.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        // Mark both B and C configured so missingIds doesn't inject them into row 0.
        profile.FloatingWindowButtonRulesets["B"] = new ButtonRulesetConfig { IsVisible = true };
        profile.FloatingWindowButtonRulesets["C"] = new ButtonRulesetConfig { IsVisible = true };

        var hiddenRows = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, _ => false);
        var hiddenButtons = EvaluateHiddenButtons(validIds, profile.FloatingWindowButtonRulesets, _ => false);
        Assert(hiddenRows.SetEquals([0]), "Expected only raw row 0 to be hidden.");

        var visibleRows = ResolveVisibleRows(profile, validIds, entries, hiddenButtons, hiddenRows);
        Assert(visibleRows.Count == 1, $"Expected 1 visible row, got {visibleRows.Count}.");
        Assert(visibleRows[0].OriginalRowIndex == 1, $"Expected OriginalRowIndex=1, got {visibleRows[0].OriginalRowIndex}.");
        Assert(visibleRows[0].Entries.SequenceEqual(["B", "C"]), "Row 1 buttons mismatch.");
        Assert(HasAnyVisibleButton(profile, validIds, hiddenButtons, hiddenRows), "HasAnyVisibleButton wrongly returned false.");

        // Same check with HideOnRule = true on row 0 instead of IsVisible = false.
        var r0 = new Ruleset();
        var r1 = new Ruleset();
        profile.FloatingWindowRowRulesets =
        [
            new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r0 },
            new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r1 }
        ];
        hiddenRows = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, r => ReferenceEquals(r, r0));
        visibleRows = ResolveVisibleRows(profile, validIds, entries, hiddenButtons, hiddenRows);
        Assert(visibleRows.Count == 1 && visibleRows[0].OriginalRowIndex == 1, "HideOnRule on empty row 0 shifted row 1.");
        Assert(HasAnyVisibleButton(profile, validIds, hiddenButtons, hiddenRows), "HasAnyVisibleButton failed for HideOnRule on empty row 0.");
    }

    private static void TestButtonHiddenRow0DoubleCompression()
    {
        var r0 = new Ruleset();
        var r1 = new Ruleset();
        var r2 = new Ruleset();
        var profile = new FloatingWindowProfile
        {
            FloatingWindowButtonRows = [["A"], ["B"], ["C"]],
            FloatingWindowRowRulesets =
            [
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r0 },
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r1 },
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r2 }
            ],
            FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
            {
                ["A"] = new ButtonRulesetConfig { IsVisible = false },
                ["B"] = new ButtonRulesetConfig { IsVisible = true },
                ["C"] = new ButtonRulesetConfig { IsVisible = true }
            }
        };

        var validIds = new[] { "A", "B", "C" };
        var entries = validIds.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        Func<Ruleset, bool> eval = r => ReferenceEquals(r, r0) || ReferenceEquals(r, r2);

        var hiddenRows = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, eval);
        var hiddenButtons = EvaluateHiddenButtons(validIds, profile.FloatingWindowButtonRulesets, eval);

        Assert(hiddenRows.SetEquals([0, 2]), "Expected raw rows 0 and 2 hidden.");
        Assert(hiddenButtons.SetEquals(["A"]), "Expected button A hidden.");

        var visibleRows = ResolveVisibleRows(profile, validIds, entries, hiddenButtons, hiddenRows);
        Assert(visibleRows.Count == 1, $"Expected only row 1 visible, got {visibleRows.Count}.");
        Assert(visibleRows[0].OriginalRowIndex == 1 && visibleRows[0].Entries.SequenceEqual(["B"]),
            "Row 1 was wrongly shifted onto row 0's hidden rule during double compression.");
        Assert(HasAnyVisibleButton(profile, validIds, hiddenButtons, hiddenRows), "HasAnyVisibleButton should be true.");
    }

    private static void TestMissingButtonLandsInOriginalRow0()
    {
        var r0 = new Ruleset();
        var r1 = new Ruleset();
        var profile = new FloatingWindowProfile
        {
            FloatingWindowButtonRows = [[], ["B"]],
            FloatingWindowRowRulesets =
            [
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r0 },
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = r1 }
            ],
            FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
            {
                ["B"] = new ButtonRulesetConfig { IsVisible = true }
            }
        };

        var validIds = new[] { "B", "NewBtn" };
        var entries = validIds.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        var hiddenButtons = EvaluateHiddenButtons(validIds, profile.FloatingWindowButtonRulesets, _ => false);

        // When row 0 rule fires: NewBtn (placed in row 0) is hidden, B (in row 1) stays visible.
        var hiddenRowsWhenR0 = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, r => ReferenceEquals(r, r0));
        var visibleWhenR0 = ResolveVisibleRows(profile, validIds, entries, hiddenButtons, hiddenRowsWhenR0);
        Assert(visibleWhenR0.Count == 1 && visibleWhenR0[0].OriginalRowIndex == 1 && visibleWhenR0[0].Entries.SequenceEqual(["B"]),
            "Expected NewBtn in original row 0 to be hidden while B in row 1 stays visible.");

        // When neither rule fires: row 0 has NewBtn, row 1 has B.
        var hiddenRowsNone = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, _ => false);
        var visibleNone = ResolveVisibleRows(profile, validIds, entries, hiddenButtons, hiddenRowsNone);
        Assert(visibleNone.Count == 2 &&
               visibleNone[0].OriginalRowIndex == 0 && visibleNone[0].Entries.SequenceEqual(["NewBtn"]) &&
               visibleNone[1].OriginalRowIndex == 1 && visibleNone[1].Entries.SequenceEqual(["B"]),
            "Expected NewBtn at original row 0 and B at original row 1.");
    }

    private static void TestParityMatrixAndNullGuards()
    {
        var allButtons = new[] { "A", "B", "C" };
        var entries = allButtons.ToDictionary(id => id, id => id, StringComparer.Ordinal);

        // Null HidingRules, null RowRulesetConfig, null row slot, and null evaluator (IRulesetService == null).
        var profile = new FloatingWindowProfile
        {
            FloatingWindowButtonRows = [null!, ["A"], ["B"]],
            FloatingWindowRowRulesets =
            [
                null!,
                new RowRulesetConfig { IsVisible = false, HideOnRule = true, HidingRules = null! },
                new RowRulesetConfig { IsVisible = true, HideOnRule = true, HidingRules = null! }
            ],
            FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
            {
                ["A"] = new ButtonRulesetConfig { IsVisible = true },
                ["B"] = new ButtonRulesetConfig { IsVisible = true },
                ["C"] = new ButtonRulesetConfig { IsVisible = false }
            }
        };

        // Even with evaluator == null, manual IsVisible = false on row 1 and button C MUST still apply.
        var hiddenRows = EvaluateHiddenRows(profile.FloatingWindowRowRulesets, null);
        var hiddenButtons = EvaluateHiddenButtons(allButtons, profile.FloatingWindowButtonRulesets, null);
        Assert(hiddenRows.SetEquals([1]), "Manual IsVisible=false on row 1 must apply when IRulesetService is null.");
        Assert(hiddenButtons.SetEquals(["C"]), "Manual IsVisible=false on button C must apply when IRulesetService is null.");

        var visible = ResolveVisibleRows(profile, allButtons, entries, hiddenButtons, hiddenRows);
        var anyVisible = HasAnyVisibleButton(profile, allButtons, hiddenButtons, hiddenRows);
        Assert(anyVisible == (visible.Count > 0), "Parity mismatch between HasAnyVisibleButton and ResolveVisibleRows.");
        Assert(visible.Count == 1 && visible[0].OriginalRowIndex == 2 && visible[0].Entries.SequenceEqual(["B"]),
            "Expected only row 2 button B visible.");

        // Exhaustive small parity matrix over 2 rows with combinations of hidden rows & buttons.
        var matrixProfile = new FloatingWindowProfile
        {
            FloatingWindowButtonRows = [[], ["A"], ["B", "C"]],
            FloatingWindowButtonRulesets = allButtons.ToDictionary(id => id, _ => new ButtonRulesetConfig())
        };
        var rowMasks = new[] { new HashSet<int>(), new HashSet<int> { 0 }, new HashSet<int> { 1 }, new HashSet<int> { 2 }, new HashSet<int> { 0, 1 }, new HashSet<int> { 1, 2 }, new HashSet<int> { 0, 1, 2 } };
        var btnMasks = new[] { new HashSet<string>(), new HashSet<string> { "A" }, new HashSet<string> { "B", "C" }, new HashSet<string> { "A", "B", "C" } };

        foreach (var rm in rowMasks)
        {
            foreach (var bm in btnMasks)
            {
                var v = ResolveVisibleRows(matrixProfile, allButtons, entries, bm, rm);
                var hasAny = HasAnyVisibleButton(matrixProfile, allButtons, bm, rm);
                Assert(hasAny == (v.Count > 0), $"Parity failure for rows=[{string.Join(",", rm)}] btns=[{string.Join(",", bm)}].");
            }
        }
    }

    private static void TestStaleHiddenStateClearedOnShrinkAndSwitch()
    {
        var dir = CreateTempDir("FwRowStale");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var (config, profileManager, service, _) = CreateViewModelHarness(dir);
            try
            {
                // Seed a 3-row profile where row 2 is manually hidden, and a 1-row profile where nothing is hidden.
                var longProfile = new FloatingWindowProfile
                {
                    Name = "Long",
                    FloatingWindowButtonRows = [["A"], ["B"], ["C"]],
                    FloatingWindowRowRulesets =
                    [
                        new RowRulesetConfig { IsVisible = true },
                        new RowRulesetConfig { IsVisible = true },
                        new RowRulesetConfig { IsVisible = false }
                    ],
                    FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>
                    {
                        ["A"] = new ButtonRulesetConfig { IsVisible = false }
                    }
                };
                var shortProfile = new FloatingWindowProfile
                {
                    Name = "Short",
                    FloatingWindowButtonRows = [["A"]],
                    FloatingWindowRowRulesets = [new RowRulesetConfig { IsVisible = true }],
                    FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>()
                };

                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "Long.json"), JsonSerializer.Serialize(longProfile));
                File.WriteAllText(Path.Combine(profileManager.ProfilesDirectory, "Short.json"), JsonSerializer.Serialize(shortProfile));

                // Inject a fake entry for button A so CheckButtonRulesetsCore evaluates button A.
                var entriesField = typeof(FloatingWindowService).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var hiddenRowsField = typeof(FloatingWindowService).GetField("_rulesetHiddenRows", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var hiddenButtonsField = typeof(FloatingWindowService).GetField("_rulesetHiddenButtons", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var checkRows = typeof(FloatingWindowService).GetMethod("CheckRowRulesetsCore", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var checkButtons = typeof(FloatingWindowService).GetMethod("CheckButtonRulesetsCore", BindingFlags.NonPublic | BindingFlags.Instance)!;

                var hiddenRows = (HashSet<int>)hiddenRowsField.GetValue(service)!;
                var hiddenButtons = (HashSet<string>)hiddenButtonsField.GetValue(service)!;

                profileManager.LoadProfile("Long");
                checkRows.Invoke(service, null);
                Assert(hiddenRows.SetEquals([2]), "Expected Long profile to hide row 2.");

                // Simulate button A having been hidden previously.
                hiddenButtons.Add("A");
                // Switch to Short profile (1 row, no button ruleset for A).
                Assert(profileManager.SwitchProfile("Short"), "SwitchProfile(Short) failed.");
                var rowsChanged = (bool)checkRows.Invoke(service, null)!;
                var buttonsChanged = (bool)checkButtons.Invoke(service, null)!;

                Assert(rowsChanged && hiddenRows.Count == 0, $"Stale hidden row indices remained after switching to Short: [{string.Join(",", hiddenRows)}]");
                Assert(buttonsChanged && hiddenButtons.Count == 0, $"Stale hidden buttons remained after switching to Short: [{string.Join(",", hiddenButtons)}]");

                // Verify shrinking rows inside the same profile clears stale hidden row 2.
                hiddenRows.Add(2);
                hiddenRows.Add(5);
                var changedOnShrink = (bool)checkRows.Invoke(service, null)!;
                Assert(changedOnShrink && hiddenRows.Count == 0, "Stale row indices >= rowConfigs.Count were not cleared.");

                _ = entriesField;
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static void TestViewModelRemoveRowsPreservesRulesets()
    {
        var dir = CreateTempDir("FwVmRemove");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var (config, profileManager, _, vm) = CreateViewModelHarness(dir);
            try
            {
                var rule0 = new RowRulesetConfig { IsVisible = false, HideOnRule = true };
                var rule1 = new RowRulesetConfig { IsVisible = true, HideOnRule = true };
                var rule2 = new RowRulesetConfig { IsVisible = true, HideOnRule = false };

                var row0 = new FloatingTriggerRow { RowIndex = 1, RowRuleset = rule0 };
                var row1 = new FloatingTriggerRow { RowIndex = 2, RowRuleset = rule1 };
                var row2 = new FloatingTriggerRow { RowIndex = 3, RowRuleset = rule2 };

                // Delete row 0 -> remaining MUST be exact [rule1, rule2].
                vm.FloatingTriggerRows.Clear();
                vm.FloatingTriggerRows.Add(row0);
                vm.FloatingTriggerRows.Add(row1);
                vm.FloatingTriggerRows.Add(row2);
                vm.PersistFloatingTriggerRows(updateWindow: false, forceSave: false);

                Assert(vm.RemoveFloatingTriggerRow(row0), "RemoveFloatingTriggerRow(row0) failed.");
                var after0 = profileManager.CurrentProfile.FloatingWindowRowRulesets;
                Assert(after0.Count == 2 && ReferenceEquals(after0[0], rule1) && ReferenceEquals(after0[1], rule2),
                    "Deleting row 0 did not preserve [rule1, rule2] references.");

                // Delete middle row -> remaining MUST be exact [rule0, rule2].
                vm.FloatingTriggerRows.Clear();
                vm.FloatingTriggerRows.Add(row0);
                vm.FloatingTriggerRows.Add(row1);
                vm.FloatingTriggerRows.Add(row2);
                vm.PersistFloatingTriggerRows(updateWindow: false, forceSave: false);

                Assert(vm.RemoveFloatingTriggerRow(row1), "RemoveFloatingTriggerRow(row1) failed.");
                var after1 = profileManager.CurrentProfile.FloatingWindowRowRulesets;
                Assert(after1.Count == 2 && ReferenceEquals(after1[0], rule0) && ReferenceEquals(after1[1], rule2),
                    "Deleting middle row did not preserve [rule0, rule2] references.");

                // Delete last row -> remaining MUST be exact [rule0, rule1].
                vm.FloatingTriggerRows.Clear();
                vm.FloatingTriggerRows.Add(row0);
                vm.FloatingTriggerRows.Add(row1);
                vm.FloatingTriggerRows.Add(row2);
                vm.PersistFloatingTriggerRows(updateWindow: false, forceSave: false);

                Assert(vm.RemoveFloatingTriggerRow(row2), "RemoveFloatingTriggerRow(row2) failed.");
                var after2 = profileManager.CurrentProfile.FloatingWindowRowRulesets;
                Assert(after2.Count == 2 && ReferenceEquals(after2[0], rule0) && ReferenceEquals(after2[1], rule1),
                    "Deleting last row did not preserve [rule0, rule1] references.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static void TestViewModelInsertRowIntoShortProfile()
    {
        var dir = CreateTempDir("FwVmInsert");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var (config, profileManager, _, vm) = CreateViewModelHarness(dir);
            try
            {
                var rule0 = new RowRulesetConfig { IsVisible = false };
                var rule1 = new RowRulesetConfig { IsVisible = true };
                var profile = profileManager.CurrentProfile;
                // Intentionally leave profile.FloatingWindowRowRulesets empty (shorter than 2 rows).
                profile.FloatingWindowRowRulesets = [];

                vm.FloatingTriggerRows.Add(new FloatingTriggerRow { RowIndex = 1, RowRuleset = rule0 });
                vm.FloatingTriggerRows.Add(new FloatingTriggerRow { RowIndex = 2, RowRuleset = rule1 });

                // Previously this threw ArgumentOutOfRangeException on rowRulesets.Insert(2, ...).
                vm.InsertFloatingTriggerRow(2);

                var persisted = profile.FloatingWindowRowRulesets;
                Assert(persisted.Count == 3, $"Expected 3 row rulesets after insert, got {persisted.Count}.");
                Assert(ReferenceEquals(persisted[0], rule0), "Row 0 ruleset shifted on insert.");
                Assert(ReferenceEquals(persisted[1], rule1), "Row 1 ruleset shifted on insert.");
                Assert(persisted[2] != null && !ReferenceEquals(persisted[2], rule0) && !ReferenceEquals(persisted[2], rule1),
                    "Inserted row 2 did not get its own new RowRulesetConfig.");

                // Also test AddFloatingTriggerRow keeps alignment.
                vm.AddFloatingTriggerRow();
                Assert(profile.FloatingWindowRowRulesets.Count == 4, "AddFloatingTriggerRow did not persist 4th row ruleset.");
                Assert(ReferenceEquals(profile.FloatingWindowRowRulesets[0], rule0) && ReferenceEquals(profile.FloatingWindowRowRulesets[1], rule1),
                    "AddFloatingTriggerRow shifted earlier row rulesets.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static void TestViewModelRefreshReplacesNullRowRuleset()
    {
        var dir = CreateTempDir("FwVmNull");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var (config, profileManager, _, vm) = CreateViewModelHarness(dir);
            try
            {
                var profile = profileManager.CurrentProfile;
                profile.FloatingWindowButtonRows = [[]];
                profile.FloatingWindowRowRulesets = [null!];

                vm.RefreshFloatingTriggers();

                Assert(profile.FloatingWindowRowRulesets.Count == 1 && profile.FloatingWindowRowRulesets[0] != null,
                    "RefreshFloatingTriggers did not replace null row ruleset.");
                Assert(vm.FloatingTriggerRows.Count == 1 && vm.FloatingTriggerRows[0].RowRuleset != null,
                    "ViewModel FloatingTriggerRows[0].RowRuleset was null.");
            }
            finally
            {
                config.Dispose();
            }
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }
}
