using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SystemTools.Services;
using SystemTools.Shared;

namespace FaceRecognitionSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== SystemTools FaceRecognition Smoke Tests ===");

        var sdkOnly = args is ["--sdk-only", ..];
        if (sdkOnly) args = args[1..];
        var zipPath = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "artifacts", "FaceModels-v2.zip"));
        var faceImagePath = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
            ? Path.GetFullPath(args[1])
            : null;

        RunTest("PluginService type discovery loads SystemTools without OpenCvSharp", () => TestPluginAssemblyLoadsWithoutOpenCvSharp(sdkOnly));
        RunTest("OpenCV frame types stay out of fields, closures and inlineable signatures", TestOpenCvBoundaries);
        RunTest("CameraDeviceService.BuildDisplayNames deduplicates names", TestCameraDisplayNames);
        RunTest("CameraDeviceService.ResolvePreferredCamera rules", TestResolvePreferredCamera);
        RunTest("CameraCaptureSettingsControl.BuildCameraOptions preserves legacy names", TestCameraCaptureLegacyOptions);
        RunTest("CameraDeviceService.EnumerateDirectShowCameras on Windows", TestDirectShowEnum);
        RunTest("FaceRecognitionService encoding/decoding/validation", TestEncodingAndSimilarity);
        RunTest("FaceRecognitionCredentialCleanup anti-lockout & atomic write", TestCredentialCleanup);
        RunTest("FaceRecognitionCredentialCleanup server-managed, version distinction & auth levels", TestCredentialCleanupServerManagedAndVersionDistinction);
        RunTest("DependencyPaths.CleanupLegacyDlibDependencies precision", TestLegacyCleanup);
        RunTest("FaceDependencyInstaller ZipSlip guard", TestZipSlipGuard);
        RunTest("FaceDependencyInstaller whitelist, SHA-256 & zip-bomb guards", TestFaceDependencyInstallerSecurityGuards);
        RunTest("DependencyPaths managed & native resolver whitelists", TestManagedResolverWhitelist);
        RunTest("AiActionSecurityPolicy permission & management policy matrix", TestAiActionSecurityPolicyMatrix);
        RunTest("AiActionSecurityPolicy local route & profile patch auth", TestAiLocalRouteAndProfileAuthPolicy);
        if (!sdkOnly)
            RunTest("AiActionSecurityPolicy 2B settings whitelist vs host Settings.cs", TestAiAppSettings2BWhitelistAgainstHostSettings);
        else
            Console.WriteLine("[SKIP] --sdk-only: ClassIsland.dll host settings contract");

        if (File.Exists(zipPath))
        {
            await RunAsyncTest($"Real ONNX install & Chinese-path inference ({zipPath})", () => TestRealOnnxChinesePathAsync(zipPath, faceImagePath));
        }
        else
        {
            Console.WriteLine($"[SKIP] FaceModels-v2.zip not found at: {zipPath}");
        }

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action action)
    {
        try
        {
            action();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task RunAsyncTest(string name, Func<Task> action)
    {
        try
        {
            await action();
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

    // The Resolving event is too late: the default context can already have satisfied
    // a request from the test project's own OpenCvSharp dependency.
    private sealed class NoOpenCvContext() : System.Runtime.Loader.AssemblyLoadContext(
        "SystemToolsNoOpenCvTest", isCollectible: true)
    {
        public bool OpenCvRequested { get; private set; }

        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName name)
        {
            if (!string.Equals(name.Name, "OpenCvSharp", StringComparison.OrdinalIgnoreCase)) return null;
            OpenCvRequested = true;
            throw new InvalidOperationException("OpenCvSharp requested during plugin discovery.");
        }
    }

    private static void TestPluginAssemblyLoadsWithoutOpenCvSharp(bool sdkOnly)
    {
        var pluginDir = Environment.GetEnvironmentVariable("SYSTEMTOOLS_SMOKE_PLUGIN") ??
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bin", "Release", "net10.0-windows10.0.19041.0"));
        var pluginDll = Path.Combine(pluginDir, "SystemTools.dll");
        Assert(File.Exists(pluginDll), $"Release SystemTools.dll not found: {pluginDll}");

        var hostDir = sdkOnly ? AppContext.BaseDirectory : Environment.GetEnvironmentVariable("CLASSISLAND_SMOKE_HOST") ?? @"E:\ClassIsland-git-misha\ClassIsland.Desktop\bin\Debug\net10.0-windows10.0.19041.0";
        Assert(Directory.Exists(hostDir), $"ClassIsland host directory not found: {hostDir}");

        var alc = new NoOpenCvContext();
        try
        {
            alc.Resolving += (ctx, name) =>
            {
                foreach (var dir in new[] { pluginDir, hostDir })
                {
                    var candidate = Path.Combine(dir, name.Name + ".dll");
                    if (File.Exists(candidate))
                    {
                        return ctx.LoadFromAssemblyPath(candidate);
                    }
                }

                return null;
            };

            var asm = alc.LoadFromAssemblyPath(pluginDll);
            var exported = asm.GetExportedTypes();
            Assert(exported.Length > 0, "Expected non-empty ExportedTypes");

            var allTypes = asm.GetTypes();
            Assert(allTypes.Length >= exported.Length, "Expected GetTypes() to succeed");

            var pluginType = exported.FirstOrDefault(t => t.BaseType?.FullName == "ClassIsland.Core.Abstractions.PluginBase");
            Assert(pluginType != null, "Plugin entry type not found via ExportedTypes");

            var instance = Activator.CreateInstance(pluginType!);
            Assert(instance != null, "Failed to instantiate SystemTools.Plugin");

            // Also verify FaceRecognitionSettings and FaceRecognitionAuthorizer metadata/fields never pull OpenCvSharp.
            var settingsType = asm.GetType("SystemTools.Settings.FaceRecognitionSettings")
                ?? throw new TypeLoadException("FaceRecognitionSettings not found");
            var settingsInstance = Activator.CreateInstance(settingsType);
            Assert(settingsInstance != null, "Failed to instantiate FaceRecognitionSettings");

            var authorizerType = asm.GetType("SystemTools.Controls.FaceRecognitionAuthorizer")
                ?? throw new TypeLoadException("FaceRecognitionAuthorizer not found");
            var fields = authorizerType.GetFields(
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            var currentFrameField = fields.FirstOrDefault(f => f.Name == "_currentFrame")
                ?? throw new MissingFieldException("_currentFrame field not found on FaceRecognitionAuthorizer");
            Assert(currentFrameField.FieldType == typeof(IDisposable),
                $"_currentFrame must be IDisposable to isolate OpenCvSharp.Mat, got {currentFrameField.FieldType.FullName}");

            // Even an unused camera or a missing-model configuration must be releasable
            // before the dependency installer has provided the optional binaries.
            var cameraType = asm.GetType("SystemTools.Services.CameraCaptureService", true)!;
            using ((IDisposable)Activator.CreateInstance(cameraType)!) { }
            var engineType = asm.GetType("SystemTools.Services.FaceRecognitionService", true)!;
            using (var idle = (IDisposable)Activator.CreateInstance(engineType, Path.Combine(pluginDir, "missing-model"))!)
            {
                Assert(engineType.GetMethod("Initialize")!.Invoke(idle, null) is false,
                    "A missing model should leave the engine inactive.");
            }
            Assert(!alc.OpenCvRequested, "OpenCvSharp must NOT be requested during PluginService type discovery, Plugin/Settings instantiation, or Authorizer field inspection");
            Console.WriteLine($"       Loaded {allTypes.Length} types ({exported.Length} exported), instantiated {pluginType!.FullName} & {settingsType.FullName} with 0 OpenCvSharp loads.");
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void TestOpenCvBoundaries()
    {
        // Inspect metadata in the normal smoke-test context where the managed package is
        // available. The preceding discovery test independently rejects any OpenCV request.
        static bool ContainsNativeValue(Type type)
        {
            if (type.IsGenericParameter) return false;
            if (type.HasElementType) return ContainsNativeValue(type.GetElementType()!);
            return type == typeof(Mat) || (type.IsValueType && type.Assembly == typeof(Mat).Assembly) ||
                   (type.IsGenericType && type.GetGenericArguments().Any(ContainsNativeValue));
        }

        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly |
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
        var references = new List<string>();
        foreach (var type in typeof(SystemTools.Plugin).Assembly.GetTypes())
        {
            foreach (var field in type.GetFields(flags))
                if (ContainsNativeValue(field.FieldType)) references.Add($"{type.Name}.{field.Name}");
            foreach (var property in type.GetProperties(flags))
                if (ContainsNativeValue(property.PropertyType)) references.Add($"{type.Name}.{property.Name}");
            foreach (var method in type.GetMethods(flags).Cast<System.Reflection.MethodBase>().Concat(type.GetConstructors(flags)))
            {
                if ((method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.NoInlining) != 0) continue;
                if ((method is System.Reflection.MethodInfo info && ContainsNativeValue(info.ReturnType)) ||
                    method.GetParameters().Any(p => ContainsNativeValue(p.ParameterType)))
                    references.Add($"{type.Name}.{method.Name}()");
            }
        }
        Assert(references.Count == 0, "Unisolated OpenCV types: " + string.Join(", ", references));
    }

    private static IReadOnlyList<CameraDeviceInfo> InvokeBuildDisplayNames(
        IReadOnlyList<(int Index, string FriendlyName, string DevicePath)> rawDevices)
    {
        var method = typeof(CameraDeviceService).GetMethod(
            "BuildDisplayNames",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException("BuildDisplayNames not found");
        return (IReadOnlyList<CameraDeviceInfo>)method.Invoke(null, [rawDevices])!;
    }

    private static void InvokeInstallArchive(string archivePath, string dependencyRoot)
    {
        var type = typeof(DependencyPaths).Assembly.GetType("SystemTools.Shared.FaceDependencyInstaller")
            ?? throw new TypeLoadException("FaceDependencyInstaller not found");
        var method = type.GetMethod(
            "InstallArchive",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException("InstallArchive not found");
        try
        {
            method.Invoke(null, [archivePath, dependencyRoot]);
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    private static void TestCameraDisplayNames()
    {
        var raw = new List<(int, string, string)>
        {
            (0, "USB Video Device", "path-a"),
            (1, "Integrated Camera", "path-b"),
            (2, "USB Video Device", "path-c")
        };

        var built = InvokeBuildDisplayNames(raw);
        Assert(built.Count == 3, "Expected 3 devices");
        Assert(built[0].DisplayName == "USB Video Device (#1)", $"Unexpected: {built[0].DisplayName}");
        Assert(built[1].DisplayName == "Integrated Camera", $"Unexpected: {built[1].DisplayName}");
        Assert(built[2].DisplayName == "USB Video Device (#2)", $"Unexpected: {built[2].DisplayName}");
    }

    private static void TestResolvePreferredCamera()
    {
        var devices = InvokeBuildDisplayNames(
        [
            (0, "Document Camera", @"\\?\usb#vid_1111#0"),
            (1, "Front Camera", @"\\?\usb#vid_2222#1")
        ]);

        var r1 = CameraDeviceService.ResolvePreferredCamera(devices, @"\\?\usb#vid_2222#1", "Front Camera");
        Assert(r1.Selected?.Index == 1 && !r1.ConfiguredDeviceMissing && !r1.UsedFallback, "Exact path match failed");

        var r2 = CameraDeviceService.ResolvePreferredCamera(devices, @"\\?\usb#moved_port", "Front Camera");
        Assert(r2.Selected?.Index == 1 && !r2.ConfiguredDeviceMissing, "FriendlyName fallback failed");

        var r3 = CameraDeviceService.ResolvePreferredCamera(devices, @"\\?\usb#gone", "Missing Cam");
        Assert(r3.Selected?.Index == 0 && r3.ConfiguredDeviceMissing && r3.UsedFallback, "Offline fallback failed");

        var r4 = CameraDeviceService.ResolvePreferredCamera(devices, "", "");
        Assert(r4.Selected?.Index == 0 && !r4.ConfiguredDeviceMissing && !r4.UsedFallback, "Default pick failed");

        var r5 = CameraDeviceService.ResolvePreferredCamera([], @"\\?\usb#vid_2222#1", "Front Camera");
        Assert(r5.Selected == null && r5.ConfiguredDeviceMissing, "Empty devices check failed");
    }

    private static void TestCameraCaptureLegacyOptions()
    {
        var type = typeof(CameraDeviceService).Assembly.GetType("SystemTools.Controls.CameraCaptureSettingsControl")
            ?? throw new TypeLoadException("CameraCaptureSettingsControl not found");
        var method = type.GetMethod(
            "BuildCameraOptions",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException("BuildCameraOptions not found");

        (System.Collections.IList Options, object? Selected) Invoke(IReadOnlyList<CameraDeviceInfo> list, string? current)
        {
            var tuple = method.Invoke(null, [list, current])!;
            var fields = tuple.GetType().GetFields();
            return ((System.Collections.IList)fields[0].GetValue(tuple)!, fields[1].GetValue(tuple));
        }

        string GetProp(object obj, string name) => obj.GetType().GetProperty(name)!.GetValue(obj)!.ToString()!;
        bool GetBool(object obj, string name) => (bool)obj.GetType().GetProperty(name)!.GetValue(obj)!;

        var devices = InvokeBuildDisplayNames(
        [
            (0, "Integrated Camera", @"\\?\usb#cam0"),
            (1, "Document Camera", @"\\?\usb#cam1")
        ]);

        // Empty current name -> no option auto-selected
        var rEmpty = Invoke(devices, "");
        Assert(rEmpty.Options.Count == 2 && rEmpty.Selected == null, "Empty DeviceName must leave selection null");

        // Matching name (different casing) -> selects live device option without creating legacy entry
        var rMatch = Invoke(devices, "document camera");
        Assert(rMatch.Options.Count == 2 && rMatch.Selected != null, "Matching DeviceName must not add duplicate");
        Assert(GetProp(rMatch.Selected!, "DeviceName") == "Document Camera" && !GetBool(rMatch.Selected!, "IsLegacyPreserved"),
            "Expected live Document Camera selected");

        // Unplugged / legacy custom DeviceName -> preserved as legacy option and selected
        var legacy = "My Old Custom Camera";
        var rLegacy = Invoke(devices, legacy);
        Assert(rLegacy.Options.Count == 3 && rLegacy.Selected != null, "Legacy DeviceName must be preserved");
        Assert(GetProp(rLegacy.Selected!, "DeviceName") == legacy && GetBool(rLegacy.Selected!, "IsLegacyPreserved"),
            "Expected legacy option flagged as preserved with exact DeviceName");
    }

    private static void TestDirectShowEnum()
    {
        var devices = CameraDeviceService.EnumerateDirectShowCameras();
        Console.WriteLine($"       Detected {devices.Count} DirectShow camera(s):");
        foreach (var d in devices)
        {
            Console.WriteLine($"       - [{d.Index}] {d.DisplayName} | DevicePath={d.DevicePath}");
        }
    }

    private static void TestEncodingAndSimilarity()
    {
        using var svc = new FaceRecognitionService(Path.GetTempPath());
        var v1 = Enumerable.Range(0, FaceRecognitionService.EmbeddingDimension).Select(i => (float)(i + 1) / 100f).ToArray();
        var norm1 = Math.Sqrt(v1.Sum(x => (double)x * x));
        for (var i = 0; i < v1.Length; i++) v1[i] = (float)(v1[i] / norm1);

        var encoded = svc.EncodeToString(v1);
        var decoded = svc.DecodeFromString(encoded);
        Assert(decoded != null && decoded.Length == 128, "Round-trip decode failed");
        var selfSim = FaceRecognitionService.ComputeCosineSimilarity(v1, decoded!);
        Assert(selfSim > 0.9999, $"Expected self similarity ~1.0, got {selfSim}");

        var vNeg = v1.Select(x => -x).ToArray();
        var negSim = FaceRecognitionService.ComputeCosineSimilarity(v1, vNeg);
        Assert(negSim < -0.9999, $"Expected opposite similarity ~-1.0, got {negSim}");

        Assert(svc.DecodeFromString("not-base64!!!") == null, "Corrupt base64 must return null");
        Assert(svc.DecodeFromString(Convert.ToBase64String(new byte[16])) == null, "Wrong length must return null");

        var nanVec = (float[])v1.Clone();
        nanVec[3] = float.NaN;
        Assert(svc.DecodeFromString(svc.EncodeToString(nanVec)) == null, "NaN vector must return null");

        var zeroVec = new float[128];
        Assert(svc.DecodeFromString(svc.EncodeToString(zeroVec)) == null, "Zero vector must return null");

        Assert(Math.Abs(FaceRecognitionService.ClampSimilarityThreshold(0.01) - 0.25) < 1e-6, "Min clamp failed");
        Assert(Math.Abs(FaceRecognitionService.ClampSimilarityThreshold(0.99) - 0.70) < 1e-6, "Max clamp failed");
        Assert(Math.Abs(FaceRecognitionService.ClampSimilarityThreshold(double.NaN) - 0.38) < 1e-6, "NaN clamp failed");
    }

    private static void TestCredentialCleanup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ST-CredTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            static string MakeCred(params object[] items)
            {
                var json = JsonSerializer.Serialize(new { Items = items });
                return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            }

            var legacyFace = new
            {
                ProviderId = FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                ProviderSettings = new { FaceTemplate = "legacy-dlib-base64", Threshold = 0.5 }
            };
            var newFace = new
            {
                ProviderId = FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                ProviderSettings = new { FaceTemplate = "new-sface-base64", ModelId = FaceRecognitionService.CurrentModelId, SimilarityThreshold = 0.38 }
            };
            var password = new
            {
                ProviderId = "classisland.authProviders.password",
                ProviderSettings = new { PasswordHash = "abc" }
            };

            // Case 1: UserCredential has ONLY legacy face -> cleared; AdminCredential has legacy face + password -> password preserved.
            var credPath = Path.Combine(tempDir, "Credentials.json");
            var rootObj = new JsonObject
            {
                ["UserCredential"] = MakeCred(legacyFace),
                ["AdminCredential"] = MakeCred(legacyFace, password)
            };
            File.WriteAllText(credPath, rootObj.ToJsonString());

            var res = FaceRecognitionCredentialCleanup.RemoveLegacyFaceRecognitionProvidersFromLocalCredentials(overrideLocalCredentialsPath: credPath);
            Assert(res.Changed && res.RemovedProviderCount == 2, $"Unexpected count: {res}");
            Assert(res.ClearedSoleUserCredential && !res.ClearedSoleAdminCredential, $"Sole flag mismatch: {res}");
            Assert(!Directory.EnumerateFiles(tempDir, "*.tmp-*").Any(), "Leftover temp file found");

            var updated = JsonNode.Parse(File.ReadAllText(credPath))!.AsObject();
            Assert(string.IsNullOrEmpty(updated["UserCredential"]?.GetValue<string>()), "UserCredential should be empty");
            var adminJson = Encoding.UTF8.GetString(Convert.FromBase64String(updated["AdminCredential"]!.GetValue<string>()));
            Assert(adminJson.Contains("password") && !adminJson.Contains("legacy-dlib-base64"), "Password must remain, legacy face must go");

            // Case 2: New SFace credential + password must NOT be removed.
            var rootObj2 = new JsonObject
            {
                ["UserCredential"] = MakeCred(newFace, password),
                ["AdminCredential"] = ""
            };
            File.WriteAllText(credPath, rootObj2.ToJsonString());
            var res2 = FaceRecognitionCredentialCleanup.RemoveLegacyFaceRecognitionProvidersFromLocalCredentials(overrideLocalCredentialsPath: credPath);
            Assert(!res2.Changed && res2.RemovedProviderCount == 0, "New SFace item must be preserved");
            Assert(FaceRecognitionCredentialCleanup.HasFaceRecognitionCredentials(overrideLocalCredentialsPath: credPath), "HasFaceRecognitionCredentials should return true");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static void TestLegacyCleanup()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ST-LegacyTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Models"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "runtimes", "win-x64", "native"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "VoskWorker"));
            Directory.CreateDirectory(Path.Combine(tempRoot, ".FaceModels.extracting-abc"));

            // Files that MUST be deleted
            var toDelete = new[]
            {
                Path.Combine(tempRoot, "Models", "shape_predictor_68_face_landmarks.dat"),
                Path.Combine(tempRoot, "Models", "dlib_face_recognition_resnet_model_v1.dat"),
                Path.Combine(tempRoot, "Models", "haarcascade_frontalface_default.xml"),
                Path.Combine(tempRoot, "DlibDotNet.dll"),
                Path.Combine(tempRoot, "OpenCvSharp.Extensions.dll"),
                Path.Combine(tempRoot, "FaceModels.zip"),
                Path.Combine(tempRoot, "runtimes", "win-x64", "native", "DlibDotNetNative.dll"),
                Path.Combine(tempRoot, "runtimes", "win-x64", "native", "DlibDotNetNativeDnn.dll"),
                Path.Combine(tempRoot, "runtimes", "win-x64", "native", "opencv_videoio_ffmpeg490_64.dll")
            };
            foreach (var f in toDelete) File.WriteAllBytes(f, new byte[128]);
            File.WriteAllBytes(Path.Combine(tempRoot, ".FaceModels.extracting-abc", "junk.bin"), new byte[64]);

            // Files that MUST be preserved
            var toKeep = new[]
            {
                Path.Combine(tempRoot, "Models", DependencyPaths.FaceDetectionModelFileName),
                Path.Combine(tempRoot, "Models", DependencyPaths.FaceRecognitionModelFileName),
                Path.Combine(tempRoot, "OpenCvSharp.dll"),
                Path.Combine(tempRoot, "runtimes", "win-x64", "native", "OpenCvSharpExtern.dll"),
                Path.Combine(tempRoot, "ffmpeg.exe"),
                Path.Combine(tempRoot, "VoskWorker", "SystemTools.VoskWorker.exe"),
                Path.Combine(tempRoot, "banner.png")
            };
            foreach (var f in toKeep) File.WriteAllBytes(f, new byte[128]);

            var result = DependencyPaths.CleanupLegacyDlibDependencies(tempRoot);
            Assert(result.CleanedAny && result.RemovedFileCount >= toDelete.Length, $"Cleanup result unexpected: {result}");

            foreach (var f in toDelete)
                Assert(!File.Exists(f), $"Legacy file was NOT deleted: {f}");
            Assert(!Directory.Exists(Path.Combine(tempRoot, ".FaceModels.extracting-abc")), "Staging dir was NOT deleted");

            foreach (var f in toKeep)
                Assert(File.Exists(f), $"Preserved file was WRONGLY deleted: {f}");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestZipSlipGuard()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ST-ZipSlip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var zipPath = Path.Combine(tempRoot, "evil.zip");
        var destDir = Path.Combine(tempRoot, "dest");
        try
        {
            using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escape.txt");
                using var w = new StreamWriter(entry.Open());
                w.Write("boom");
            }

            var threw = false;
            try
            {
                InvokeInstallArchive(zipPath, destDir);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }

            Assert(threw, "Expected InvalidDataException on ZipSlip archive");
            Assert(!File.Exists(Path.Combine(tempRoot, "escape.txt")), "ZipSlip escaped file was created!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestCredentialCleanupServerManagedAndVersionDistinction()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ST-CredSecTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            static string MakeCred(params object[] items)
            {
                var json = JsonSerializer.Serialize(new { Items = items });
                return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            }

            var legacyFace = new
            {
                ProviderId = FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                ProviderSettings = new { FaceTemplate = "legacy-dlib", Threshold = 0.5 }
            };
            var newFace = new
            {
                ProviderId = FaceRecognitionCredentialCleanup.FaceRecognitionProviderId,
                ProviderSettings = new { FaceTemplate = "new-sface", ModelId = DependencyPaths.FaceModelVersionId, SimilarityThreshold = 0.38 }
            };
            var windowsHello = new
            {
                ProviderId = FaceRecognitionCredentialCleanup.WindowsHelloProviderId,
                ProviderSettings = new { IsConfigured = true }
            };
            var password = new
            {
                ProviderId = "classisland.authProviders.password",
                ProviderSettings = new { PasswordHash = "abc" }
            };

            // 1. Version distinction: legacy Dlib vs current SFace
            var credPath = Path.Combine(tempDir, "Credentials.json");
            File.WriteAllText(credPath, new JsonObject
            {
                ["UserCredential"] = MakeCred(legacyFace),
                ["AdminCredential"] = ""
            }.ToJsonString());
            Assert(FaceRecognitionCredentialCleanup.HasFaceRecognitionCredentials(credPath), "Legacy face must count as face credential");
            Assert(!FaceRecognitionCredentialCleanup.HasCurrentFaceRecognitionCredentials(credPath), "Legacy face must NOT count as current SFace credential");
            Assert(!FaceRecognitionCredentialCleanup.HasWindowsHelloCredentials(credPath), "Windows Hello must be false");

            // 2. Server-managed mode must NEVER touch local Credentials.json
            var originalContent = File.ReadAllText(credPath);
            var serverResult = FaceRecognitionCredentialCleanup.RemoveLegacyFaceRecognitionProvidersFromLocalCredentials(
                overrideLocalCredentialsPath: credPath,
                overrideIsServerManaged: true);
            Assert(!serverResult.Changed && serverResult.RemovedProviderCount == 0, "Server-managed mode must skip local credential cleanup");
            Assert(File.ReadAllText(credPath) == originalContent, "Local Credentials.json was modified in server-managed mode!");

            // 3. Current SFace + Windows Hello detection
            File.WriteAllText(credPath, new JsonObject
            {
                ["UserCredential"] = MakeCred(newFace),
                ["AdminCredential"] = MakeCred(windowsHello)
            }.ToJsonString());
            Assert(FaceRecognitionCredentialCleanup.HasCurrentFaceRecognitionCredentials(credPath), "New SFace must return true");
            Assert(FaceRecognitionCredentialCleanup.HasWindowsHelloCredentials(credPath), "Windows Hello must return true");

            // 4. Required AuthorizeLevel computation (all 6 combinations)
            var userFace = MakeCred(newFace);
            var adminFace = MakeCred(newFace);
            var onlyPassword = MakeCred(password);

            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(onlyPassword, onlyPassword, ClassIsland.Shared.Enums.AuthorizeLevel.None, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.None,
                "Neither containing provider -> None");
            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(userFace, onlyPassword, ClassIsland.Shared.Enums.AuthorizeLevel.None, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.User,
                "Only User containing provider -> User");
            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(onlyPassword, adminFace, ClassIsland.Shared.Enums.AuthorizeLevel.None, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.Admin,
                "Admin containing provider -> Admin");
            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(userFace, onlyPassword, ClassIsland.Shared.Enums.AuthorizeLevel.Admin, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.Admin,
                "User containing provider with EditAuthorizeSettings=Admin -> Admin");
            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(onlyPassword, onlyPassword, ClassIsland.Shared.Enums.AuthorizeLevel.Admin, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.None,
                "Neither containing provider even with EditAuthorizeSettings=Admin -> None");
            Assert(FaceRecognitionCredentialCleanup.ComputeRequiredAuthorizeLevel(userFace, adminFace, ClassIsland.Shared.Enums.AuthorizeLevel.User, FaceRecognitionCredentialCleanup.FaceRecognitionProviderId) == ClassIsland.Shared.Enums.AuthorizeLevel.Admin,
                "Both containing provider -> Admin");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static void TestFaceDependencyInstallerSecurityGuards()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ST-InstallerSec-" + Guid.NewGuid().ToString("N"));
        var destDir = Path.Combine(tempRoot, "dest");
        Directory.CreateDirectory(destDir);
        var sentinelFfmpeg = Path.Combine(destDir, "ffmpeg.exe");
        File.WriteAllText(sentinelFfmpeg, "keep-original-ffmpeg");

        try
        {
            static void AddBytesEntry(System.IO.Compression.ZipArchive zip, string name, byte[] data)
            {
                var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(data, 0, data.Length);
            }

            static void AddValidSizedDummyBundle(System.IO.Compression.ZipArchive zip, string prefix = "")
            {
                AddBytesEntry(zip, prefix + $"Models/{DependencyPaths.FaceDetectionModelFileName}", new byte[60 * 1024]);
                AddBytesEntry(zip, prefix + $"Models/{DependencyPaths.FaceRecognitionModelFileName}", new byte[1100 * 1024]);
                AddBytesEntry(zip, prefix + "OpenCvSharp.dll", new byte[1024]);
                AddBytesEntry(zip, prefix + "runtimes/win-x64/native/OpenCvSharpExtern.dll", new byte[1024]);
            }

            static void ExpectInvalidData(string zipPath, string dest, string expectedSubstr, string caseName)
            {
                try
                {
                    InvokeInstallArchive(zipPath, dest);
                }
                catch (InvalidDataException ex) when (ex.Message.Contains(expectedSubstr, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidOperationException($"[{caseName}] Got InvalidDataException but unexpected message: {ex.Message}");
                }

                throw new InvalidOperationException($"[{caseName}] Expected InvalidDataException containing '{expectedSubstr}'");
            }

            // Case A: Extra unauthorized file inside sourceRoot (e.g. ffmpeg.exe)
            var extraInRootZip = Path.Combine(tempRoot, "extra-in-root.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(extraInRootZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddValidSizedDummyBundle(zip);
                AddBytesEntry(zip, "ffmpeg.exe", Encoding.UTF8.GetBytes("evil-overwrite"));
            }
            ExpectInvalidData(extraInRootZip, destDir, "未授权", "ExtraFileInsideRoot");
            Assert(File.ReadAllText(sentinelFfmpeg) == "keep-original-ffmpeg", "Original ffmpeg.exe was modified!");

            // Case B: Extra unauthorized file outside nested sourceRoot
            var extraOutsideZip = Path.Combine(tempRoot, "extra-outside.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(extraOutsideZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddValidSizedDummyBundle(zip, "FaceModels-v2/");
                AddBytesEntry(zip, "evil.dll", Encoding.UTF8.GetBytes("hijack"));
            }
            ExpectInvalidData(extraOutsideZip, destDir, "未授权", "ExtraFileOutsideNestedRoot");

            // Case C: Tampered whitelisted file fails SHA-256 verification
            var tamperedZip = Path.Combine(tempRoot, "tampered.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(tamperedZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddValidSizedDummyBundle(zip);
            }
            ExpectInvalidData(tamperedZip, destDir, "SHA-256", "TamperedSha256");

            // Case D: Too many entries (> 64)
            var tooManyZip = Path.Combine(tempRoot, "too-many.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(tooManyZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                for (var i = 0; i < 65; i++)
                {
                    AddBytesEntry(zip, $"f{i}.txt", [1]);
                }
            }
            ExpectInvalidData(tooManyZip, destDir, "条目数量", "TooManyEntries");

            // Case E: Zip Bomb (105 MB of zeros compressed to tiny zip)
            var zipBombPath = Path.Combine(tempRoot, "bomb.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(zipBombPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("bomb.bin", System.IO.Compression.CompressionLevel.Fastest);
                using var stream = entry.Open();
                var zeros = new byte[1024 * 1024];
                for (var i = 0; i < 105; i++)
                {
                    stream.Write(zeros, 0, zeros.Length);
                }
            }
            ExpectInvalidData(zipBombPath, destDir, "解压体积", "ZipBomb");

            // Case F: Duplicate entry path
            var dupZip = Path.Combine(tempRoot, "dup.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(dupZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                AddBytesEntry(zip, "OpenCvSharp.dll", [1, 2, 3]);
                AddBytesEntry(zip, "OpenCvSharp.dll", [4, 5, 6]);
            }
            ExpectInvalidData(dupZip, destDir, "重复", "DuplicateEntry");

            // Ensure no leftover .FaceModels.* staging/backup directories or corrupted target files
            Assert(!Directory.EnumerateDirectories(destDir, ".FaceModels.*").Any(), "Leftover staging/backup dir found");
            Assert(!File.Exists(Path.Combine(destDir, "OpenCvSharp.dll")), "Rejected archive leaked OpenCvSharp.dll");
            Assert(File.ReadAllText(sentinelFfmpeg) == "keep-original-ffmpeg", "Original ffmpeg.exe was corrupted!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestManagedResolverWhitelist()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ST-ResolverSec-" + Guid.NewGuid().ToString("N"));
        var fakePluginDir = Path.Combine(tempRoot, "Plugins", "SystemTools");
        var fakeCacheDir = Path.Combine(tempRoot, "Cache", "SystemTools");
        Directory.CreateDirectory(fakePluginDir);
        Directory.CreateDirectory(fakeCacheDir);
        var originalPluginFolder = GlobalConstants.Information.PluginFolder;

        try
        {
            File.WriteAllBytes(Path.Combine(fakeCacheDir, "ArbitraryEvil.dll"), [0x4D, 0x5A, 0x00, 0x00]);
            GlobalConstants.Information.PluginFolder = fakePluginDir;

            var resolveManaged = typeof(DependencyPaths).GetMethod(
                "ResolveManagedAssembly",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?? throw new MissingMethodException("ResolveManagedAssembly not found");
            var resolved = resolveManaged.Invoke(null, [null, new ResolveEventArgs("ArbitraryEvil, Version=1.0.0.0")]);
            Assert(resolved == null, "ResolveManagedAssembly must reject non-OpenCvSharp assembly names!");

            var resolveNative = typeof(DependencyPaths).GetMethod(
                "ResolveNativeLibrary",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?? throw new MissingMethodException("ResolveNativeLibrary not found");
            var nativeHandle = (IntPtr)resolveNative.Invoke(null, ["ArbitraryEvil.dll", typeof(DependencyPaths).Assembly, null])!;
            Assert(nativeHandle == IntPtr.Zero, "ResolveNativeLibrary must reject non-OpenCvSharpExtern native libraries!");
        }
        finally
        {
            GlobalConstants.Information.PluginFolder = originalPluginFolder;
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    private static void TestAiActionSecurityPolicyMatrix()
    {
        var noLock = new ClassIsland.Shared.Models.Management.ManagementCredentialConfig
        {
            EditSettingsAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User,
            ChangeLessonsAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User,
            ExitApplicationAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.Admin,
            EditProfileAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User
        };
        var withLock = new ClassIsland.Shared.Models.Management.ManagementCredentialConfig
        {
            AdminCredential = "admin-cred",
            UserCredential = "user-cred",
            EditSettingsAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User,
            ChangeLessonsAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User,
            ExitApplicationAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.Admin,
            EditProfileAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User
        };
        var openPolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy();
        var lockSettingsPolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy { DisableSettingsEditing = true };
        var lockProfilePolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy { DisableProfileEditing = true };
        var lockClassPlanPolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy { DisableProfileClassPlanEditing = true };

        // 1. classisland.settings & ToggleWorkflow
        Assert(AiActionSecurityPolicy.EvaluateAction("classisland.settings", false, lockSettingsPolicy, withLock).IsBlocked, "DisableSettingsEditing must block classisland.settings");
        Assert(AiActionSecurityPolicy.EvaluateAction("SystemTools.ToggleWorkflow", false, lockSettingsPolicy, withLock).IsBlocked, "DisableSettingsEditing must block ToggleWorkflow");
        var settingsDec = AiActionSecurityPolicy.EvaluateAction("classisland.settings", false, openPolicy, withLock);
        Assert(!settingsDec.IsBlocked && settingsDec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.User && settingsDec.RequiresHostAuthorization, "classisland.settings must follow EditSettingsAuthorizeLevel");

        // 2. LoadTemporaryClassPlan
        Assert(AiActionSecurityPolicy.EvaluateAction("SystemTools.LoadTemporaryClassPlan", true, openPolicy, withLock).IsBlocked, "Server-managed mode must block LoadTemporaryClassPlan");
        Assert(AiActionSecurityPolicy.EvaluateAction("SystemTools.LoadTemporaryClassPlan", false, lockProfilePolicy, withLock).IsBlocked, "DisableProfileEditing must block LoadTemporaryClassPlan");
        Assert(AiActionSecurityPolicy.EvaluateAction("SystemTools.LoadTemporaryClassPlan", false, lockClassPlanPolicy, withLock).IsBlocked, "DisableProfileClassPlanEditing must block LoadTemporaryClassPlan");
        var tempCpDec = AiActionSecurityPolicy.EvaluateAction("SystemTools.LoadTemporaryClassPlan", false, openPolicy, withLock);
        Assert(!tempCpDec.IsBlocked && tempCpDec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.User && tempCpDec.RequiresHostAuthorization, "LoadTemporaryClassPlan must follow ChangeLessonsAuthorizeLevel");

        // 3. app.quit / app.restart
        var quitDec = AiActionSecurityPolicy.EvaluateAction("classisland.app.quit", false, openPolicy, withLock);
        Assert(!quitDec.IsBlocked && quitDec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin && quitDec.RequiresHostAuthorization, "app.quit must follow ExitApplicationAuthorizeLevel");
        var restartNoLock = AiActionSecurityPolicy.EvaluateAction("classisland.app.restart", false, openPolicy, noLock);
        Assert(!restartNoLock.IsBlocked && !restartNoLock.RequiresHostAuthorization, "No credentials configured -> RequiresHostAuthorization must be false");

        // 4. High-risk system actions (Plan Option 1)
        string[] highRisk =
        [
            "classisland.os.run",
            "SystemTools.Delete",
            "SystemTools.KillProcess",
            "SystemTools.DisableDevice",
            "SystemTools.RestartAsAdmin",
            "SystemTools.ImmediateShutdown",
            "SystemTools.CameraCapture"
        ];
        foreach (var id in highRisk)
        {
            var unlockedDec = AiActionSecurityPolicy.EvaluateAction(id, false, openPolicy, noLock);
            Assert(!unlockedDec.IsBlocked && unlockedDec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin && !unlockedDec.RequiresHostAuthorization,
                $"[{id}] unlocked PC must allow with RequiresHostAuthorization=false");
            var lockedDec = AiActionSecurityPolicy.EvaluateAction(id, false, openPolicy, withLock);
            Assert(!lockedDec.IsBlocked && lockedDec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin && lockedDec.RequiresHostAuthorization,
                $"[{id}] locked PC must require Admin auth");
            var managedBlocked = AiActionSecurityPolicy.EvaluateAction(id, true, lockSettingsPolicy, withLock);
            Assert(managedBlocked.IsBlocked, $"[{id}] managed+DisableSettingsEditing must block");
        }

        // 5. Low-risk daily actions
        string[] lowRisk = ["classisland.showNotification", "SystemTools.SetVolume", "SystemTools.FullscreenClock", "SystemTools.OpenAppSettings"];
        foreach (var id in lowRisk)
        {
            var dec = AiActionSecurityPolicy.EvaluateAction(id, true, lockSettingsPolicy, withLock);
            Assert(!dec.IsBlocked && dec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.None && !dec.RequiresHostAuthorization,
                $"[{id}] low-risk action must not require auth or be blocked by DisableSettingsEditing");
        }

        // 6. High-risk input/window simulation actions require Admin
        string[] highRiskInputIds =
        [
            "SystemTools.SimulateKeyCombination",
            "SystemTools.SimulateKeyboard",
            "SystemTools.SimulateMouse",
            "SystemTools.ClickSimulation",
            "SystemTools.TypeContent",
            "SystemTools.AltF4",
            "SystemTools.WindowOperation",
            "SystemTools.EnterKey"
        ];
        foreach (var id in highRiskInputIds)
        {
            var dec = AiActionSecurityPolicy.EvaluateAction(id, false, openPolicy, withLock);
            Assert(!dec.IsBlocked && dec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin && dec.RequiresHostAuthorization,
                $"[{id}] must require Admin authorization");
            Assert(AiActionSecurityPolicy.EvaluateAction(id, true, lockSettingsPolicy, withLock).IsBlocked,
                $"[{id}] managed+DisableSettingsEditing must block");
        }

        // 7. Shortcut keys & unknown third-party actions follow EditSettingsAuthorizeLevel
        string[] otherIds = ["SystemTools.CtrlZ", "SystemTools.AltTab", "SystemTools.EscKey", "SystemTools.F11Key", "thirdparty.danger"];
        foreach (var id in otherIds)
        {
            var dec = AiActionSecurityPolicy.EvaluateAction(id, false, openPolicy, withLock);
            Assert(!dec.IsBlocked && dec.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.User, $"[{id}] must follow EditSettingsAuthorizeLevel");
            Assert(AiActionSecurityPolicy.EvaluateAction(id, true, lockSettingsPolicy, withLock).IsBlocked, $"[{id}] managed+DisableSettingsEditing must block");
        }

        // 7. Batch evaluation: max level and short-circuit block
        var b1 = AiActionSecurityPolicy.EvaluateBatch(["SystemTools.SetVolume", "classisland.settings"], false, openPolicy, withLock);
        Assert(!b1.IsBlocked && b1.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.User, "Low + User -> User");
        var b2 = AiActionSecurityPolicy.EvaluateBatch(["classisland.settings", "classisland.os.run"], false, openPolicy, withLock);
        Assert(!b2.IsBlocked && b2.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin, "User + Admin -> Admin");
        var b3 = AiActionSecurityPolicy.EvaluateBatch(["SystemTools.SetVolume", "classisland.os.run"], true, lockSettingsPolicy, withLock);
        Assert(b3.IsBlocked, "Batch containing any blocked action must be blocked");
    }

    private static void TestAiLocalRouteAndProfileAuthPolicy()
    {
        // High-risk or unknown parameterless actions must NOT bypass LLM safety rules.
        string[] disallowedDirect =
        [
            "classisland.app.quit",
            "SystemTools.ImmediateShutdown",
            "SystemTools.ImmediateRestart",
            "SystemTools.Sleep",
            "SystemTools.RestartAsAdmin",
            "thirdparty.unknown"
        ];
        foreach (var id in disallowedDirect)
        {
            Assert(!AiActionSecurityPolicy.IsDirectLocalRouteAllowed(id), $"Direct local route must block {id}");
        }

        string[] allowedDirect =
        [
            "SystemTools.ShowDesktop",
            "SystemTools.FullscreenClock",
            "SystemTools.ClearAllNotifications",
            "SystemTools.ShowAiChatDialog",
            "SystemTools.WakeUpVoiceConversationAi",
            "SystemTools.EnableMouse"
        ];
        foreach (var id in allowedDirect)
        {
            Assert(AiActionSecurityPolicy.IsDirectLocalRouteAllowed(id), $"Direct local route should allow {id}");
        }

        var openPolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy();
        var lockProfilePolicy = new ClassIsland.Shared.Models.Management.ManagementPolicy { DisableProfileEditing = true };
        var noLock = new ClassIsland.Shared.Models.Management.ManagementCredentialConfig { EditProfileAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.Admin };
        var withLockUser = new ClassIsland.Shared.Models.Management.ManagementCredentialConfig { UserCredential = "u", EditProfileAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.User };
        var withLockAdmin = new ClassIsland.Shared.Models.Management.ManagementCredentialConfig { AdminCredential = "a", EditProfileAuthorizeLevel = ClassIsland.Shared.Enums.AuthorizeLevel.Admin };

        Assert(AiActionSecurityPolicy.EvaluateProfilePatch(true, openPolicy, withLockAdmin).IsBlocked, "Server-managed must block profile patch");
        Assert(AiActionSecurityPolicy.EvaluateProfilePatch(false, lockProfilePolicy, withLockAdmin).IsBlocked, "DisableProfileEditing must block profile patch");
        Assert(!AiActionSecurityPolicy.EvaluateProfilePatch(false, openPolicy, noLock).RequiresHostAuthorization, "No credentials -> no host auth prompt");
        var pUser = AiActionSecurityPolicy.EvaluateProfilePatch(false, openPolicy, withLockUser);
        Assert(!pUser.IsBlocked && pUser.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.User && pUser.RequiresHostAuthorization, "Local lock User expected");
        var pAdmin = AiActionSecurityPolicy.EvaluateProfilePatch(false, openPolicy, withLockAdmin);
        Assert(!pAdmin.IsBlocked && pAdmin.RequiredAuthorizeLevel == ClassIsland.Shared.Enums.AuthorizeLevel.Admin && pAdmin.RequiresHostAuthorization, "Local lock Admin expected");
    }

    private static void TestAiAppSettings2BWhitelistAgainstHostSettings()
    {
        var hostDir = Environment.GetEnvironmentVariable("CLASSISLAND_SMOKE_HOST") ?? @"E:\ClassIsland-git-misha\ClassIsland.Desktop\bin\Debug\net10.0-windows10.0.19041.0";
        var hostDll = Path.Combine(hostDir, "ClassIsland.dll");
        Assert(File.Exists(hostDll), $"ClassIsland.dll not found: {hostDll}");

        var extraDictField = typeof(AiActionSecurityPolicy).GetField(
            "ExtraAllowedAppSettingDisplayNames",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingFieldException("ExtraAllowedAppSettingDisplayNames not found");
        var extraDict = (IReadOnlyDictionary<string, string>)extraDictField.GetValue(null)!;

        var alc = new System.Runtime.Loader.AssemblyLoadContext("ClassIslandSettingsCheck", isCollectible: true);
        try
        {
            alc.Resolving += (ctx, name) =>
            {
                var candidate = Path.Combine(hostDir, name.Name + ".dll");
                return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
            };
            var hostAsm = alc.LoadFromAssemblyPath(hostDll);
            var settingsType = hostAsm.GetType("ClassIsland.Models.Settings")
                ?? throw new TypeLoadException("ClassIsland.Models.Settings not found");
            var props = settingsType.GetProperties(
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.DeclaredOnly)
                .ToDictionary(p => p.Name, StringComparer.Ordinal);

            // The preview tag predates the independent color and theme controls.
            // The runtime catalog intersects its allowlist with real host properties.
            var optional = new[] { "MainWindowTheme", "IsMainWindowThemeOverrideEnabled",
                "MainWindowColorSource", "IsMainWindowColorSourceOverrideEnabled" };
            var missing = extraDict.Keys.Where(name => !props.ContainsKey(name)).ToArray();
            var tag = System.Diagnostics.FileVersionInfo.GetVersionInfo(hostDll).ProductVersion?
                .Contains("d62329d0", StringComparison.OrdinalIgnoreCase) == true;
            Assert(tag ? missing.Order().SequenceEqual(optional.Order()) : missing.Length == 0,
                $"Unexpected host settings contract: {string.Join(", ", missing)}");
            foreach (var name in extraDict.Keys.Except(missing))
            {
                Assert(props.TryGetValue(name, out var prop), $"2B whitelist property '{name}' does NOT exist on ClassIsland.Models.Settings!");
                Assert(prop!.SetMethod != null && prop.SetMethod.IsPublic, $"2B whitelist property '{name}' does NOT have a public setter!");
                var isObsolete = prop.GetCustomAttributes(inherit: false).Any(a => a.GetType().Name == "ObsoleteAttribute");
                Assert(!isObsolete, $"2B whitelist property '{name}' is marked [Obsolete]!");
                Assert(AiActionSecurityPolicy.IsAllowedAppSettingProperty(name, hasSettingsInfoAttribute: false), $"2B whitelist property '{name}' should be allowed!");
            }

            // 2. All official [SettingsInfo] properties must be allowed (expected 14).
            var attributedProps = props.Values
                .Where(p => p.SetMethod != null &&
                            !p.GetCustomAttributes(inherit: false).Any(a => a.GetType().Name == "ObsoleteAttribute") &&
                            p.GetCustomAttributes(inherit: false).Any(a => a.GetType().Name == "SettingsInfo"))
                .ToArray();
            Assert(attributedProps.Length == 14, $"Expected 14 [SettingsInfo] properties, found {attributedProps.Length}");
            foreach (var p in attributedProps)
            {
                Assert(AiActionSecurityPolicy.IsAllowedAppSettingProperty(p.Name, hasSettingsInfoAttribute: true),
                    $"Official [SettingsInfo] property '{p.Name}' must be allowed!");
            }

            // 3. Sensitive/internal properties must be strictly rejected (even if attributed).
            string[] mustBlock =
            [
                "IsDebugOptionsEnabled",
                "DebugPublicKeyOverride",
                "DebugPhainonRootUrlOverride",
                "SelectedProfile",
                "TrustedProfileIds",
                "IsAutomationEnabled",
                "CurrentAutomationConfig",
                "IgnoreSslForPluginMirrors",
                "PluginIndexes",
                "SettingsOverlays",
                "SplashCustomText",
                "NotificationSpeechCustomSmgTokenSource",
                "DiagnosticStartupCount",
                "LastWeatherInfo",
                "IsWindowCaptureBlockingEnabled"
            ];
            foreach (var name in mustBlock)
            {
                Assert(!AiActionSecurityPolicy.IsAllowedAppSettingProperty(name, hasSettingsInfoAttribute: false),
                    $"Sensitive/internal property '{name}' MUST be blocked!");
                if (name is not "DiagnosticStartupCount" and not "LastWeatherInfo")
                {
                    Assert(!AiActionSecurityPolicy.IsAllowedAppSettingProperty(name, hasSettingsInfoAttribute: true),
                        $"Sensitive property '{name}' MUST be blocked even if attributed!");
                }
            }

            Console.WriteLine($"       Verified {attributedProps.Length} official [SettingsInfo] + {extraDict.Count - missing.Length} curated 2B properties against host ClassIsland.Models.Settings ({props.Count} declared).");
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void TestFrameOwnership(Mat sample)
    {
        using var camera = new CameraCaptureService();
        var deliver = typeof(CameraCaptureService).GetMethod("DeliverFrame",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var calls = 0;
        void Consume(object? sender, Mat frame)
        {
            using (frame)
            {
                Assert(ReferenceEquals(sender, camera) && !frame.Empty() && frame.Data != sample.Data,
                    "Expected an independent clone for each subscriber.");
                calls++;
            }
        }
        camera.FrameCaptured += Consume;
        camera.FrameCaptured += Consume;
        deliver.Invoke(camera, [sample]);
        camera.FrameCaptured -= Consume;
        deliver.Invoke(camera, [sample]);
        camera.FrameCaptured -= Consume;
        deliver.Invoke(camera, [sample]);
        Assert(calls == 3 && !sample.Empty(), "Incorrect event lifetime or shared frame disposal.");
    }

    private static async Task TestRealOnnxChinesePathAsync(string zipPath, string? faceImagePath)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"SystemTools_测试中文路径_{Guid.NewGuid():N}", "人脸识别依赖");
        try
        {
            InvokeInstallArchive(zipPath, tempRoot);
            Assert(DependencyPaths.HasFaceRecognitionDependencies(tempRoot), "Installed archive missing required files");

            var marker = Path.Combine(tempRoot, DependencyPaths.PendingFaceCleanupMarkerFileName);
            var managed = Path.Combine(tempRoot, "OpenCvSharp.dll");
            var model = Path.Combine(tempRoot, "Models", DependencyPaths.FaceDetectionModelFileName);
            using (var mapped = File.OpenRead(managed))
            {
                Assert(DependencyPaths.RemoveFaceRecognitionDependencies(out var pending, tempRoot) && pending,
                    "A mapped DLL must schedule cleanup.");
                Assert(File.Exists(marker) && !File.Exists(model), "Cleanup marker or model state incorrect.");
                using (var lockedMarker = File.OpenRead(marker))
                {
                    try
                    {
                        InvokeInstallArchive(zipPath, tempRoot);
                        throw new InvalidOperationException("Installer succeeded with a locked pending marker.");
                    }
                    catch (IOException) { }
                    Assert(File.Exists(marker) && !File.Exists(model), "Failed install did not roll back.");
                }
                InvokeInstallArchive(zipPath, tempRoot);
                Assert(!File.Exists(marker), "Reinstall did not clear pending deletion.");
            }
            DependencyPaths.CleanupLegacyDlibDependencies(tempRoot);
            Assert(DependencyPaths.HasFaceRecognitionDependencies(tempRoot), "Startup deleted the repaired installation.");
            using (var damaged = File.OpenWrite(model)) damaged.WriteByte(0xFF);
            using (var invalidModel = new FaceRecognitionService(tempRoot))
                Assert(!invalidModel.Initialize() && invalidModel.LastError?.Contains("完整性") == true,
                    "Modified model must fail before inference.");
            InvokeInstallArchive(zipPath, tempRoot);

            var sizeMb = DependencyPaths.GetFaceRecognitionInstalledBytes(tempRoot) / (1024.0 * 1024.0);
            Console.WriteLine($"       Installed ONNX bundle size: {sizeMb:F2} MB into {tempRoot}");

            // Ensure OpenCvSharpExtern resolves from installed directory.
            using var service = new FaceRecognitionService(tempRoot);
            Assert(service.IsModelAvailable, "IsModelAvailable returned false");
            var initOk = service.Initialize();
            Assert(initOk, $"Initialize failed: {service.LastError}");

            // Blank frame -> NoFace
            using var blank = new Mat(480, 640, MatType.CV_8UC3, Scalar.Black);
            TestFrameOwnership(blank);
            var blankResult = service.ExtractFace(blank);
            Assert(blankResult.Status == FaceExtractStatus.NoFace, $"Expected NoFace on blank frame, got {blankResult.Status}");

            // High-resolution blank frame (1920x1080) -> tests resize + pad path
            using var hdBlank = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(128));
            var hdResult = service.ExtractFace(hdBlank);
            Assert(hdResult.Status == FaceExtractStatus.NoFace, $"Expected NoFace on HD blank frame, got {hdResult.Status}");

            // SFace direct forward test on two distinct 112x112 synthetic patches
            using var patchA = new Mat(112, 112, MatType.CV_8UC3, new Scalar(80, 120, 180));
            Cv2.Circle(patchA, new OpenCvSharp.Point(38, 52), 8, new Scalar(20, 20, 20), -1);
            Cv2.Circle(patchA, new OpenCvSharp.Point(74, 52), 8, new Scalar(20, 20, 20), -1);
            Cv2.Line(patchA, new OpenCvSharp.Point(42, 92), new OpenCvSharp.Point(70, 92), new Scalar(30, 30, 150), 3);

            var embA1 = service.ExtractEmbeddingFromAligned112(patchA);
            var embA2 = service.ExtractEmbeddingFromAligned112(patchA);
            using var patchB = new Mat(112, 112, MatType.CV_8UC3, new Scalar(200, 90, 40));
            Cv2.Rectangle(patchB, new Rect(20, 20, 72, 72), new Scalar(15, 220, 40), -1);
            var embB = service.ExtractEmbeddingFromAligned112(patchB);
            Assert(embA1 != null && embA2 != null && embB != null, "SFace returned null embedding");
            Assert(embA1!.Length == 128 && embB!.Length == 128, $"Expected 128-dim embedding, got {embA1.Length}");

            var norm = Math.Sqrt(embA1.Sum(x => (double)x * x));
            Assert(Math.Abs(norm - 1.0) < 1e-4, $"Expected L2-normalized embedding (norm~1), got {norm}");

            var sameSim = FaceRecognitionService.ComputeCosineSimilarity(embA1, embA2!);
            var diffSim = FaceRecognitionService.ComputeCosineSimilarity(embA1, embB!);
            Assert(sameSim > 0.9999, $"Expected deterministic self similarity ~1.0, got {sameSim}");
            Assert(diffSim < sameSim, $"Expected distinct patches similarity < self similarity, got diff={diffSim}");

            using var host = new FaceRecognitionRuntimeHost();
            await host.TryUnloadAsync();
            Console.WriteLine($"       YuNet + SFace ONNX verified from Chinese path (norm={norm:F5}, selfSim={sameSim:F5}, diffSim={diffSim:F5}).");

            if (!string.IsNullOrWhiteSpace(faceImagePath) && File.Exists(faceImagePath))
            {
                using var realImg = Cv2.ImRead(faceImagePath, ImreadModes.Color);
                Assert(!realImg.Empty(), $"Failed to read face image: {faceImagePath}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var r1 = service.ExtractFace(realImg, rejectMultipleFaces: false);
                sw.Stop();
                Console.WriteLine($"       Real face detect+align+embed: status={r1.Status}, count={r1.FaceCount}, conf={r1.Confidence:F3}, box={r1.PrimaryFace}, time={sw.ElapsedMilliseconds}ms");
                Assert(r1.Status == FaceExtractStatus.Success && r1.Encoding != null, $"Real face extraction failed: {r1.Status} {r1.ErrorMessage}");

                using var brightened = new Mat();
                realImg.ConvertTo(brightened, -1, 1.15, 18);
                var r2 = service.ExtractFace(brightened, rejectMultipleFaces: false);
                Assert(r2.Status == FaceExtractStatus.Success && r2.Encoding != null, $"Brightened face extraction failed: {r2.Status}");
                var brightenedSim = FaceRecognitionService.ComputeCosineSimilarity(r1.Encoding!, r2.Encoding!);

                using var flipped = new Mat();
                Cv2.Flip(realImg, flipped, FlipMode.Y);
                var r3 = service.ExtractFace(flipped, rejectMultipleFaces: false);
                Assert(r3.Status == FaceExtractStatus.Success && r3.Encoding != null, $"Flipped face extraction failed: {r3.Status}");
                var flippedSim = FaceRecognitionService.ComputeCosineSimilarity(r1.Encoding!, r3.Encoding!);

                var patchSim = FaceRecognitionService.ComputeCosineSimilarity(r1.Encoding!, embB!);
                Console.WriteLine($"       Similarities: brightened={brightenedSim:F4}, flipped={flippedSim:F4}, vsSynthetic={patchSim:F4}");
                Assert(brightenedSim >= 0.70, $"Expected brightened same-face similarity >= 0.70, got {brightenedSim:F4}");
                Assert(flippedSim >= 0.50, $"Expected flipped same-face similarity >= 0.50, got {flippedSim:F4}");
                Assert(patchSim < FaceRecognitionService.DefaultSimilarityThreshold, $"Expected unrelated patch similarity < threshold, got {patchSim:F4}");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(Path.GetDirectoryName(tempRoot)!))
                    Directory.Delete(Path.GetDirectoryName(tempRoot)!, true);
            }
            catch
            {
                // Native DLL may stay mapped on Windows during process lifetime.
            }
        }
    }
}
