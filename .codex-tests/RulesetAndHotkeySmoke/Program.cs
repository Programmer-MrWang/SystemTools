using Avalonia.Input;
using ClassIsland.Core.Abstractions.Automation;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using SystemTools.Controls;
using SystemTools.Services;
using SystemTools.Triggers;

namespace RulesetAndHotkeySmoke;

internal static partial class Program
{
    private const int ModAlt = 0x0001;
    private const int ModCtrl = 0x0002;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint VkA = 0x41;
    private const uint VkB = 0x42;
    private const uint VkC = 0x43;
    private const uint VkS = 0x53;
    private const uint VkF9 = 0x78;

    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== SystemTools Ruleset & Hotkey Smoke Tests ===");

        await RunAsyncTest("A hung media query times out, retries automatically and ignores late results", TestMediaTimeout);
        RunTest("Hotkey allocation wraps and skips in-use IDs", TestIdWrap);
        RunTest("Old trigger settings fan out to every matching subscriber and read auto.json once", TestCustomTriggers);
        RunTest("Temporary profile copies only match on opt-in", TestTemporaryRules);
        await RunAsyncTest("USB detection waits for readiness and window hits honor Z order", TestUsbAndWindowAsync);
        await RunAsyncTest("BUG1: Media monitor returns immediately while async init is blocked and notifies on completion",
            TestMediaNonBlockingInitAndNotify);
        await RunAsyncTest("BUG1: Media monitor deduplicates unchanged notifications and coalesces rapid events",
            TestMediaDeduplicationAndCoalescing);
        await RunAsyncTest("BUG1: Media monitor resets true to false on error, cools down, and heals after cooldown",
            TestMediaErrorResetCooldownAndRecovery);
        await RunAsyncTest("BUG1: Media monitor concurrent reads/events stay safe and Dispose stops notifications",
            TestMediaConcurrencyAndDispose);

        RunTest("BUG2: HotkeyTrigger handles Win32 1409 without throwing and does not block subsequent triggers",
            TestHotkeyConflictNoThrowAndContinues);
        RunTest("BUG2: Atomic SetHotkey switches Alt+S to Ctrl+A with zero intermediate Ctrl+S registration",
            TestHotkeyAtomicSwitchEliminatesIntermediateConflict);
        RunTest("BUG2: Re-recording same hotkey after conflict clears retries and vk=0 never hijacks F9",
            TestHotkeyRetryAndZeroVkRejected);

        RunTest("BUG3: Nested suspend/resume ref-count prevents wiping hotkeys and guards against extra resume",
            TestHotkeyNestedSuspendResumeAndUnderflow);
        RunTest("BUG3: Unregister during suspend prevents zombie hotkey resurrection on resume",
            TestHotkeyUnregisterDuringSuspendNoZombie);
        RunTest("BUG3: Register during suspend defers OS call and resume registers cleanly",
            TestHotkeyRegisterDuringSuspendDeferred);
        RunTest("BUG3: Resume failure notifies trigger and reuse re-checks OS instead of faking success",
            TestHotkeyResumeFailureAndReuseRetry);
        RunTest("BUG3: HotkeyPressed is suppressed while suspended and Dispose is idempotent",
            TestHotkeyPressedSuppressedDuringSuspendAndDisposeIdempotent);
        RunTest("BUG3: HotkeyRecorderControl key mapping covers OEM/F13-F24 and rejects unmapped keys",
            TestHotkeyRecorderKeyMapping);
        RunTest("BUG3: HotkeyService RegisterHotkey throws Win32Exception on failure and Display formats new keys",
            TestHotkeyServiceLegacyThrowAndDisplay);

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

    private static async Task RunAsyncTest(string name, Func<Task> test)
    {
        try
        {
            await test();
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

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"Condition was not met within {timeoutMs}ms.");
    }

    private static void SetTriggerSettings(TriggerBase trigger, object settings)
    {
        var prop = typeof(TriggerBase).GetProperty("SettingsInternal",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        prop.SetValue(trigger, settings);
    }

    private static void SubscribeTrigger(TriggerBase trigger, Action onTriggered)
    {
        var ev = typeof(TriggerBase).GetEvent("Triggered", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var addMethod = ev.GetAddMethod(nonPublic: true)!;
        EventHandler handler = (_, _) => onTriggered();
        addMethod.Invoke(trigger, [handler]);
    }

    private static async Task TestMediaTimeout()
    {
        var a = new object();
        var b = new object();
        Assert(!WindowsSmtcMediaPlaybackBackend.SameSessions<object>([a], [b]) &&
            WindowsSmtcMediaPlaybackBackend.SameSessions<object>([a,b], [b,a]), "Session identity comparison failed.");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeMediaBackend { NextPlaying = true, QueryGate = pending };
        var changes = 0;
        using var monitor = new MediaPlaybackMonitorService(backend, () => Interlocked.Increment(ref changes),
            refreshThrottle: TimeSpan.FromHours(1), retryCooldown: TimeSpan.FromMilliseconds(150),
            requestTimeout: TimeSpan.FromMilliseconds(120));
        try
        {
            monitor.Start();
            await WaitUntilAsync(() => backend.EnteredQueryCount == 1);
            await WaitUntilAsync(() => backend.ResetCount > 0);
            backend.QueryGate = null;
            await WaitUntilAsync(() => Volatile.Read(ref changes) == 1);
            Assert(backend.InitCount == 2 && monitor.IsMediaPlaying(), "No single-flight automatic recovery.");
            backend.NextPlaying = false;
            pending.TrySetResult();
            await Task.Delay(50);
            Assert(monitor.IsMediaPlaying() && Volatile.Read(ref changes) == 1, "Stale query overwrote the new result.");
        }
        finally { pending.TrySetResult(); }
    }

    private static async Task TestMediaNonBlockingInitAndNotify()
    {
        var backend = new FakeMediaBackend();
        var initGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.InitGate = initGate;
        backend.NextPlaying = true;

        var notifyCount = 0;
        using var monitor = new MediaPlaybackMonitorService(
            backend,
            () => Interlocked.Increment(ref notifyCount),
            refreshThrottle: TimeSpan.FromSeconds(10),
            retryCooldown: TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        var initial = monitor.IsMediaPlaying();
        sw.Stop();

        Assert(!initial, "Initial uninitialized snapshot must be false.");
        Assert(sw.ElapsedMilliseconds < 200, $"IsMediaPlaying must not block while init hangs; took {sw.ElapsedMilliseconds}ms.");
        Assert(Volatile.Read(ref notifyCount) == 0, "No notification before init completes.");

        initGate.SetResult();
        await WaitUntilAsync(() => Volatile.Read(ref notifyCount) == 1 && monitor.IsMediaPlaying());

        Assert(monitor.IsMediaPlaying(), "IsMediaPlaying must become true after backend completes.");
        Assert(Volatile.Read(ref notifyCount) == 1, $"Expected exactly 1 flip notification, got {notifyCount}.");
    }

    private static async Task TestMediaDeduplicationAndCoalescing()
    {
        var backend = new FakeMediaBackend { NextPlaying = true };
        var notifyCount = 0;
        using var monitor = new MediaPlaybackMonitorService(
            backend,
            () => Interlocked.Increment(ref notifyCount),
            refreshThrottle: TimeSpan.FromHours(1),
            retryCooldown: TimeSpan.FromSeconds(5));

        monitor.Start();
        await WaitUntilAsync(() => monitor.IsMediaPlaying() && Volatile.Read(ref notifyCount) == 1);

        // Unchanged state hints must not notify again.
        backend.RaiseHint(resync: false);
        await WaitUntilAsync(() => backend.QueryCount >= 2);
        backend.RaiseHint(resync: true);
        await WaitUntilAsync(() => backend.QueryCount >= 3);
        Assert(Volatile.Read(ref notifyCount) == 1, $"Unchanged playing hints must not emit extra notifications (got {notifyCount}).");

        // Block query loop, push multiple rapid hints with changing states, then release.
        var queryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.QueryGate = queryGate;
        var beforeRapid = backend.QueryCount;
        backend.RaiseHint(resync: false);
        await WaitUntilAsync(() => backend.EnteredQueryCount > 0);

        backend.NextPlaying = false;
        backend.RaiseHint(resync: false);
        backend.NextPlaying = true;
        backend.RaiseHint(resync: true);
        backend.NextPlaying = false;
        backend.RaiseHint(resync: false);

        backend.QueryGate = null;
        queryGate.SetResult();

        await WaitUntilAsync(() => !monitor.IsMediaPlaying() && Volatile.Read(ref notifyCount) == 2);
        Assert(backend.QueryCount <= beforeRapid + 3,
            $"Rapid hints should coalesce instead of spawning unbounded queries (before={beforeRapid}, after={backend.QueryCount}).");
    }

    private static async Task TestMediaErrorResetCooldownAndRecovery()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var backend = new FakeMediaBackend { NextPlaying = true };
        var notifyCount = 0;

        using var monitor = new MediaPlaybackMonitorService(
            backend,
            () => Interlocked.Increment(ref notifyCount),
            utcNowProvider: () => now,
            refreshThrottle: TimeSpan.FromSeconds(1),
            retryCooldown: TimeSpan.FromSeconds(5));

        monitor.Start();
        await WaitUntilAsync(() => monitor.IsMediaPlaying() && Volatile.Read(ref notifyCount) == 1);

        // Trigger manager-level error -> must reset cached true to false immediately and notify.
        backend.ThrowOnQuery = true;
        backend.RaiseHint(resync: false);
        await WaitUntilAsync(() => !monitor.IsMediaPlaying() && Volatile.Read(ref notifyCount) == 2);
        Assert(backend.ResetCount == 1, $"Expected Reset() to be called once on error, got {backend.ResetCount}.");

        // During cooldown window, hints and reads must not retry backend init.
        var initCountAtFailure = backend.InitCount;
        backend.ThrowOnQuery = false;
        backend.NextPlaying = true;
        now = now.AddSeconds(2);
        Assert(!monitor.IsMediaPlaying(), "Must remain false during cooldown.");
        backend.RaiseHint(resync: true);
        await Task.Delay(50);
        Assert(backend.InitCount == initCountAtFailure, "Must not re-init backend before cooldown expires.");

        // Advance past cooldown -> next poll must recover to true.
        now = now.AddSeconds(4);
        Assert(!monitor.IsMediaPlaying(), "Read triggers async recovery and still returns current false snapshot.");
        await WaitUntilAsync(() => monitor.IsMediaPlaying() && Volatile.Read(ref notifyCount) == 3);
        Assert(backend.InitCount == initCountAtFailure + 1, "Expected backend re-initialization after cooldown.");
    }

    private static async Task TestMediaConcurrencyAndDispose()
    {
        var backend = new FakeMediaBackend { NextPlaying = false };
        var notifyCount = 0;
        var monitor = new MediaPlaybackMonitorService(
            backend,
            () => Interlocked.Increment(ref notifyCount),
            refreshThrottle: TimeSpan.FromMilliseconds(5),
            retryCooldown: TimeSpan.FromMilliseconds(50));

        using var stopCts = new CancellationTokenSource();
        var readerTasks = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            _ = readerIndex;
            while (!stopCts.IsCancellationRequested)
            {
                _ = monitor.IsMediaPlaying();
            }
        })).ToArray();

        for (var i = 0; i < 40; i++)
        {
            backend.NextPlaying = (i % 2) == 0;
            backend.RaiseHint(resync: (i % 5) == 0);
            await Task.Delay(2);
        }

        stopCts.Cancel();
        await Task.WhenAll(readerTasks);

        monitor.Dispose();
        var countAfterDispose = Volatile.Read(ref notifyCount);
        backend.NextPlaying = !backend.NextPlaying;
        backend.RaiseHint(resync: true);
        await Task.Delay(50);

        Assert(!monitor.IsMediaPlaying(), "Disposed monitor must return false.");
        Assert(Volatile.Read(ref notifyCount) == countAfterDispose, "Disposed monitor must not emit notifications.");
        Assert(backend.DisposeCount == 1, "Disposed monitor must dispose backend once.");
        monitor.Dispose(); // idempotent
        Assert(backend.DisposeCount == 1, "Repeated Dispose must be idempotent.");
    }

    private static void TestHotkeyConflictNoThrowAndContinues()
    {
        var backend = new FakeHotkeyBackend();
        backend.ConflictKeys.Add((ModCtrl, VkA));
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var trigger1 = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var cfg1 = new HotkeyTriggerConfig { ModifierKeys = ModCtrl, VirtualKey = VkA, HotkeyDisplay = "Ctrl+A" };
        SetTriggerSettings(trigger1, cfg1);

        var trigger2 = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var cfg2 = new HotkeyTriggerConfig { ModifierKeys = ModAlt, VirtualKey = VkB, HotkeyDisplay = "Alt+B" };
        SetTriggerSettings(trigger2, cfg2);
        var trigger2Fired = 0;
        SubscribeTrigger(trigger2, () => trigger2Fired++);

        // Must not throw even though Ctrl+A conflicts with 1409.
        trigger1.Loaded();
        trigger2.Loaded();

        Assert(cfg1.IsRegistrationFailed, "Conflicted trigger must set IsRegistrationFailed = true.");
        Assert(cfg1.RegistrationError?.Contains("1409", StringComparison.Ordinal) == true,
            $"Expected error text to include 1409, got '{cfg1.RegistrationError}'.");
        Assert(!cfg2.IsRegistrationFailed, "Second trigger must register cleanly.");

        var id2 = backend.FindId(ModAlt, VkB);
        Assert(id2 >= 0, "Alt+B must be registered in backend.");
        backend.SimulatePress(id2);
        Assert(trigger2Fired == 1, "Second trigger must still fire normally.");

        trigger1.UnLoaded();
        trigger2.UnLoaded();
        Assert(!cfg1.IsRegistrationFailed, "UnLoaded must clear stale registration failure state.");
    }

    private static void TestHotkeyAtomicSwitchEliminatesIntermediateConflict()
    {
        var backend = new FakeHotkeyBackend();
        backend.ConflictKeys.Add((ModCtrl, VkS)); // intermediate combo Alt+S -> Ctrl+S -> Ctrl+A!
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var trigger = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var cfg = new HotkeyTriggerConfig { ModifierKeys = ModAlt, VirtualKey = VkS, HotkeyDisplay = "Alt+S" };
        SetTriggerSettings(trigger, cfg);
        trigger.Loaded();

        backend.RegisterAttempts.Clear();
        cfg.SetHotkey(ModCtrl, VkA, "Ctrl+A", forceNotify: true);

        Assert(!backend.RegisterAttempts.Contains((ModCtrl, VkS)),
            "Atomic SetHotkey must never attempt to register intermediate Ctrl+S.");
        Assert(backend.RegisterAttempts.Count(x => x == (ModCtrl, VkA)) == 1,
            "Atomic SetHotkey must register final Ctrl+A exactly once.");
        Assert(!cfg.IsRegistrationFailed, "Atomic switch to Ctrl+A must succeed without error.");
        Assert(!service.IsHotkeyRegistered(ModAlt, VkS), "Old Alt+S must be unregistered.");
        Assert(service.IsHotkeyRegistered(ModCtrl, VkA), "New Ctrl+A must be registered.");

        trigger.UnLoaded();
    }

    private static void TestHotkeyRetryAndZeroVkRejected()
    {
        var backend = new FakeHotkeyBackend();
        backend.ConflictKeys.Add((ModCtrl, VkA));
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var trigger = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var cfg = new HotkeyTriggerConfig { ModifierKeys = ModCtrl, VirtualKey = VkA, HotkeyDisplay = "Ctrl+A" };
        SetTriggerSettings(trigger, cfg);
        trigger.Loaded();
        Assert(cfg.IsRegistrationFailed, "Initial conflicted Ctrl+A must fail.");

        // User closes conflicting app and re-records the exact same Ctrl+A.
        backend.ConflictKeys.Remove((ModCtrl, VkA));
        cfg.SetHotkey(ModCtrl, VkA, "Ctrl+A", forceNotify: true);
        Assert(!cfg.IsRegistrationFailed, "Re-recording same hotkey after conflict clears must succeed.");
        Assert(service.IsHotkeyRegistered(ModCtrl, VkA), "Ctrl+A must now be registered.");
        trigger.UnLoaded();

        // Zero VirtualKey must be rejected and must NOT silently hijack F9 (0x78).
        backend.RegisterAttempts.Clear();
        var zeroTrigger = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var zeroCfg = new HotkeyTriggerConfig { ModifierKeys = 0, VirtualKey = 0, HotkeyDisplay = "" };
        SetTriggerSettings(zeroTrigger, zeroCfg);
        zeroTrigger.Loaded();

        Assert(zeroCfg.IsRegistrationFailed, "vk=0 must mark registration failed.");
        Assert(!backend.RegisterAttempts.Any(x => x.Vk == VkF9), "vk=0 must never hijack global F9 (0x78).");
        zeroTrigger.UnLoaded();
    }

    private static void TestHotkeyNestedSuspendResumeAndUnderflow()
    {
        var backend = new FakeHotkeyBackend();
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var idA = service.TryRegisterHotkey(ModCtrl, VkA).HotkeyId;
        var idB = service.TryRegisterHotkey(ModAlt, VkB).HotkeyId;
        Assert(idA >= 0 && idB >= 0, "Initial registrations must succeed.");
        Assert(backend.ActiveIds.Count == 2, "Backend should have 2 active hotkeys.");

        // Two recorders opened back-to-back.
        service.SuspendAllHotkeys();
        Assert(service.IsSuspended, "Service must be suspended after 1st suspend.");
        Assert(backend.ActiveIds.Count == 0, "Backend must unregister all hotkeys on 0->1 suspend.");

        service.SuspendAllHotkeys();
        Assert(service.IsSuspended, "Service must remain suspended after 2nd suspend.");
        Assert(backend.ActiveIds.Count == 0, "2nd suspend must not re-unregister or wipe table.");

        // First recorder closes -> still suspended (count 2->1).
        service.ResumeAllHotkeys();
        Assert(service.IsSuspended, "Service must remain suspended when count drops 2->1.");
        Assert(backend.ActiveIds.Count == 0, "Must not re-register hotkeys until count reaches 0.");

        // Second recorder closes -> restored (count 1->0).
        service.ResumeAllHotkeys();
        Assert(!service.IsSuspended, "Service must resume when count drops 1->0.");
        Assert(backend.ActiveIds.SetEquals([idA, idB]), "All hotkeys must be restored after nested resume.");

        // Extra resume must not underflow counter.
        service.ResumeAllHotkeys();
        Assert(!service.IsSuspended, "Extra resume must keep service active.");
        service.SuspendAllHotkeys();
        Assert(service.IsSuspended && backend.ActiveIds.Count == 0,
            "Suspend after extra resume must immediately suspend (counter must not have gone negative).");
        service.ResumeAllHotkeys();
        Assert(backend.ActiveIds.SetEquals([idA, idB]), "Hotkeys must restore cleanly.");
    }

    private static void TestHotkeyUnregisterDuringSuspendNoZombie()
    {
        var backend = new FakeHotkeyBackend();
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var idA = service.TryRegisterHotkey(ModCtrl, VkA).HotkeyId;
        var idB = service.TryRegisterHotkey(ModAlt, VkB).HotkeyId;

        service.SuspendAllHotkeys();
        service.UnregisterHotkey(idB);
        service.ResumeAllHotkeys();

        Assert(backend.ActiveIds.SetEquals([idA]), "Unregistered hotkey B must not resurrect as a zombie.");
        Assert(!service.IsHotkeyRegistered(ModAlt, VkB), "Hotkey B must not be reported registered.");
        Assert(service.IsHotkeyRegistered(ModCtrl, VkA), "Hotkey A must remain registered.");
    }

    private static void TestHotkeyRegisterDuringSuspendDeferred()
    {
        var backend = new FakeHotkeyBackend();
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        service.SuspendAllHotkeys();
        var deferred = service.TryRegisterHotkey(ModCtrl, VkC);
        Assert(deferred.Succeeded && deferred.DeferredWhileSuspended,
            "Registering during suspend must succeed with DeferredWhileSuspended=true.");
        Assert(backend.ActiveIds.Count == 0, "Registering during suspend must not penetrate OS state.");

        service.ResumeAllHotkeys();
        Assert(backend.ActiveIds.SetEquals([deferred.HotkeyId]), "Deferred hotkey must register on resume.");
        Assert(service.IsHotkeyRegistered(ModCtrl, VkC), "Deferred hotkey must report registered after resume.");
    }

    private static void TestHotkeyResumeFailureAndReuseRetry()
    {
        var backend = new FakeHotkeyBackend();
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var trigger1 = new HotkeyTrigger(NullLogger<HotkeyTrigger>.Instance, service);
        var cfg1 = new HotkeyTriggerConfig { ModifierKeys = ModCtrl, VirtualKey = VkA, HotkeyDisplay = "Ctrl+A" };
        SetTriggerSettings(trigger1, cfg1);
        trigger1.Loaded();

        var stateChanges = new List<HotkeyRegistrationStateChangedEventArgs>();
        service.HotkeyRegistrationStateChanged += (_, e) => stateChanges.Add(e);

        service.SuspendAllHotkeys();
        backend.ConflictKeys.Add((ModCtrl, VkA)); // external app stole Ctrl+A while recording
        service.ResumeAllHotkeys();

        Assert(cfg1.IsRegistrationFailed, "Trigger must reflect resume registration failure.");
        Assert(stateChanges.Count == 1 && !stateChanges[0].Succeeded && stateChanges[0].Win32Error == ErrorHotkeyAlreadyRegistered,
            "HotkeyRegistrationStateChanged must report resume conflict (1409).");

        // Second caller tries to reuse Ctrl+A while still stolen -> MUST fail, not fake RefCount++.
        var reuseFail = service.TryRegisterHotkey(ModCtrl, VkA);
        Assert(!reuseFail.Succeeded && reuseFail.Win32Error == ErrorHotkeyAlreadyRegistered,
            "Reusing a failed entry while OS still rejects it must return failure.");

        // External app releases Ctrl+A -> second caller retries and recovers both!
        backend.ConflictKeys.Remove((ModCtrl, VkA));
        var reuseOk = service.TryRegisterHotkey(ModCtrl, VkA);
        Assert(reuseOk.Succeeded, "Reusing failed entry after conflict clears must re-register and succeed.");
        Assert(!cfg1.IsRegistrationFailed, "Trigger 1 error state must clear when shared hotkey recovers.");

        service.UnregisterHotkey(reuseOk.HotkeyId);
        Assert(service.IsHotkeyRegistered(ModCtrl, VkA), "RefCount must stay 1 for trigger 1 after second caller releases.");
        trigger1.UnLoaded();
        Assert(!service.IsHotkeyRegistered(ModCtrl, VkA), "Hotkey must unregister when trigger 1 unloads.");
    }

    private static void TestHotkeyPressedSuppressedDuringSuspendAndDisposeIdempotent()
    {
        var backend = new FakeHotkeyBackend();
        var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var idA = service.TryRegisterHotkey(ModCtrl, VkA).HotkeyId;
        var pressed = 0;
        service.HotkeyPressed += (_, _) => pressed++;

        service.SuspendAllHotkeys();
        backend.SimulatePress(idA);
        Assert(pressed == 0, "HotkeyPressed must be suppressed while suspended.");

        service.ResumeAllHotkeys();
        backend.SimulatePress(idA);
        Assert(pressed == 1, "HotkeyPressed must fire after resume.");

        service.Dispose();
        Assert(backend.ActiveIds.Count == 0 && backend.DisposeCount == 1, "Dispose must unregister all hotkeys and dispose backend.");
        Assert(!service.TryRegisterHotkey(ModAlt, VkB).Succeeded, "TryRegisterHotkey after Dispose must fail cleanly.");
        service.Dispose();
        Assert(backend.DisposeCount == 1, "Dispose must be idempotent.");
    }

    private static void TestHotkeyRecorderKeyMapping()
    {
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemSemicolon) == 0xBA, "OemSemicolon must map to 0xBA.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemPlus) == 0xBB, "OemPlus must map to 0xBB.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemComma) == 0xBC, "OemComma must map to 0xBC.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemMinus) == 0xBD, "OemMinus must map to 0xBD.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemPeriod) == 0xBE, "OemPeriod must map to 0xBE.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemQuestion) == 0xBF, "OemQuestion must map to 0xBF.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemTilde) == 0xC0, "OemTilde must map to 0xC0.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemOpenBrackets) == 0xDB, "OemOpenBrackets must map to 0xDB.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemPipe) == 0xDC, "OemPipe must map to 0xDC.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemCloseBrackets) == 0xDD, "OemCloseBrackets must map to 0xDD.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.OemQuotes) == 0xDE, "OemQuotes must map to 0xDE.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.F13) == 0x7C, "F13 must map to 0x7C.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.F24) == 0x87, "F24 must map to 0x87.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.PrintScreen) == 0x2C, "PrintScreen must map to 0x2C.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.Pause) == 0x13, "Pause must map to 0x13.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.Scroll) == 0x91, "Scroll must map to 0x91.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.Multiply) == 0x6A, "Multiply must map to 0x6A.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.Divide) == 0x6F, "Divide must map to 0x6F.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.None) == 0, "Unmapped key must return 0.");
        Assert(HotkeyRecorderControl.AvaloniaKeyToVirtualKey(Key.VolumeMute) == 0, "Unmapped media key must return 0.");
    }

    private static void TestHotkeyServiceLegacyThrowAndDisplay()
    {
        var backend = new FakeHotkeyBackend();
        backend.ConflictKeys.Add((ModCtrl, VkA));
        using var service = new HotkeyService(NullLogger<HotkeyService>.Instance, backend);

        var threw = false;
        try
        {
            service.RegisterHotkey(ModCtrl, VkA);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            threw = ex.NativeErrorCode == ErrorHotkeyAlreadyRegistered;
        }

        Assert(threw, "Legacy RegisterHotkey must still throw Win32Exception(1409) on conflict.");
        Assert(service.GetHotkeyDisplay(ModCtrl, 0xBA) == "Ctrl+;", "Display for 0xBA must be Ctrl+;.");
        Assert(service.GetHotkeyDisplay(0, 0x7C) == "F13", "Display for 0x7C must be F13.");
        Assert(service.GetHotkeyDisplay(0, 0x2C) == "PrintScreen", "Display for 0x2C must be PrintScreen.");
        Assert(service.GetHotkeyDisplay(0, 0x6F) == "Num/", "Display for 0x6F must be Num/.");
    }

    private sealed class FakeMediaBackend : IMediaPlaybackBackend
    {
        private int _queryCount;
        private int _enteredQueryCount;
        private int _initCount;
        private int _resetCount;
        private int _disposeCount;

        public event EventHandler<bool>? StateHintChanged;

        public TaskCompletionSource? InitGate { get; set; }
        public TaskCompletionSource? QueryGate { get; set; }
        public bool NextPlaying { get; set; }
        public bool ThrowOnQuery { get; set; }

        public int QueryCount => Volatile.Read(ref _queryCount);
        public int EnteredQueryCount => Volatile.Read(ref _enteredQueryCount);
        public int InitCount => Volatile.Read(ref _initCount);
        public int ResetCount => Volatile.Read(ref _resetCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _initCount);
            if (InitGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public bool QueryIsPlaying(bool resyncSessions)
        {
            Interlocked.Increment(ref _enteredQueryCount);
            if (QueryGate is { } gate)
            {
                gate.Task.GetAwaiter().GetResult();
            }

            Interlocked.Increment(ref _queryCount);
            if (ThrowOnQuery)
            {
                throw new InvalidOperationException("Simulated SMTC broker disconnection.");
            }

            return NextPlaying;
        }

        public void Reset() => Interlocked.Increment(ref _resetCount);

        public void Dispose() => Interlocked.Increment(ref _disposeCount);

        public void RaiseHint(bool resync) => StateHintChanged?.Invoke(this, resync);
    }

    private sealed class FakeHotkeyBackend : IHotkeyPlatformBackend
    {
        private readonly Dictionary<int, (int Mod, uint Vk)> _active = new();

        public event EventHandler<int>? HotkeyPressed;

        public HashSet<(int Mod, uint Vk)> ConflictKeys { get; } = [];
        public List<(int Mod, uint Vk)> RegisterAttempts { get; } = [];
        public HashSet<int> ActiveIds => [.. _active.Keys];
        public int DisposeCount { get; private set; }

        public bool TryRegister(int hotkeyId, int modifierKeys, uint virtualKey, out int win32Error)
        {
            RegisterAttempts.Add((modifierKeys, virtualKey));
            if (ConflictKeys.Contains((modifierKeys, virtualKey)))
            {
                win32Error = ErrorHotkeyAlreadyRegistered;
                return false;
            }

            _active[hotkeyId] = (modifierKeys, virtualKey);
            win32Error = 0;
            return true;
        }

        public bool Unregister(int hotkeyId) => _active.Remove(hotkeyId);

        public int FindId(int mod, uint vk)
        {
            foreach (var kvp in _active)
            {
                if (kvp.Value.Mod == mod && kvp.Value.Vk == vk)
                {
                    return kvp.Key;
                }
            }

            return -1;
        }

        public void SimulatePress(int hotkeyId) => HotkeyPressed?.Invoke(this, hotkeyId);

        public void Dispose()
        {
            DisposeCount++;
            _active.Clear();
        }
    }
}
