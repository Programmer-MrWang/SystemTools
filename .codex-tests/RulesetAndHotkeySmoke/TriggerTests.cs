using System.Reflection;
using System.Text.Json;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using SystemTools;
using SystemTools.Rules;
using SystemTools.Services;
using SystemTools.Settings;
using SystemTools.Triggers;

namespace RulesetAndHotkeySmoke;

internal static partial class Program
{
    private static void TestIdWrap()
    {
        var left = new Avalonia.PixelRect(-1920, 0, 1920, 1080);
        var right = new Avalonia.PixelRect(0, 0, 2560, 1440);
        var crossing = new Avalonia.PixelRect(-1, 40, 430, 160);
        Assert(FloatingWindowService.BestWorkArea(crossing, [left,right]) == right,
            "One clipped pixel should not move the whole window to the adjacent screen.");
        Assert(FloatingWindowIconProvider.TryTokenToGlyph("/u110000") == null &&
            FloatingWindowIconProvider.TryTokenToGlyph("/uD800") == null &&
            FloatingWindowIconProvider.TryTokenToGlyph("/uEA37") == "\uEA37", "Unicode parsing failed.");
        var backend = new FakeHotkeyBackend();
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);
        var busy = service.RegisterHotkey(ModCtrl, VkA);
        typeof(HotkeyService).GetField("_nextHotkeyId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, 0xBFFF);
        Assert(service.RegisterHotkey(ModCtrl, VkB) == 0xBFFF, "Upper valid ID was skipped.");
        Assert(service.RegisterHotkey(ModCtrl, VkC) == 0x9001 && busy == 0x9000, "ID collision or out of range.");
    }

    private static void TestCustomTriggers()
    {
        var root = Directory.CreateTempSubdirectory("SystemTools-trigger-");
        var file = Path.Combine(root.FullName, "auto.json");
        try
        {
            var hub = new CustomTriggerHub(root.FullName, poll: false);
            var legacy = JsonSerializer.Deserialize<ActionInProgressTriggerConfig>("""{"TriggerId":"A"}""")!;
            var action = JsonSerializer.Deserialize<TriggerCustomTriggerSettings>("""{"triggerId":"A"}""")!;
            var a = 0;
            var b = 0;
            var other = 0;
            using var first = hub.Subscribe(() => legacy.TriggerId, _ => a++);
            using var second = hub.Subscribe(() => legacy.TriggerId, _ => b++);
            using var third = hub.Subscribe(() => "B", _ => other++);
            hub.Publish(action.TriggerId);
            Assert(a == 1 && b == 1 && other == 0 && !File.Exists(file), "Failed in-process fan-out.");
            File.WriteAllText(file, """{"TriggerId":"A"}""");
            hub.ReadExternal();
            hub.ReadExternal();
            Assert(a == 2 && b == 2 && other == 0 && !File.Exists(file), "External message dropped or duplicated.");
            first.Dispose();
            legacy.TriggerId = "C";
            hub.Publish("C");
            Assert(a == 2 && b == 3, "Unload or live setting update failed.");
            File.WriteAllText(file, """{"TriggerId":"unmatched"}""");
            hub.ReadExternal();
            Assert(File.Exists(file), "Unmatched event was consumed.");
            File.WriteAllText(file, "{");
            hub.ReadExternal();
            Assert(File.Exists(file), "Incomplete external write discarded.");
        }
        finally { root.Delete(true); }
    }

    private static void TestTemporaryRules()
    {
        var profile = new Profile();
        var original = Guid.NewGuid();
        var copy = Guid.NewGuid();
        profile.ClassPlans[original] = new ClassPlan();
        profile.TimeLayouts[original] = new TimeLayout();
        profile.ClassPlans[copy] = new ClassPlan { IsOverlay = true, OverlaySourceId = original, IsActivated = true };
        profile.TimeLayouts[copy] = new TimeLayout { IsOverlay = true, OverlaySourceId = original, IsActivated = true };
        Assert(!JsonSerializer.Deserialize<UsingClassPlanRuleSettings>("{}")!.IncludeTemporaryCopies &&
            !JsonSerializer.Deserialize<UsingTimeLayoutRuleSettings>("{}")!.IncludeTemporaryCopies, "Old defaults changed.");
        Assert(!Plugin.MatchesClassPlan(profile, original, false) && !Plugin.MatchesTimeLayout(profile, original, false) &&
            Plugin.MatchesClassPlan(profile, copy, false) && Plugin.MatchesTimeLayout(profile, copy, false),
            "Strict matching changed.");
        Assert(Plugin.MatchesClassPlan(profile, original, true) && Plugin.MatchesTimeLayout(profile, original, true),
            "Temporary copy not matched.");
    }

    private static async Task TestUsbAndWindowAsync()
    {
        var ready = false;
        async Task<bool> Wait(string root) { await Task.Yield(); ready = true; return true; }
        var first = await UsbDeviceTrigger.ResolveUsbVolumeKeyAsync("F:", Wait,
            _ => ready ? new(true, 6) : throw new InvalidOperationException("Classified too soon."), _ => false);
        var other = await UsbDeviceTrigger.ResolveUsbVolumeKeyAsync("G:", Wait, _ => new(true, 6), _ => false);
        var absent = await UsbDeviceTrigger.ResolveUsbVolumeKeyAsync("H:", _ => Task.FromResult(false),
            _ => throw new InvalidOperationException("Missing device classified."), _ => false);
        Assert(first == "usb-disk:6" && first == other && absent == null, "Incorrect physical disk identity.");
        Assert(MainWindowClickService.IsMainWindowAboveHit(2, 2, _ => 0) &&
            MainWindowClickService.IsMainWindowAboveHit(2, 3, h => h - 1) &&
            !MainWindowClickService.IsMainWindowAboveHit(2, 1, h => h - 1) &&
            !MainWindowClickService.IsMainWindowAboveHit(2, 1, h => h), "Z order check failed.");
    }
}
