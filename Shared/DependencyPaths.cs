using ClassIsland.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace SystemTools.Shared;

public enum SpeechRecognitionModelKind
{
    Unknown,
    Vosk,
    SenseVoice
}

public sealed record SpeechRecognitionModelInfo(
    string Directory,
    string? Name,
    SpeechRecognitionModelKind Kind);

public sealed record LegacyFaceDependencyCleanupResult(
    bool CleanedAny,
    int RemovedFileCount,
    long FreedBytes,
    bool HadPendingFullCleanup);

public static class DependencyPaths
{
    private const string CacheFolderName = "Cache";
    private const string DependencyFolderName = "SystemTools";
    private const string SpeechModelMarkerFileName = "copyright.txt";
    private const string SpeechModelMarkerPrefix = "Officially certified by SystemTools";

    public const string FaceDetectionModelFileName = "face_detection_yunet_2023mar.onnx";
    public const string FaceRecognitionModelFileName = "face_recognition_sface_2021dec.onnx";
    public const string FaceModelVersionId = "opencv.sface.2021dec";
    public const string PendingFaceCleanupMarkerFileName = ".face-deps-cleanup-pending";

    public const long MinFaceDetectionModelBytes = 50L * 1024L;
    public const long MinFaceRecognitionModelBytes = 1024L * 1024L;

    private static readonly string[] LegacyFaceRootFileNames =
    [
        "DlibDotNet.dll",
        "OpenCvSharp.Extensions.dll",
        "FaceModels.zip"
    ];

    private static readonly string[] LegacyFaceNativeFileNames =
    [
        "DlibDotNetNative.dll",
        "DlibDotNetNativeDnn.dll",
        "opencv_videoio_ffmpeg490_64.dll"
    ];

    private static readonly string[] LegacyFaceModelFileNames =
    [
        "shape_predictor_68_face_landmarks.dat",
        "dlib_face_recognition_resnet_model_v1.dat",
        "haarcascade_frontalface_default.xml"
    ];

    private static bool _initialized;
    private static readonly object SyncRoot = new();
    private static readonly HashSet<Assembly> RegisteredNativeResolverAssemblies = [];
    private static string[] _activeNativeSearchDirectories = [];

    public static string GetDependencyRoot(string pluginFolder)
    {
        if (string.IsNullOrWhiteSpace(pluginFolder))
        {
            throw new ArgumentException("Plugin folder cannot be empty.", nameof(pluginFolder));
        }

        return Path.GetFullPath(Path.Combine(pluginFolder, "..", "..", CacheFolderName, DependencyFolderName));
    }

    public static string GetDependencyRoot()
    {
        if (!string.IsNullOrWhiteSpace(CommonDirectories.AppCacheFolderPath))
        {
            return Path.GetFullPath(Path.Combine(CommonDirectories.AppCacheFolderPath, DependencyFolderName));
        }

        return GetDependencyRoot(GlobalConstants.Information.PluginFolder);
    }

    public static string? GetLegacyRelativeDependencyRoot()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(GlobalConstants.Information.PluginFolder))
            {
                return null;
            }

            return GetDependencyRoot(GlobalConstants.Information.PluginFolder);
        }
        catch
        {
            return null;
        }
    }

    public static string GetFfmpegPath() => Path.Combine(GetDependencyRoot(), "ffmpeg.exe");

    public static string? FindSpeechRecognitionModelDirectory()
    {
        var root = GetDependencyRoot();
        if (!Directory.Exists(root))
        {
            return null;
        }

        var preferredNames = new[]
        {
            "SenseVoiceSmall ONNX (INT8 Quantized)",
            "SenseVoiceModel",
            "sensevoice",
            "VoskModel",
            "vosk-model",
            "model",
            "vosk-model-small-en-us",
            "vosk-model-en-us",
            "vosk-model-small-cn-0.22",
            "vosk-model-small-cn",
            "vosk-model-cn"
        };
        foreach (var name in preferredNames)
        {
            var candidate = Path.Combine(root, name);
            if (IsSpeechRecognitionModelDirectory(candidate))
            {
                return candidate;
            }
        }

        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(IsSpeechRecognitionModelDirectory);
    }

    public static string? FindSpeechRecognitionWorkerPath()
    {
        var rootCandidate = Path.Combine(
            GetDependencyRoot(),
            "VoskWorker",
            "SystemTools.VoskWorker.exe");
        if (IsSpeechRecognitionWorkerInstallation(rootCandidate))
        {
            return rootCandidate;
        }

        var modelDirectory = FindSpeechRecognitionModelDirectory();
        if (modelDirectory is not null)
        {
            var modelCandidate = Path.Combine(
                modelDirectory,
                "VoskWorker",
                "SystemTools.VoskWorker.exe");
            if (IsSpeechRecognitionWorkerInstallation(modelCandidate))
            {
                return modelCandidate;
            }
        }

        var pluginCandidate = Path.Combine(
            GlobalConstants.Information.PluginFolder,
            "VoskWorker",
            "SystemTools.VoskWorker.exe");
        return IsSpeechRecognitionWorkerInstallation(pluginCandidate) ? pluginCandidate : null;
    }

    public static string GetDownloadedSpeechRecognitionWorkerDirectory() =>
        Path.Combine(GetDependencyRoot(), "VoskWorker");

    public static bool HasDownloadedSpeechRecognitionWorker()
    {
        try
        {
            return IsSpeechRecognitionWorkerInstallationDirectory(
                GetDownloadedSpeechRecognitionWorkerDirectory());
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSpeechRecognitionWorkerInstallationDirectory(string directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        IsSpeechRecognitionWorkerInstallation(
            Path.Combine(directory, "SystemTools.VoskWorker.exe"));

    public static (bool IsAvailable, string Message) CheckSpeechRecognitionDependencies()
    {
        try
        {
            var modelDirectory = FindSpeechRecognitionModelDirectory();
            if (modelDirectory is null)
            {
                return (false, $"找不到经过认证的语音识别模型。请将模型放入 {GetDependencyRoot()} 下。");
            }

            var model = GetSpeechRecognitionModelInfo(modelDirectory);
            if (model is null || model.Kind == SpeechRecognitionModelKind.Unknown)
            {
                return (false, "无法识别当前语音模型类型，请检查 copyright.txt 中的模型名称和模型文件。");
            }

            if (model.Kind == SpeechRecognitionModelKind.SenseVoice)
            {
                var requiredFiles = new[] { "model_quant.onnx", "am.mvn", "tokens.json", "config.yaml" };
                var missingFile = requiredFiles.FirstOrDefault(fileName =>
                    !File.Exists(Path.Combine(modelDirectory, fileName)));
                if (missingFile is not null)
                {
                    return (false, $"SenseVoice 模型文件不完整，缺少 {missingFile}。");
                }
            }

            if (FindSpeechRecognitionWorkerPath() is null)
            {
                return (false, $"找不到语音识别工作进程。请确认 VoskWorker 文件夹位于 {GetDependencyRoot()} 或插件目录下。");
            }

            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, $"检查语音识别依赖失败：{ex.Message}");
        }
    }

    public static SpeechRecognitionModelInfo? GetSpeechRecognitionModelInfo(string modelDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelDirectory))
        {
            return null;
        }

        var markerPath = Path.Combine(modelDirectory, SpeechModelMarkerFileName);
        if (!TryReadSpeechModelMarker(markerPath, out var markerContent))
        {
            return null;
        }

        var firstLineEnd = markerContent.IndexOfAny(['\r', '\n']);
        var firstLine = firstLineEnd >= 0 ? markerContent[..firstLineEnd] : markerContent;
        var modelName = firstLine[SpeechModelMarkerPrefix.Length..]
            .Trim()
            .TrimStart('-', ':', '：')
            .Trim();
        var kind = GetSpeechRecognitionModelKind(modelDirectory, modelName);
        return new SpeechRecognitionModelInfo(
            modelDirectory,
            string.IsNullOrWhiteSpace(modelName) ? null : modelName,
            kind);
    }

    public static string? GetSpeechRecognitionModelName(string modelDirectory) =>
        GetSpeechRecognitionModelInfo(modelDirectory)?.Name;

    public static string? FindVoskModelDirectory() => FindSpeechRecognitionModelDirectory();

    public static string? FindVoskWorkerPath() => FindSpeechRecognitionWorkerPath();

    public static (bool IsAvailable, string Message) CheckVoskDependencies() =>
        CheckSpeechRecognitionDependencies();

    public static string? GetVoskModelName(string modelDirectory) =>
        GetSpeechRecognitionModelName(modelDirectory);

    public static string GetSpeechRecognitionModelDirectory(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName) ||
            modelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            modelName is "." or "..")
        {
            throw new ArgumentException("Speech recognition model name is invalid.", nameof(modelName));
        }

        return Path.Combine(GetDependencyRoot(), modelName);
    }

    public static bool IsSpeechRecognitionModelInstalled(string modelName)
    {
        try
        {
            var directory = GetSpeechRecognitionModelDirectory(modelName);
            var info = GetSpeechRecognitionModelInfo(directory);
            if (info is null || info.Kind == SpeechRecognitionModelKind.Unknown)
            {
                return false;
            }

            return info.Kind switch
            {
                SpeechRecognitionModelKind.SenseVoice => LooksLikeSenseVoiceModel(directory) &&
                                                         File.Exists(Path.Combine(directory, "config.yaml")),
                SpeechRecognitionModelKind.Vosk => LooksLikeVoskModel(directory),
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private static SpeechRecognitionModelKind GetSpeechRecognitionModelKind(
        string modelDirectory,
        string modelName)
    {
        if (modelName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase))
        {
            return SpeechRecognitionModelKind.SenseVoice;
        }

        if (modelName.Contains("Vosk", StringComparison.OrdinalIgnoreCase))
        {
            return SpeechRecognitionModelKind.Vosk;
        }

        if (LooksLikeSenseVoiceModel(modelDirectory))
        {
            return SpeechRecognitionModelKind.SenseVoice;
        }

        if (LooksLikeVoskModel(modelDirectory))
        {
            return SpeechRecognitionModelKind.Vosk;
        }

        return SpeechRecognitionModelKind.Unknown;
    }

    private static bool LooksLikeSenseVoiceModel(string path) =>
        File.Exists(Path.Combine(path, "model_quant.onnx")) &&
        File.Exists(Path.Combine(path, "am.mvn")) &&
        File.Exists(Path.Combine(path, "tokens.json"));

    private static bool LooksLikeVoskModel(string path) =>
        Directory.Exists(Path.Combine(path, "am")) &&
        Directory.Exists(Path.Combine(path, "conf")) &&
        Directory.Exists(Path.Combine(path, "graph"));

    private static bool IsSpeechRecognitionModelDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        var markerPath = Path.Combine(path, SpeechModelMarkerFileName);
        if (!File.Exists(markerPath))
        {
            return false;
        }

        return TryReadSpeechModelMarker(markerPath, out _);
    }

    private static bool TryReadSpeechModelMarker(string markerPath, out string markerContent)
    {
        markerContent = string.Empty;
        try
        {
            markerContent = File.ReadAllText(markerPath).Trim();
            return markerContent.StartsWith(SpeechModelMarkerPrefix, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSpeechRecognitionWorkerInstallation(string executablePath)
    {
        var directory = Path.GetDirectoryName(executablePath);
        return directory is not null &&
               File.Exists(executablePath) &&
               File.Exists(Path.Combine(directory, "SystemTools.VoskWorker.dll")) &&
               File.Exists(Path.Combine(directory, "Vosk.dll")) &&
               File.Exists(Path.Combine(directory, "libvosk.dll")) &&
               File.Exists(Path.Combine(directory, "Microsoft.ML.OnnxRuntime.dll")) &&
               File.Exists(Path.Combine(directory, "onnxruntime.dll")) &&
               File.Exists(Path.Combine(directory, "KaldiNativeFbankSharp.dll")) &&
               File.Exists(Path.Combine(directory, "kaldi-native-fbank.dll")) &&
               File.Exists(Path.Combine(directory, "hostfxr.dll")) &&
               File.Exists(Path.Combine(directory, "coreclr.dll"));
    }

    public static string GetFaceModelsDirectory() => Path.Combine(GetDependencyRoot(), "Models");

    public static string GetDependencyFile(string fileName) => Path.Combine(GetDependencyRoot(), fileName);

    public static bool HasFfmpegDependency()
    {
        try
        {
            return File.Exists(GetFfmpegPath());
        }
        catch
        {
            return false;
        }
    }

    public static bool HasFaceRecognitionDependencies()
    {
        try
        {
            return HasFaceRecognitionDependencies(GetDependencyRoot());
        }
        catch
        {
            return false;
        }
    }

    public static bool HasFaceRecognitionDependencies(string dependencyRoot)
    {
        try
        {
            return GetMissingFaceRecognitionDependencies(dependencyRoot).Count == 0;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<string> GetMissingFaceRecognitionDependencies(string dependencyRoot)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(dependencyRoot) || !Directory.Exists(dependencyRoot))
        {
            missing.Add("依赖根目录");
            return missing;
        }

        var modelsDir = Path.Combine(dependencyRoot, "Models");
        var detectionModel = Path.Combine(modelsDir, FaceDetectionModelFileName);
        var recognitionModel = Path.Combine(modelsDir, FaceRecognitionModelFileName);
        var managedOpenCv = Path.Combine(dependencyRoot, "OpenCvSharp.dll");

        if (!FileMeetsMinSize(detectionModel, MinFaceDetectionModelBytes))
        {
            missing.Add($"Models/{FaceDetectionModelFileName}");
        }

        if (!FileMeetsMinSize(recognitionModel, MinFaceRecognitionModelBytes))
        {
            missing.Add($"Models/{FaceRecognitionModelFileName}");
        }

        if (!FileMeetsMinSize(managedOpenCv, 1))
        {
            missing.Add("OpenCvSharp.dll");
        }

        var nativeDirectories = GetFaceRecognitionNativeDirectories(dependencyRoot);
        var hasNativeExtern = nativeDirectories.Any(dir =>
            FileMeetsMinSize(Path.Combine(dir, "OpenCvSharpExtern.dll"), 1));
        if (!hasNativeExtern)
        {
            missing.Add("OpenCvSharpExtern.dll");
        }

        return missing;
    }

    public static string[] GetFaceRecognitionRequiredPaths() => GetFaceRecognitionRequiredPaths(GetDependencyRoot());

    private static string[] GetFaceRecognitionRequiredPaths(string dependencyRoot)
    {
        return
        [
            Path.Combine(dependencyRoot, "Models"),
            Path.Combine(dependencyRoot, "Models", FaceDetectionModelFileName),
            Path.Combine(dependencyRoot, "Models", FaceRecognitionModelFileName),
            Path.Combine(dependencyRoot, "OpenCvSharp.dll"),
            Path.Combine(dependencyRoot, "runtimes", GetCurrentRuntimeIdentifier(), "native", "OpenCvSharpExtern.dll")
        ];
    }

    public static bool IsLegacyOrUnusedFaceFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var baseName = Path.GetFileName(fileName);
        return LegacyFaceRootFileNames.Contains(baseName, StringComparer.OrdinalIgnoreCase) ||
               LegacyFaceNativeFileNames.Contains(baseName, StringComparer.OrdinalIgnoreCase) ||
               LegacyFaceModelFileNames.Contains(baseName, StringComparer.OrdinalIgnoreCase);
    }

    public static long GetFaceRecognitionInstalledBytes() => GetFaceRecognitionInstalledBytes(GetDependencyRoot());

    public static long GetFaceRecognitionInstalledBytes(string dependencyRoot)
    {
        if (string.IsNullOrWhiteSpace(dependencyRoot) || !Directory.Exists(dependencyRoot))
        {
            return 0;
        }

        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in EnumerateCurrentFaceDependencyFiles(dependencyRoot))
        {
            var full = Path.GetFullPath(path);
            if (!seen.Add(full))
            {
                continue;
            }

            try
            {
                total += new FileInfo(full).Length;
            }
            catch
            {
                // 忽略瞬时读取异常。
            }
        }

        return total;
    }

    public static LegacyFaceDependencyCleanupResult CleanupLegacyDlibDependencies(string? overrideRoot = null)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            roots.Add(Path.GetFullPath(overrideRoot));
        }
        else
        {
            roots.Add(GetDependencyRoot());
            var legacyRoot = GetLegacyRelativeDependencyRoot();
            if (!string.IsNullOrWhiteSpace(legacyRoot) &&
                !roots.Any(r => string.Equals(r, Path.GetFullPath(legacyRoot), StringComparison.OrdinalIgnoreCase)))
            {
                roots.Add(Path.GetFullPath(legacyRoot));
            }
        }

        var removedCount = 0;
        long freedBytes = 0;
        var hadPendingFullCleanup = false;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var markerPath = Path.Combine(root, PendingFaceCleanupMarkerFileName);
            if (File.Exists(markerPath))
            {
                hadPendingFullCleanup = true;
                var pendingResult = RemoveFaceRecognitionDependenciesCore(root, writeMarkerOnLocked: false);
                removedCount += pendingResult.RemovedCount;
                freedBytes += pendingResult.FreedBytes;
                if (!pendingResult.HasLockedFiles)
                {
                    TryDeleteFile(markerPath, out _);
                }
            }

            foreach (var filePath in EnumerateLegacyFaceFiles(root))
            {
                if (TryDeleteFile(filePath, out var length))
                {
                    removedCount++;
                    freedBytes += length;
                }
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".FaceModels.extracting-", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".FaceModels.backup-", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var bytes = CalculateDirectorySize(dir);
                        Directory.Delete(dir, true);
                        freedBytes += bytes;
                        removedCount++;
                    }
                    catch
                    {
                        // 忽略残留临时目录删除失败。
                    }
                }
            }

            CleanupEmptyFaceDirectories(root);
        }

        return new LegacyFaceDependencyCleanupResult(
            removedCount > 0 || hadPendingFullCleanup,
            removedCount,
            freedBytes,
            hadPendingFullCleanup);
    }

    public static bool RemoveFaceRecognitionDependencies(
        out bool requiresRestartForLockedNativeFiles,
        string? overrideRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(overrideRoot)
            ? GetDependencyRoot()
            : Path.GetFullPath(overrideRoot);

        if (!Directory.Exists(root))
        {
            requiresRestartForLockedNativeFiles = false;
            return true;
        }

        var result = RemoveFaceRecognitionDependenciesCore(root, writeMarkerOnLocked: true);
        requiresRestartForLockedNativeFiles = result.HasLockedFiles;
        return result.Success;
    }

    private static (bool Success, int RemovedCount, long FreedBytes, bool HasLockedFiles)
        RemoveFaceRecognitionDependenciesCore(string root, bool writeMarkerOnLocked)
    {
        var removedCount = 0;
        long freedBytes = 0;
        var hasLocked = false;
        var anyFailed = false;

        var targets = EnumerateCurrentFaceDependencyFiles(root)
            .Concat(EnumerateLegacyFaceFiles(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var path in targets)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            if (TryDeleteFile(path, out var length))
            {
                removedCount++;
                freedBytes += length;
            }
            else
            {
                hasLocked = true;
                anyFailed = true;
            }
        }

        CleanupEmptyFaceDirectories(root);

        if (hasLocked && writeMarkerOnLocked)
        {
            try
            {
                File.WriteAllText(Path.Combine(root, PendingFaceCleanupMarkerFileName), DateTimeOffset.UtcNow.ToString("O"));
            }
            catch
            {
                // 忽略标记写入失败。
            }
        }

        return (!anyFailed || hasLocked, removedCount, freedBytes, hasLocked);
    }

    private static IEnumerable<string> EnumerateCurrentFaceDependencyFiles(string root)
    {
        var modelsDir = Path.Combine(root, "Models");
        var detectionModel = Path.Combine(modelsDir, FaceDetectionModelFileName);
        var recognitionModel = Path.Combine(modelsDir, FaceRecognitionModelFileName);
        if (File.Exists(detectionModel))
        {
            yield return detectionModel;
        }

        if (File.Exists(recognitionModel))
        {
            yield return recognitionModel;
        }

        var managedOpenCv = Path.Combine(root, "OpenCvSharp.dll");
        if (File.Exists(managedOpenCv))
        {
            yield return managedOpenCv;
        }

        var rootExtern = Path.Combine(root, "OpenCvSharpExtern.dll");
        if (File.Exists(rootExtern))
        {
            yield return rootExtern;
        }

        var runtimesDir = Path.Combine(root, "runtimes");
        if (Directory.Exists(runtimesDir))
        {
            foreach (var file in Directory.EnumerateFiles(runtimesDir, "OpenCvSharpExtern.dll", SearchOption.AllDirectories))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<string> EnumerateLegacyFaceFiles(string root)
    {
        foreach (var fileName in LegacyFaceRootFileNames)
        {
            var path = Path.Combine(root, fileName);
            if (File.Exists(path))
            {
                yield return path;
            }
        }

        var modelsDir = Path.Combine(root, "Models");
        if (Directory.Exists(modelsDir))
        {
            foreach (var fileName in LegacyFaceModelFileNames)
            {
                var path = Path.Combine(modelsDir, fileName);
                if (File.Exists(path))
                {
                    yield return path;
                }
            }
        }

        foreach (var nativeName in LegacyFaceNativeFileNames)
        {
            var rootNative = Path.Combine(root, nativeName);
            if (File.Exists(rootNative))
            {
                yield return rootNative;
            }
        }

        var runtimesDir = Path.Combine(root, "runtimes");
        if (Directory.Exists(runtimesDir))
        {
            foreach (var file in Directory.EnumerateFiles(runtimesDir, "*", SearchOption.AllDirectories))
            {
                var baseName = Path.GetFileName(file);
                if (LegacyFaceNativeFileNames.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
        }
    }

    private static void CleanupEmptyFaceDirectories(string root)
    {
        TryDeleteEmptyDirectory(Path.Combine(root, "Models"));

        var runtimesDir = Path.Combine(root, "runtimes");
        if (!Directory.Exists(runtimesDir))
        {
            return;
        }

        foreach (var subDir in Directory.GetDirectories(runtimesDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(p => p.Length))
        {
            TryDeleteEmptyDirectory(subDir);
        }

        TryDeleteEmptyDirectory(runtimesDir);
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch
        {
            // 忽略目录占用。
        }
    }

    private static bool TryDeleteFile(string path, out long deletedBytes)
    {
        deletedBytes = 0;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            deletedBytes = new FileInfo(path).Length;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long CalculateDirectorySize(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(file =>
                {
                    try { return new FileInfo(file).Length; }
                    catch { return 0L; }
                });
        }
        catch
        {
            return 0L;
        }
    }

    private static bool FileMeetsMinSize(string path, long minBytes)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            return new FileInfo(path).Length >= minBytes;
        }
        catch
        {
            return false;
        }
    }

    internal static string GetCurrentRuntimeIdentifier() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "win-x86",
        Architecture.Arm64 => "win-arm64",
        _ => "win-x64"
    };

    private static string[] GetFaceRecognitionNativeDirectories(string dependencyRoot)
    {
        var runtimeIdentifier = GetCurrentRuntimeIdentifier();
        return
        [
            Path.Combine(dependencyRoot, "runtimes", runtimeIdentifier, "native"),
            Path.Combine(dependencyRoot, "runtimes", "win", "native"),
            Path.Combine(dependencyRoot, "runtimes"),
            dependencyRoot
        ];
    }

    public static void EnsureDependencyDirectories()
    {
        Directory.CreateDirectory(GetDependencyRoot());
    }

    public static void InitializeResolvers()
    {
        lock (SyncRoot)
        {
            if (_initialized)
            {
                RefreshResolversCore();
                return;
            }

            EnsureDependencyDirectories();
            AppDomain.CurrentDomain.AssemblyResolve += ResolveManagedAssembly;
            RefreshResolversCore();
            _initialized = true;
        }
    }

    public static void RefreshResolvers()
    {
        lock (SyncRoot)
        {
            if (!_initialized)
            {
                InitializeResolvers();
                return;
            }

            RefreshResolversCore();
        }
    }

    private static void RefreshResolversCore()
    {
        var dependencyRoot = GetDependencyRoot();
        var searchDirectories = GetFaceRecognitionNativeDirectories(dependencyRoot)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _activeNativeSearchDirectories = searchDirectories;
        PreloadManagedAssemblies(dependencyRoot);
        RegisterNativeResolversForLoadedAssemblies();
    }

    private static Assembly? ResolveManagedAssembly(object? sender, ResolveEventArgs args)
    {
        var assemblyName = new AssemblyName(args.Name).Name;
        // 严格白名单：仅允许从缓存目录加载 OpenCvSharp，防止任意托管 DLL 劫持。
        if (!string.Equals(assemblyName, "OpenCvSharp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidate = Path.Combine(GetDependencyRoot(), "OpenCvSharp.dll");
        if (!File.Exists(candidate))
        {
            return null;
        }

        var loaded = LoadAssembly(candidate);
        TryRegisterNativeResolver(loaded);
        return loaded;
    }

    private static void PreloadManagedAssemblies(string dependencyRoot)
    {
        var openCvPath = Path.Combine(dependencyRoot, "OpenCvSharp.dll");
        if (File.Exists(openCvPath))
        {
            var assembly = LoadAssembly(openCvPath);
            TryRegisterNativeResolver(assembly);
        }
    }

    private static void RegisterNativeResolversForLoadedAssemblies()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.Equals(name, "OpenCvSharp", StringComparison.OrdinalIgnoreCase))
            {
                TryRegisterNativeResolver(assembly);
            }
        }
    }

    private static void TryRegisterNativeResolver(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        if (!string.Equals(name, "OpenCvSharp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (SyncRoot)
        {
            if (!RegisteredNativeResolverAssemblies.Add(assembly))
            {
                return;
            }
        }

        try
        {
            NativeLibrary.SetDllImportResolver(assembly, ResolveNativeLibrary);
        }
        catch (InvalidOperationException)
        {
            // 若宿主或其他模块已注册过解析器，仅将原生运行库子目录追加到 PATH 末尾兜底，
            // 绝不将缓存根目录前置写入 PATH。
            AppendNativeFallbackPath(GetDependencyRoot());
        }
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        // 严格白名单：仅解析 OpenCvSharpExtern 原生库。
        if (!string.Equals(libraryName, "OpenCvSharpExtern", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(libraryName, "OpenCvSharpExtern.dll", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        var dirs = _activeNativeSearchDirectories;
        if (dirs.Length == 0)
        {
            return IntPtr.Zero;
        }

        var candidateFileNames = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? new[] { libraryName }
            : new[] { libraryName + ".dll", libraryName };

        foreach (var dir in dirs)
        {
            foreach (var fileName in candidateFileNames)
            {
                var fullPath = Path.Combine(dir, fileName);
                if (File.Exists(fullPath) && NativeLibrary.TryLoad(fullPath, out var handle))
                {
                    return handle;
                }
            }
        }

        return IntPtr.Zero;
    }

    private static Assembly LoadAssembly(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var targetContext = AssemblyLoadContext.GetLoadContext(typeof(DependencyPaths).Assembly)
                            ?? AssemblyLoadContext.Default;
        return targetContext.Assemblies.FirstOrDefault(a =>
                   string.Equals(a.Location, fullPath, StringComparison.OrdinalIgnoreCase))
               ?? targetContext.LoadFromAssemblyPath(fullPath);
    }

    private static void AppendNativeFallbackPath(string dependencyRoot)
    {
        var nativeDir = Path.Combine(dependencyRoot, "runtimes", GetCurrentRuntimeIdentifier(), "native");
        if (!Directory.Exists(nativeDir))
        {
            return;
        }

        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var pathEntries = current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!pathEntries.Any(x => string.Equals(x, nativeDir, StringComparison.OrdinalIgnoreCase)))
        {
            pathEntries.Add(nativeDir);
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, pathEntries));
        }
    }
}
