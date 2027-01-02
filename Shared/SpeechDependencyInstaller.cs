using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Shared;

public sealed record SpeechDownloadProgress(
    double Percent,
    string StatusText,
    bool IsIndeterminate,
    bool CanCancel);

public sealed class SpeechPackageChecksumException(string message) : Exception(message);

public sealed class SpeechWorkerBusyException(string message) : Exception(message);

internal static class SpeechDependencyInstaller
{
    public const string VoskWorkerUrl =
        "https://livefile.xesimg.com/programme/python_assets/53542467479923f5889699d89e2c6dc3.zip";
    public const string VoskWorkerMd5 = "53542467479923f5889699d89e2c6dc3";
    public const string VoskWorkerSizeDisplay = "51 MB";
    internal const string WorkerVersionMarkerFileName = ".voskworker-package-md5";

    internal static readonly SemaphoreSlim ActivationGate = new(1, 1);
    internal static readonly SemaphoreSlim WorkerInstallGate = new(1, 1);

    // VoskWorker self-contained release contains ~202 files (~132 MB).
    internal static readonly ZipExtractionLimits WorkerExtractionLimits = new(
        MaxEntryCount: 1024,
        MaxSingleEntryBytes: 256L * 1024 * 1024,
        MaxTotalUncompressedBytes: 512L * 1024 * 1024);

    // Largest speech recognition archive (vosk-model-en-us) is ~1.78 GB compressed.
    internal static readonly ZipExtractionLimits ModelExtractionLimits = new(
        MaxEntryCount: 2048,
        MaxSingleEntryBytes: 3L * 1024 * 1024 * 1024,
        MaxTotalUncompressedBytes: 5L * 1024 * 1024 * 1024);

    private static readonly int[] MoveRetryDelaysMs = [100, 200, 350];

    public static string? ReadInstalledWorkerPackageMd5(string workerDirectory)
    {
        if (string.IsNullOrWhiteSpace(workerDirectory))
        {
            return null;
        }

        try
        {
            var markerPath = Path.Combine(workerDirectory, WorkerVersionMarkerFileName);
            if (!File.Exists(markerPath))
            {
                return null;
            }

            var text = File.ReadAllText(markerPath).Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    public static void WriteInstalledWorkerPackageMd5(string workerDirectory, string md5)
    {
        if (string.IsNullOrWhiteSpace(workerDirectory) || string.IsNullOrWhiteSpace(md5))
        {
            return;
        }

        var markerPath = Path.Combine(workerDirectory, WorkerVersionMarkerFileName);
        File.WriteAllText(markerPath, md5.Trim().ToLowerInvariant());
    }

    public static bool IsDownloadedWorkerUpToDate(
        string workerDirectory,
        string expectedMd5 = VoskWorkerMd5)
    {
        return DependencyPaths.IsSpeechRecognitionWorkerInstallationDirectory(workerDirectory) &&
               string.Equals(
                   ReadInstalledWorkerPackageMd5(workerDirectory),
                   expectedMd5,
                   StringComparison.OrdinalIgnoreCase);
    }

    public static bool NeedsDownloadedWorkerUpdate(
        string workerDirectory,
        string expectedMd5 = VoskWorkerMd5)
    {
        return DependencyPaths.IsSpeechRecognitionWorkerInstallationDirectory(workerDirectory) &&
               !string.Equals(
                   ReadInstalledWorkerPackageMd5(workerDirectory),
                   expectedMd5,
                   StringComparison.OrdinalIgnoreCase);
    }

    public static async Task DownloadAndInstallWorkerAsync(
        string url,
        string expectedMd5,
        string dependencyRoot,
        string targetWorkerDirectory,
        Func<Task>? stopRunningWorkerAsync,
        IProgress<SpeechDownloadProgress>? progress,
        CancellationToken cancellationToken,
        Func<bool>? canSwapNow = null)
    {
        await DownloadAndInstallArchiveAsync(
            url,
            expectedMd5,
            dependencyRoot,
            "VoskWorker",
            "语音识别服务",
            TimeSpan.FromHours(1),
            zipPath => InstallWorkerArchiveCore(
                zipPath,
                dependencyRoot,
                targetWorkerDirectory,
                stopRunningWorkerAsync,
                WorkerExtractionLimits,
                expectedMd5,
                canSwapNow,
                cancellationToken),
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task DownloadAndInstallModelAsync(
        string url,
        string expectedMd5,
        string modelName,
        string displayName,
        string dependencyRoot,
        string targetModelDirectory,
        Func<Task>? stopRunningWorkerAsync,
        IProgress<SpeechDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await DownloadAndInstallArchiveAsync(
            url,
            expectedMd5,
            dependencyRoot,
            modelName,
            displayName,
            TimeSpan.FromHours(2),
            zipPath => InstallModelArchiveCore(
                zipPath,
                dependencyRoot,
                targetModelDirectory,
                stopRunningWorkerAsync,
                ModelExtractionLimits,
                cancellationToken),
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    internal static void InstallWorkerArchiveCore(
        string archivePath,
        string dependencyRoot,
        string targetWorkerDirectory,
        Func<Task>? stopRunningWorkerAsync,
        ZipExtractionLimits limits,
        string? packageMd5 = null,
        Func<bool>? canSwapNow = null,
        CancellationToken cancellationToken = default)
    {
        InstallArchiveWithRollback(
            archivePath,
            dependencyRoot,
            "VoskWorker",
            targetWorkerDirectory,
            limits,
            stagingPath => Directory
                .EnumerateDirectories(stagingPath, "*", SearchOption.AllDirectories)
                .Prepend(stagingPath)
                .FirstOrDefault(DependencyPaths.IsSpeechRecognitionWorkerInstallationDirectory)
                ?? throw new InvalidDataException("压缩包中找不到完整的 VoskWorker 文件夹。"),
            DependencyPaths.IsSpeechRecognitionWorkerInstallationDirectory,
            "解压完成，但 VoskWorker 文件不满足语音识别服务检测要求。",
            stopRunningWorkerAsync,
            canSwapNow,
            targetDir =>
            {
                if (!string.IsNullOrWhiteSpace(packageMd5))
                {
                    WriteInstalledWorkerPackageMd5(targetDir, packageMd5);
                }
            },
            cancellationToken);
    }

    internal static void InstallModelArchiveCore(
        string archivePath,
        string dependencyRoot,
        string targetModelDirectory,
        Func<Task>? stopRunningWorkerAsync,
        ZipExtractionLimits limits,
        CancellationToken cancellationToken = default)
    {
        InstallArchiveWithRollback(
            archivePath,
            dependencyRoot,
            Path.GetFileName(targetModelDirectory),
            targetModelDirectory,
            limits,
            stagingPath =>
            {
                var directories = Directory.GetDirectories(stagingPath);
                var files = Directory.GetFiles(stagingPath);
                var candidate = directories.Length == 1 && files.Length == 0
                    ? directories[0]
                    : stagingPath;

                if (!IsValidSpeechModelDirectory(candidate))
                {
                    throw new InvalidDataException("压缩包中找不到有效的认证语音识别模型文件。");
                }

                return candidate;
            },
            IsValidSpeechModelDirectory,
            "解压完成，但模型文件不满足语音识别检测要求。",
            stopRunningWorkerAsync,
            canSwapNow: null,
            afterInstallValidated: null,
            cancellationToken);
    }

    internal static bool IsValidSpeechModelDirectory(string directory)
    {
        var info = DependencyPaths.GetSpeechRecognitionModelInfo(directory);
        if (info is null || info.Kind == SpeechRecognitionModelKind.Unknown)
        {
            return false;
        }

        return info.Kind switch
        {
            SpeechRecognitionModelKind.SenseVoice =>
                File.Exists(Path.Combine(directory, "model_quant.onnx")) &&
                File.Exists(Path.Combine(directory, "am.mvn")) &&
                File.Exists(Path.Combine(directory, "tokens.json")) &&
                File.Exists(Path.Combine(directory, "config.yaml")),
            SpeechRecognitionModelKind.Vosk =>
                Directory.Exists(Path.Combine(directory, "am")) &&
                Directory.Exists(Path.Combine(directory, "conf")) &&
                Directory.Exists(Path.Combine(directory, "graph")),
            _ => false
        };
    }

    private static async Task DownloadAndInstallArchiveAsync(
        string url,
        string expectedMd5,
        string dependencyRoot,
        string packageKey,
        string displayLabel,
        TimeSpan timeout,
        Action<string> installArchive,
        IProgress<SpeechDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dependencyRoot);
        var tempZipPath = Path.Combine(dependencyRoot, $".{packageKey}.{Guid.NewGuid():N}.downloading");
        try
        {
            progress?.Report(new SpeechDownloadProgress(0, $"正在连接下载服务器…", IsIndeterminate: true, CanCancel: true));

            using (var httpClient = new HttpClient { Timeout = timeout })
            using (var response = await httpClient.GetAsync(
                       url,
                       HttpCompletionOption.ResponseHeadersRead,
                       cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                var downloadedBytes = 0L;
                var lastUiTick = 0L;
                var lastReportedPercent = -1;

                await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None);

                var buffer = new byte[512 * 1024];
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    downloadedBytes += bytesRead;

                    var now = Environment.TickCount64;
                    var percent = totalBytes > 0
                        ? (int)Math.Clamp(downloadedBytes * 100L / totalBytes, 0, 100)
                        : -1;
                    if (now - lastUiTick >= 100 || (percent == 100 && percent != lastReportedPercent))
                    {
                        lastUiTick = now;
                        lastReportedPercent = percent;
                        var downloadedMb = downloadedBytes / (1024.0 * 1024.0);
                        var status = totalBytes > 0
                            ? $"正在下载 {displayLabel} - {percent}%（{downloadedMb:F1} / {totalBytes / (1024.0 * 1024.0):F1} MB）"
                            : $"正在下载 {displayLabel} - {downloadedMb:F1} MB";
                        var progressValue = totalBytes > 0 ? (double)downloadedBytes / totalBytes * 100.0 : 0.0;
                        progress?.Report(new SpeechDownloadProgress(
                            progressValue,
                            status,
                            IsIndeterminate: totalBytes <= 0,
                            CanCancel: true));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedMd5))
            {
                progress?.Report(new SpeechDownloadProgress(100, $"正在校验 {displayLabel} MD5…", IsIndeterminate: true, CanCancel: true));
                var actualMd5 = await CalculateMd5Async(tempZipPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualMd5, expectedMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SpeechPackageChecksumException($"{displayLabel} MD5 校验失败，请重新下载。");
                }
            }

            progress?.Report(new SpeechDownloadProgress(100, $"正在安全解压并安装 {displayLabel}…", IsIndeterminate: true, CanCancel: false));
            await Task.Run(() => installArchive(tempZipPath), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            FaceDependencyInstaller.TryDeleteFile(tempZipPath);
        }
    }

    private static void InstallArchiveWithRollback(
        string archivePath,
        string dependencyRoot,
        string packageKey,
        string targetDirectory,
        ZipExtractionLimits limits,
        Func<string, string> locateAndValidateSource,
        Func<string, bool> validateInstalled,
        string validationFailureMessage,
        Func<Task>? stopRunningWorkerAsync,
        Func<bool>? canSwapNow,
        Action<string>? afterInstallValidated,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            throw new FileNotFoundException("找不到依赖压缩包。", archivePath);
        }

        Directory.CreateDirectory(dependencyRoot);
        var stagingPath = Path.Combine(dependencyRoot, $".{packageKey}.extracting-{Guid.NewGuid():N}");
        var backupPath = Path.Combine(dependencyRoot, $".{packageKey}.backup-{Guid.NewGuid():N}");
        var movedExistingToBackup = false;
        var movedNewToTarget = false;
        var keepBackup = false;
        var gateHeld = false;

        try
        {
            SafeZipExtractor.ExtractToDirectorySafely(archivePath, stagingPath, limits, cancellationToken);
            var sourcePath = locateAndValidateSource(stagingPath);

            ActivationGate.Wait(cancellationToken);
            gateHeld = true;
            if (canSwapNow is not null && !canSwapNow())
            {
                throw new SpeechWorkerBusyException("语音识别服务正在使用中，已延后覆盖更新。");
            }

            if (stopRunningWorkerAsync is not null)
            {
                stopRunningWorkerAsync().GetAwaiter().GetResult();
            }

            if (Directory.Exists(targetDirectory))
            {
                MoveDirectoryWithRetry(targetDirectory, backupPath);
                movedExistingToBackup = true;
            }

            MoveDirectoryWithRetry(sourcePath, targetDirectory);
            movedNewToTarget = true;

            if (!validateInstalled(targetDirectory))
            {
                throw new InvalidDataException(validationFailureMessage);
            }

            afterInstallValidated?.Invoke(targetDirectory);
        }
        catch
        {
            if (movedNewToTarget && Directory.Exists(targetDirectory))
            {
                FaceDependencyInstaller.TryDeleteDirectory(targetDirectory);
            }

            if (movedExistingToBackup && Directory.Exists(backupPath))
            {
                try
                {
                    MoveDirectoryWithRetry(backupPath, targetDirectory);
                }
                catch
                {
                    keepBackup = true;
                }
            }

            throw;
        }
        finally
        {
            if (gateHeld) ActivationGate.Release();
            FaceDependencyInstaller.TryDeleteDirectory(stagingPath);
            if (!keepBackup)
            {
                FaceDependencyInstaller.TryDeleteDirectory(backupPath);
            }
        }
    }

    private static void MoveDirectoryWithRetry(string sourceDirectory, string destinationDirectory)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(sourceDirectory, destinationDirectory);
                return;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException &&
                attempt < MoveRetryDelaysMs.Length)
            {
                Thread.Sleep(MoveRetryDelaysMs[attempt]);
            }
        }
    }

    private static async Task<string> CalculateMd5Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }
}
