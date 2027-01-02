using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClassIsland.Shared.Helpers;
using Microsoft.Extensions.Logging;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;

namespace ConfigPersistenceSmoke;

internal static partial class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== SystemTools Config Persistence Smoke Tests ===");

        RunTest("Unknown fields, null rows and both DPAPI key formats survive upgrades", TestLegacyData);
        await RunAsyncTest("Failed saves retry without further input and a locked history merges on restart", TestRecoveryAsync);
        RunTest("AtomicConfigFile preserves original file on serializer failure and leaves no .tmp", TestAtomicWriteFailureSafety);
        RunTest("AtomicConfigFile writes valid UTF-8 JSON without BOM and leaves no .tmp", TestAtomicWriteValidJson);
        await RunAsyncTest("MainConfigHandler debounce coalescing, derived filter, AiApiKey encryption & Dispose safety", TestMainConfigDebounceAndCredentialPersistenceAsync);
        await RunAsyncTest("MainConfigHandler multi-thread concurrent write/read stress test", TestMainConfigConcurrentStressAsync);
        RunTest("MainConfigHandler handles NaN/Infinity/null JSON fields and redacts failure logs", TestMainConfigValidationAndRedaction);
        RunTest("MainConfigHandler migrates plaintext key and .bak atomically", TestMainConfigCredentialMigration);
        await RunAsyncTest("FloatingWindowProfileManager concurrent save/switch/create/rename/remove stress test", TestFloatingWindowProfileConcurrentStressAsync);
        RunTest("FloatingWindowProfileManager cleans up and migrates .bak files", TestFloatingWindowProfileBackupHandling);
        RunTest("AiConversationStore writes atomically with no .tmp residue", TestAiConversationStoreAtomicWrite);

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

    private static void AssertNoTmpFiles(string directory)
    {
        var tmpFiles = Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories);
        Assert(tmpFiles.Length == 0, $"Found leftover .tmp files: {string.Join(", ", tmpFiles)}");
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
            // Best-effort test cleanup.
        }
    }

    private static MethodInfo GetAtomicMethod(string name, bool isGeneric = false)
    {
        var type = typeof(MainConfigHandler).Assembly.GetType("SystemTools.ConfigHandlers.AtomicConfigFile", throwOnError: true)!;
        return type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == name && m.IsGenericMethodDefinition == isGeneric);
    }

    private static MainConfigHandler CreateMainConfigHandler(string dir, ILogger<MainConfigHandler>? logger, TimeSpan debounce, TimeSpan maxDebounce)
    {
        var ctor = typeof(MainConfigHandler).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(string), typeof(ILogger<MainConfigHandler>), typeof(TimeSpan), typeof(TimeSpan)],
            modifiers: null)!;
        return (MainConfigHandler)ctor.Invoke([dir, logger, debounce, maxDebounce]);
    }

    private static long GetDiskWriteCount(MainConfigHandler handler)
    {
        var prop = typeof(MainConfigHandler).GetProperty("DiskWriteCount", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (long)prop.GetValue(handler)!;
    }

    private static FloatingWindowProfileManager CreateProfileManager(string profilesDir)
    {
        var ctor = typeof(FloatingWindowProfileManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(string)],
            modifiers: null)!;
        return (FloatingWindowProfileManager)ctor.Invoke([profilesDir]);
    }

    private sealed class ThrowingSerializerTarget
    {
        public string Broken => throw new InvalidOperationException("intentional serialization failure");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }

    private static void TestAtomicWriteFailureSafety()
    {
        var dir = CreateTempDir("AtomicFail");
        try
        {
            var path = Path.Combine(dir, "Main.json");
            var originalBytes = Encoding.UTF8.GetBytes("{\"keep\":true,\"value\":42}");
            File.WriteAllBytes(path, originalBytes);

            var writeJson = GetAtomicMethod("WriteJsonAtomically", isGeneric: true).MakeGenericMethod(typeof(ThrowingSerializerTarget));
            var threw = false;
            try
            {
                writeJson.Invoke(null, [path, new ThrowingSerializerTarget(), false]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
            {
                threw = true;
            }

            Assert(threw, "Expected serializer exception to propagate.");
            var afterBytes = File.ReadAllBytes(path);
            Assert(originalBytes.SequenceEqual(afterBytes), "Original file bytes were modified after failed atomic write.");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void TestAtomicWriteValidJson()
    {
        var dir = CreateTempDir("AtomicValid");
        try
        {
            var path = Path.Combine(dir, "profile.json");
            var writeText = GetAtomicMethod("WriteTextAtomically");
            writeText.Invoke(null, [path, "{\"name\":\"测试\"}"]);

            var bytes = File.ReadAllBytes(path);
            Assert(!(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "Unexpected UTF-8 BOM.");
            var node = JsonNode.Parse(bytes);
            Assert(node?["name"]?.GetValue<string>() == "测试", "JSON content mismatch.");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static async Task TestMainConfigDebounceAndCredentialPersistenceAsync()
    {
        var dir = CreateTempDir("MainDebounce");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            using var handler = CreateMainConfigHandler(dir, null, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(300));
            var initialWrites = GetDiskWriteCount(handler);
            Assert(initialWrites == 1, $"Expected 1 initial write, got {initialWrites}.");

            // 60 rapid opacity changes (each also emits derived FloatingWindowTransparency PropertyChanged).
            for (var i = 0; i < 60; i++)
            {
                handler.Data.FloatingWindowOpacity = 10 + (i % 91);
            }
            handler.Data.FloatingWindowOpacity = 73;

            await Task.Delay(250);
            var writesAfterDebounce = GetDiskWriteCount(handler) - initialWrites;
            Assert(writesAfterDebounce >= 1 && writesAfterDebounce <= 2,
                $"Expected 1-2 coalesced disk writes for 60 opacity changes, got {writesAfterDebounce}.");

            // Derived-only property notification should never trigger a disk write.
            var beforeDerived = GetDiskWriteCount(handler);
            var onPropertyChanged = typeof(MainConfigData).GetMethod("OnPropertyChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
            onPropertyChanged.Invoke(handler.Data, [nameof(MainConfigData.FloatingWindowTransparency)]);
            onPropertyChanged.Invoke(handler.Data, [nameof(MainConfigData.IsAiApiKeyUnavailable)]);
            onPropertyChanged.Invoke(handler.Data, ["RequiresCredentialMigration"]);
            await Task.Delay(180);
            Assert(GetDiskWriteCount(handler) == beforeDerived, "Derived/internal properties unexpectedly triggered disk writes.");

            // Explicit Save() must flush synchronously and cancel redundant pending debounced write.
            var beforeExplicit = GetDiskWriteCount(handler);
            handler.Data.FloatingWindowTextSize = 19;
            handler.Save();
            Assert(GetDiskWriteCount(handler) == beforeExplicit + 1, "Explicit Save() did not flush immediately.");
            await Task.Delay(200);
            Assert(GetDiskWriteCount(handler) == beforeExplicit + 1, "Redundant debounced write fired after explicit Save().");

            // Max debounce cap test: continuous updates beyond 300ms must still flush.
            var beforeCap = GetDiskWriteCount(handler);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var val = 10;
            while (sw.ElapsedMilliseconds < 460)
            {
                val = val == 10 ? 11 : 10;
                handler.Data.FloatingWindowIconSize = 15 + (val % 30);
                await Task.Delay(25);
            }
            await Task.Delay(180);
            Assert(GetDiskWriteCount(handler) > beforeCap, "Max debounce cap failed to flush continuous updates.");

            // CRITICAL regression test: AiApiKey is [JsonIgnore] yet MUST auto-save encrypted.
            const string secretKey = "sk-test-smoke-secret-value-123456";
            handler.Data.AiApiKey = secretKey;
            await Task.Delay(220);

            var mainJsonPath = Path.Combine(dir, "Main.json");
            var rawJson = File.ReadAllText(mainJsonPath);
            var parsed = JsonNode.Parse(rawJson)?.AsObject();
            var storedValue = parsed?["aiApiKey"]?.GetValue<string>() ?? string.Empty;
            Assert(storedValue.StartsWith("dpapi-current-user:v2:", StringComparison.Ordinal),
                $"Expected DPAPI-protected aiApiKey in Main.json, got '{storedValue}'.");
            Assert(!rawJson.Contains(secretKey, StringComparison.Ordinal), "Plaintext secret leaked into Main.json!");

            // Reload and confirm decryption works.
            using (var reloaded = CreateMainConfigHandler(dir, null, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(300)))
            {
                Assert(reloaded.Data.AiApiKey == secretKey, "Reloaded AiApiKey did not match saved secret.");
                Assert(reloaded.Data.FloatingWindowOpacity == 73, "Reloaded FloatingWindowOpacity mismatch.");
                Assert(reloaded.Data.FloatingWindowTextSize == 19, "Reloaded FloatingWindowTextSize mismatch.");
            }

            // Dispose() must flush pending changes and allow subsequent PropertyChanged without throwing.
            handler.Data.FloatingWindowScale = 1.45;
            handler.Dispose();
            var afterDisposeText = File.ReadAllText(mainJsonPath);
            Assert(JsonNode.Parse(afterDisposeText)?["floatingWindowScale"]?.GetValue<double>() is double s && Math.Abs(s - 1.45) < 0.001,
                "Dispose() did not flush pending FloatingWindowScale change.");

            handler.Data.FloatingWindowTextSize = 22; // Must not throw ObjectDisposedException.
            handler.Save(); // Explicit Save() after Dispose() must still persist safely.
            Assert(JsonNode.Parse(File.ReadAllText(mainJsonPath))?["floatingWindowTextSize"]?.GetValue<int>() == 22,
                "Explicit Save() after Dispose() failed.");

            AssertNoTmpFiles(dir);
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static async Task TestMainConfigConcurrentStressAsync()
    {
        var dir = CreateTempDir("MainStress");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var logger = new CapturingLogger<MainConfigHandler>();
            using var handler = CreateMainConfigHandler(dir, logger, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50));
            var mainJsonPath = Path.Combine(dir, "Main.json");
            var dictLock = new object();
            var stopReaders = 0;
            var readerCount = 0;
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                while (Volatile.Read(ref stopReaders) == 0)
                {
                    try
                    {
                        var text = ReadAllTextShared(mainJsonPath);
                        Assert(!string.IsNullOrWhiteSpace(text), "Reader observed empty Main.json.");
                        var doc = JsonNode.Parse(text);
                        Assert(doc is JsonObject, "Reader observed non-object JSON.");
                        Interlocked.Increment(ref readerCount);
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            })).ToArray();

            var writers = Enumerable.Range(0, 8).Select(workerId => Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < 40; i++)
                    {
                        handler.Data.FloatingWindowOpacity = 10 + ((workerId * 11 + i) % 91);
                        handler.Data.FloatingWindowScale = i % 7 == 0 ? double.NaN : 0.5 + ((i % 15) * 0.1);
                        /*
                        handler.Data.FloatingWindowGlassButtonScaleDip = i % 9 == 0 ? double.PositiveInfinity : (i % 12);
                        handler.Data.FloatingWindowLiquidGlass.RefractionAmount = i % 20;
                        */
                        handler.Data.FloatingWindowIconSize = 15 + i % 30;
                        handler.Data.AiApiKey = $"sk-stress-{workerId}-{i}";
                        lock (dictLock)
                        {
                            handler.Data.EnabledActions[$"act.{workerId}.{i % 5}"] = (i % 2 == 0);
                        }

                        if (i % 4 == 0)
                        {
                            handler.Save();
                        }
                        else
                        {
                            handler.ScheduleSave();
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })).ToArray();

            await Task.WhenAll(writers);

            // Final deterministic marker to verify disk matches final memory state.
            handler.Data.FloatingWindowOpacity = 64;
            handler.Data.FloatingWindowScale = 1.25;
            // handler.Data.FloatingWindowGlassButtonScaleDip = 4.5;
            handler.Data.FloatingWindowIconSize = 27;
            handler.Data.AiApiKey = "sk-final-marker-value";
            handler.Save();

            await Task.Delay(120);
            Volatile.Write(ref stopReaders, 1);
            await Task.WhenAll(readers);

            Assert(errors.IsEmpty, $"Concurrent stress errors ({errors.Count}): {string.Join(" | ", errors.Take(5).Select(e => e.ToString()))}");
            lock (logger.Messages)
            {
                Assert(logger.Messages.Count == 0, $"Unexpected MainConfigHandler warnings ({logger.Messages.Count}): {string.Join(" | ", logger.Messages.Take(5))}");
            }
            Assert(readerCount > 0, "Readers did not execute.");

            var finalJson = JsonNode.Parse(File.ReadAllText(mainJsonPath))!.AsObject();
            Assert(finalJson["floatingWindowOpacity"]!.GetValue<int>() == 64, "Final opacity mismatch on disk.");
            Assert(Math.Abs(finalJson["floatingWindowScale"]!.GetValue<double>() - 1.25) < 0.001, "Final scale mismatch on disk.");
            // Assert(Math.Abs(finalJson["floatingWindowGlassButtonScaleDip"]!.GetValue<double>() - 4.5) < 0.001, "Final glass scale mismatch on disk.");
            Assert(finalJson["floatingWindowIconSize"]!.GetValue<int>() == 27, "Final icon size mismatch on disk.");

            using (var reloaded = CreateMainConfigHandler(dir, null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)))
            {
                Assert(reloaded.Data.AiApiKey == "sk-final-marker-value", "Final AiApiKey mismatch after reload.");
            }

            AssertNoTmpFiles(dir);
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static void TestMainConfigValidationAndRedaction()
    {
        var dir = CreateTempDir("MainValidate");
        var previousMainConfig = GlobalConstants.MainConfig;
        try
        {
            var mainJsonPath = Path.Combine(dir, "Main.json");
            File.WriteAllText(mainJsonPath, """
                {
                  "floatingWindowButtonOrder": null,
                  "floatingWindowButtonRows": null,
                  "floatingWindowRuleset": null,
                  "floatingWindowButtonRulesets": null,
                  "floatingWindowRowRulesets": null,
                  "enabledActions": null,
                  "enabledTriggers": null,
                  "enabledComponents": null,
                  "enabledRules": null
                }
                """);

            var logger = new CapturingLogger<MainConfigHandler>();
            using var handler = CreateMainConfigHandler(dir, logger, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200));

            Assert(handler.Data.FloatingWindowButtonOrder != null, "FloatingWindowButtonOrder was null.");
            Assert(handler.Data.FloatingWindowButtonRows != null, "FloatingWindowButtonRows was null.");
            Assert(handler.Data.FloatingWindowRuleset != null, "FloatingWindowRuleset was null.");
            Assert(handler.Data.FloatingWindowButtonRulesets != null, "FloatingWindowButtonRulesets was null.");
            Assert(handler.Data.FloatingWindowRowRulesets != null, "FloatingWindowRowRulesets was null.");
            Assert(handler.Data.EnabledActions != null, "EnabledActions was null.");
            Assert(handler.Data.EnabledTriggers != null, "EnabledTriggers was null.");
            Assert(handler.Data.EnabledComponents != null, "EnabledComponents was null.");
            Assert(handler.Data.EnabledRules != null, "EnabledRules was null.");

            handler.Data.FloatingWindowScale = double.NaN;
            Assert(Math.Abs(handler.Data.FloatingWindowScale - 1.0) < 0.001, "NaN scale should fall back to 1.0.");
            handler.Data.FloatingWindowScale = double.NegativeInfinity;
            Assert(Math.Abs(handler.Data.FloatingWindowScale - 1.0) < 0.001, "Infinity scale should fall back to 1.0.");
            /*
            handler.Data.FloatingWindowGlassButtonScaleDip = double.NaN;
            Assert(Math.Abs(handler.Data.FloatingWindowGlassButtonScaleDip - 3.5) < 0.001, "NaN glass scale should fall back to 3.5.");
            */
            handler.Data.FloatingWindowIconSize = int.MaxValue;
            Assert(handler.Data.FloatingWindowIconSize == 50, "Icon size should be capped at 50.");
            handler.Save();

            // Verify failure logs never include exception messages / secrets.
            var logSaveFailure = typeof(MainConfigHandler).GetMethod("LogSaveFailure", BindingFlags.NonPublic | BindingFlags.Instance)!;
            const string sensitiveFragment = "SECRET_FRAGMENT_SHOULD_NOT_APPEAR";
            logSaveFailure.Invoke(handler, [new IOException(sensitiveFragment), "测试保存失败。"]);
            lock (logger.Messages)
            {
                Assert(logger.Messages.Count == 1, "Expected 1 captured warning log.");
                Assert(!logger.Messages[0].Contains(sensitiveFragment, StringComparison.Ordinal), "Sensitive fragment leaked into warning log!");
                Assert(logger.Messages[0].Contains("IOException", StringComparison.Ordinal), "Exception type missing from redacted log.");
            }

            AssertNoTmpFiles(dir);
        }
        finally
        {
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static void TestMainConfigCredentialMigration()
    {
        var dir = CreateTempDir("MainMigrate");
        var previousMainConfig = GlobalConstants.MainConfig;
        var previousBackupEnabled = ConfigureFileHelper.IsBackupEnabled;
        try
        {
            const string plainKey = "sk-legacy-plaintext-key-987654";

            // Case 1: Host backups disabled -> older .bak with unknownField must be preserved while encrypting key.
            ConfigureFileHelper.IsBackupEnabled = false;
            var mainJsonPath = Path.Combine(dir, "Main.json");
            var backupJsonPath = mainJsonPath + ".bak";
            File.WriteAllText(mainJsonPath, $"{{\"aiApiKey\":\"{plainKey}\",\"floatingWindowOpacity\":55}}");
            File.WriteAllText(backupJsonPath, $"{{\"aiApiKey\":\"{plainKey}\",\"unknownField\":\"keepMe\"}}");

            using (var handler = CreateMainConfigHandler(dir, null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)))
            {
                Assert(handler.Data.AiApiKey == plainKey, "Decrypted key mismatch after migration.");
            }

            var mainNode = JsonNode.Parse(File.ReadAllText(mainJsonPath))!.AsObject();
            var bakNode = JsonNode.Parse(File.ReadAllText(backupJsonPath))!.AsObject();
            Assert(mainNode["aiApiKey"]!.GetValue<string>().StartsWith("dpapi-current-user:v2:", StringComparison.Ordinal), "Main.json key was not encrypted.");
            Assert(bakNode["aiApiKey"]!.GetValue<string>().StartsWith("dpapi-current-user:v2:", StringComparison.Ordinal), "Main.json.bak key was not encrypted.");
            Assert(bakNode["unknownField"]!.GetValue<string>() == "keepMe", "Unknown field in .bak was lost.");

            // Case 2: Host backups enabled -> LoadConfig refreshes .bak from Main.json, and both must end up encrypted.
            ConfigureFileHelper.IsBackupEnabled = true;
            File.WriteAllText(mainJsonPath, $"{{\"aiApiKey\":\"{plainKey}\",\"floatingWindowOpacity\":66}}");
            File.WriteAllText(backupJsonPath, $"{{\"aiApiKey\":\"{plainKey}\",\"floatingWindowOpacity\":44}}");

            using (var handler = CreateMainConfigHandler(dir, null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)))
            {
                Assert(handler.Data.AiApiKey == plainKey, "Decrypted key mismatch with backups enabled.");
            }

            var mainNode2 = JsonNode.Parse(File.ReadAllText(mainJsonPath))!.AsObject();
            var bakNode2 = JsonNode.Parse(File.ReadAllText(backupJsonPath))!.AsObject();
            Assert(mainNode2["aiApiKey"]!.GetValue<string>().StartsWith("dpapi-current-user:v2:", StringComparison.Ordinal), "Main.json key was not encrypted (backup enabled).");
            Assert(bakNode2["aiApiKey"]!.GetValue<string>().StartsWith("dpapi-current-user:v2:", StringComparison.Ordinal), "Main.json.bak key was not encrypted (backup enabled).");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            ConfigureFileHelper.IsBackupEnabled = previousBackupEnabled;
            GlobalConstants.MainConfig = previousMainConfig;
            CleanupTempDir(dir);
        }
    }

    private static async Task TestFloatingWindowProfileConcurrentStressAsync()
    {
        var dir = CreateTempDir("FwProfileStress");
        try
        {
            var manager = CreateProfileManager(dir);
            // Seed Default and several distinct profiles whose buttonOrder unambiguously identifies the profile.
            var seedNames = new[] { "Default", "Alpha", "Beta", "Gamma" };
            foreach (var name in seedNames)
            {
                var p = new FloatingWindowProfile
                {
                    Name = name,
                    FloatingWindowButtonOrder = [$"marker:{name}"],
                    FloatingWindowButtonRows = [[$"marker:{name}"]]
                };
                AtomicSeedProfile(Path.Combine(dir, name + ".json"), p);
            }

            manager.LoadProfile("Default");
            var stop = 0;
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            var readers = Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    try
                    {
                        var names = manager.GetProfileNames();
                        Assert(names.All(n => !n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)),
                            $"GetProfileNames returned temp file: {string.Join(", ", names)}");

                        foreach (var file in Directory.GetFiles(dir, "*.json"))
                        {
                            var fileName = Path.GetFileNameWithoutExtension(file);
                            string json;
                            try
                            {
                                json = ReadAllTextShared(file);
                            }
                            catch (FileNotFoundException) when (!seedNames.Contains(fileName, StringComparer.Ordinal))
                            {
                                // Non-seed temp profile was concurrently renamed or deleted.
                                continue;
                            }

                            var parsed = JsonSerializer.Deserialize<FloatingWindowProfile>(json)!;
                            if (seedNames.Contains(fileName, StringComparer.Ordinal))
                            {
                                Assert(string.Equals(parsed.Name, fileName, StringComparison.Ordinal),
                                    $"Cross-profile name mismatch in {fileName}.json: got name='{parsed.Name}'");
                                Assert(parsed.FloatingWindowButtonOrder.Count == 1 && parsed.FloatingWindowButtonOrder[0] == $"marker:{fileName}",
                                    $"Cross-profile overwrite detected in {fileName}.json: markers=[{string.Join(",", parsed.FloatingWindowButtonOrder)}]");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            });

            var workers = Enumerable.Range(0, 6).Select(id => Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < 40; i++)
                    {
                        var target = seedNames[(id + i) % seedNames.Length];
                        manager.SwitchProfile(target);
                        manager.SaveProfile();

                        if (i % 10 == 0)
                        {
                            var created = manager.CreateProfile($"Temp_{id}_{i}");
                            var renamed = $"Renamed_{id}_{i}";
                            if (manager.RenameProfile(created, renamed))
                            {
                                manager.RemoveProfile(renamed);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })).ToArray();

            await Task.WhenAll(workers);
            Volatile.Write(ref stop, 1);
            await readers;

            Assert(errors.IsEmpty, $"Profile stress errors ({errors.Count}): {string.Join(" | ", errors.Take(5).Select(e => e.ToString()))}");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void AtomicSeedProfile(string path, FloatingWindowProfile profile)
    {
        var writeJson = GetAtomicMethod("WriteJsonAtomically", isGeneric: true).MakeGenericMethod(typeof(FloatingWindowProfile));
        writeJson.Invoke(null, [path, profile, false]);
    }

    private static void TestFloatingWindowProfileBackupHandling()
    {
        var dir = CreateTempDir("FwProfileBak");
        try
        {
            var manager = CreateProfileManager(dir);
            var oldPath = Path.Combine(dir, "OldName.json");
            var oldBak = oldPath + ".bak";
            var newPath = Path.Combine(dir, "NewName.json");
            var newBak = newPath + ".bak";

            AtomicSeedProfile(oldPath, new FloatingWindowProfile { Name = "OldName" });
            File.WriteAllText(oldBak, "{\"name\":\"OldName\"}");

            Assert(manager.RenameProfile("OldName", "NewName"), "RenameProfile failed.");
            Assert(File.Exists(newPath), "Renamed json missing.");
            Assert(!File.Exists(oldBak), "Old .bak was not moved.");
            Assert(File.Exists(newBak), "New .bak was not created from old .bak.");

            Assert(manager.RemoveProfile("NewName"), "RemoveProfile failed.");
            Assert(!File.Exists(newPath), "Removed json still exists.");
            Assert(!File.Exists(newBak), "Removed .bak still exists.");

            // Rename without old .bak should delete stale destination .bak.
            AtomicSeedProfile(oldPath, new FloatingWindowProfile { Name = "OldName" });
            File.WriteAllText(newBak, "{\"name\":\"Stale\"}");
            Assert(manager.RenameProfile("OldName", "NewName"), "Second RenameProfile failed.");
            Assert(!File.Exists(newBak), "Stale destination .bak was not cleaned up.");

            // Default profile switching before Default.json exists must still succeed.
            var emptyDir = CreateTempDir("FwProfileEmpty");
            try
            {
                var emptyManager = CreateProfileManager(emptyDir);
                Assert(emptyManager.SwitchProfile("Default"), "Switching to virtual Default failed.");
                Assert(!File.Exists(Path.Combine(emptyDir, "Default.json")), "Virtual Default should not be written when it didn't exist.");
            }
            finally
            {
                CleanupTempDir(emptyDir);
            }

            AssertNoTmpFiles(dir);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void TestAiConversationStoreAtomicWrite()
    {
        var dir = CreateTempDir("AiStore");
        var previousFolder = GlobalConstants.PluginConfigFolder;
        try
        {
            GlobalConstants.PluginConfigFolder = dir;
            var store = new AiConversationStore();
            var conv = store.CreateConversation();
            conv.Title = "原子写入测试";
            store.Save();

            var filePath = Path.Combine(dir, "AiConversations.json");
            Assert(File.Exists(filePath), "AiConversations.json was not created.");
            var json = File.ReadAllText(filePath);
            var parsed = JsonNode.Parse(json);
            Assert(parsed?["activeConversationId"]?.GetValue<string>() == conv.Id.ToString(),
                "ActiveConversationId mismatch in AiConversations.json.");
            AssertNoTmpFiles(dir);
        }
        finally
        {
            GlobalConstants.PluginConfigFolder = previousFolder;
            CleanupTempDir(dir);
        }
    }
}
