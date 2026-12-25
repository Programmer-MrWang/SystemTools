using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Shared;

public sealed record FaceDownloadProgress(double Percent, string StatusText, bool IsIndeterminate);

public sealed class FacePackageChecksumException(string message) : Exception(message);

internal static class FaceDependencyInstaller
{
    public const string FaceModelsUrl =
        "https://livefile.xesimg.com/programme/python_assets/3831b5e7dc9c00ef3cfe3fe3764579ae.zip";
    public const string FaceModelsMd5 = "3831b5e7dc9c00ef3cfe3fe3764579ae";
    public const string FaceZipFileName = "FaceModels-v2.zip";

    private const int MaxEntryCount = 64;
    private const long MaxSingleEntryBytes = 100L * 1024L * 1024L;
    private const long MaxTotalUncompressedBytes = 160L * 1024L * 1024L;

    private static readonly Dictionary<string, string> AllowedFileSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        [$"Models/{DependencyPaths.FaceDetectionModelFileName}"] =
            "8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4",
        [$"Models/{DependencyPaths.FaceRecognitionModelFileName}"] =
            "0BA9FBFA01B5270C96627C4EF784DA859931E02F04419C829E83484087C34E79",
        ["OpenCvSharp.dll"] =
            "2CA6B9F968FD21152D585C263C5D1E0300CB835E8B186BA0CEAAA8177165350C",
        ["runtimes/win-x64/native/OpenCvSharpExtern.dll"] =
            "BBE0685D98EAE073097492F16B4BCE60607B69E1F9FBC323DEFC0236C94B2AC4",
        ["runtimes/win-x86/native/OpenCvSharpExtern.dll"] =
            "AD9ADAC9DF511CD0328FCD0CDE128B37F2F63C5290318A6B0E51A260D4DD75B5"
    };

    private static readonly SemaphoreSlim InstallSemaphore = new(1, 1);

    public static async Task DownloadAndInstallAsync(
        string dependencyRoot,
        IProgress<FaceDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(FaceModelsUrl))
        {
            throw new InvalidOperationException("新版 YuNet + SFace 模型包（FaceModels-v2.zip）尚未配置在线下载地址，请先点击「导入本地包」安装。");
        }

        await InstallSemaphore.WaitAsync(cancellationToken);
        string? tempZipPath = null;
        try
        {
            Directory.CreateDirectory(dependencyRoot);
            tempZipPath = Path.Combine(dependencyRoot, $".{FaceZipFileName}.{Guid.NewGuid():N}.downloading");
            progress?.Report(new FaceDownloadProgress(0, "正在连接下载服务器…", IsIndeterminate: true));

            using var httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromHours(1)
            };
            using var response = await httpClient.GetAsync(
                FaceModelsUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            var downloadedBytes = 0L;
            var lastUiTick = 0L;
            var lastReportedPercent = -1;

            await using (var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[256 * 1024];
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    downloadedBytes += bytesRead;

                    var now = Environment.TickCount64;
                    var percent = totalBytes > 0
                        ? (int)Math.Clamp(downloadedBytes * 100L / totalBytes, 0, 100)
                        : -1;
                    if (now - lastUiTick >= 100 || (percent >= 0 && percent != lastReportedPercent && percent == 100))
                    {
                        lastUiTick = now;
                        lastReportedPercent = percent;
                        var downloadedMb = downloadedBytes / (1024.0 * 1024.0);
                        var status = totalBytes > 0
                            ? $"正在下载人脸识别模型 - {percent}%（{downloadedMb:F1} / {totalBytes / (1024.0 * 1024.0):F1} MB）"
                            : $"正在下载人脸识别模型 - {downloadedMb:F1} MB";
                        var progressValue = totalBytes > 0 ? (double)downloadedBytes / totalBytes * 100.0 : 0.0;
                        progress?.Report(new FaceDownloadProgress(progressValue, status, IsIndeterminate: totalBytes <= 0));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(FaceModelsMd5))
            {
                progress?.Report(new FaceDownloadProgress(100, "正在校验模型包完整性…", IsIndeterminate: true));
                var actualMd5 = await CalculateMd5Async(tempZipPath, cancellationToken);
                if (!string.Equals(actualMd5, FaceModelsMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FacePackageChecksumException("人脸识别模型包 MD5 校验失败。");
                }
            }

            progress?.Report(new FaceDownloadProgress(100, "正在校验白名单并安装 YuNet + SFace 模型…", IsIndeterminate: true));
            await Task.Run(() => InstallArchiveCore(tempZipPath, dependencyRoot), cancellationToken);
        }
        finally
        {
            TryDeleteFile(tempZipPath);
            InstallSemaphore.Release();
        }
    }

    public static async Task ImportArchiveAsync(
        string archivePath,
        string dependencyRoot,
        CancellationToken cancellationToken = default)
    {
        await InstallSemaphore.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(() => InstallArchiveCore(archivePath, dependencyRoot), cancellationToken);
        }
        finally
        {
            InstallSemaphore.Release();
        }
    }

    public static void InstallArchive(string archivePath, string dependencyRoot)
    {
        InstallSemaphore.Wait();
        try
        {
            InstallArchiveCore(archivePath, dependencyRoot);
        }
        finally
        {
            InstallSemaphore.Release();
        }
    }

    private static void InstallArchiveCore(string archivePath, string dependencyRoot)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            throw new FileNotFoundException("找不到人脸识别依赖压缩包。", archivePath);
        }

        Directory.CreateDirectory(dependencyRoot);

        // 将临时解压目录置于目标根目录内（同卷），确保替换文件时走原子重命名。
        var stagingPath = Path.Combine(dependencyRoot, $".FaceModels.extracting-{Guid.NewGuid():N}");
        try
        {
            ExtractArchiveSafely(archivePath, stagingPath);
            var sourceRoot = Directory.EnumerateDirectories(stagingPath, "*", SearchOption.AllDirectories)
                .Prepend(stagingPath)
                .FirstOrDefault(DependencyPaths.HasFaceRecognitionDependencies)
                ?? throw new InvalidDataException("压缩包中找不到完整的新版人脸识别依赖（YuNet/SFace ONNX 与 OpenCvSharp 运行时）。");

            var validatedFiles = ValidateExtractedPackage(stagingPath, sourceRoot);
            InstallFiles(sourceRoot, dependencyRoot, validatedFiles);
            DependencyPaths.CleanupLegacyDlibDependencies(dependencyRoot);
            DependencyPaths.RefreshResolvers();
        }
        finally
        {
            TryDeleteDirectory(stagingPath);
        }
    }

    private static void ExtractArchiveSafely(string archivePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        if (!destinationRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            destinationRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > MaxEntryCount)
        {
            throw new InvalidDataException($"压缩包条目数量（{archive.Entries.Count}）超出安全限制（{MaxEntryCount}）。");
        }

        var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = 0L;
        var buffer = new byte[81920];

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!targetPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包包含非法路径条目：{entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (!seenFilePaths.Add(targetPath))
            {
                throw new InvalidDataException($"压缩包包含重复文件条目：{entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            // 不信任 ZIP 头部声明的未压缩长度，按实际流式读取字节数强制截断防 Zip Bomb。
            var entryBytes = 0L;
            using var sourceStream = entry.Open();
            using var destinationStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            int bytesRead;
            while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryBytes += bytesRead;
                totalBytes += bytesRead;
                if (entryBytes > MaxSingleEntryBytes)
                {
                    throw new InvalidDataException($"压缩包内文件「{entry.FullName}」解压体积超出安全限制（100 MB）。");
                }

                if (totalBytes > MaxTotalUncompressedBytes)
                {
                    throw new InvalidDataException("压缩包总解压体积超出安全限制（160 MB）。");
                }

                destinationStream.Write(buffer, 0, bytesRead);
            }
        }
    }

    private static List<string> ValidateExtractedPackage(string stagingPath, string sourceRoot)
    {
        var normalizedSourceRoot = Path.GetFullPath(sourceRoot);
        if (!normalizedSourceRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedSourceRoot += Path.DirectorySeparatorChar;
        }

        var validatedRelativePaths = new List<string>();
        var verifiedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.GetFiles(stagingPath, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var fullFilePath = Path.GetFullPath(file);
            if (!fullFilePath.StartsWith(normalizedSourceRoot, StringComparison.OrdinalIgnoreCase))
            {
                var extraPath = Path.GetRelativePath(stagingPath, file).Replace('\\', '/');
                throw new InvalidDataException($"压缩包包含未授权的额外文件：{extraPath}");
            }

            var relativePath = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            if (!AllowedFileSha256.TryGetValue(relativePath, out var expectedSha256))
            {
                throw new InvalidDataException($"压缩包包含未授权文件：{relativePath}");
            }

            string actualSha256;
            using (var stream = File.OpenRead(file))
            {
                actualSha256 = Convert.ToHexString(SHA256.HashData(stream));
            }

            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"文件完整性校验失败（SHA-256 不匹配）：{relativePath}");
            }

            validatedRelativePaths.Add(relativePath);
            verifiedSet.Add(relativePath);
        }

        var rid = DependencyPaths.GetCurrentRuntimeIdentifier();
        string[] requiredFiles =
        [
            $"Models/{DependencyPaths.FaceDetectionModelFileName}",
            $"Models/{DependencyPaths.FaceRecognitionModelFileName}",
            "OpenCvSharp.dll",
            $"runtimes/{rid}/native/OpenCvSharpExtern.dll"
        ];

        var missingRequired = requiredFiles.FirstOrDefault(req => !verifiedSet.Contains(req));
        if (missingRequired != null)
        {
            throw new InvalidDataException($"压缩包缺少当前架构必需的官方文件：{missingRequired}");
        }

        return validatedRelativePaths;
    }

    private static void InstallFiles(
        string sourceRoot,
        string dependencyRoot,
        IReadOnlyList<string> validatedRelativePaths)
    {
        var backupPath = Path.Combine(dependencyRoot, $".FaceModels.backup-{Guid.NewGuid():N}");
        var changes = new List<(string Destination, string Backup, bool HadExisting, bool Installed)>();
        var createdDirectories = new List<string>();
        var canDeleteBackup = false;
        try
        {
            // 仅创建并替换已通过白名单与 SHA-256 校验的文件，避免影响 FFmpeg / 语音识别等其他依赖。
            foreach (var normalizedRelativePath in validatedRelativePaths)
            {
                var relativePath = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
                var source = Path.Combine(sourceRoot, relativePath);
                var destination = Path.Combine(dependencyRoot, relativePath);
                var backup = Path.Combine(backupPath, relativePath);
                var destinationDirectory = Path.GetDirectoryName(destination)!;
                if (!Directory.Exists(destinationDirectory))
                {
                    TrackCreatedDirectories(destinationDirectory, dependencyRoot, createdDirectories);
                    Directory.CreateDirectory(destinationDirectory);
                }

                var hadExisting = File.Exists(destination);
                if (hadExisting)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Move(destination, backup);
                }

                changes.Add((destination, backup, hadExisting, false));
                File.Move(source, destination);
                changes[^1] = (destination, backup, hadExisting, true);
            }

            if (!DependencyPaths.HasFaceRecognitionDependencies(dependencyRoot))
            {
                throw new InvalidDataException("安装后人脸识别依赖文件不完整。");
            }

            canDeleteBackup = true;
        }
        catch (Exception installError)
        {
            var rollbackErrors = new List<Exception>();
            for (var i = changes.Count - 1; i >= 0; i--)
            {
                var change = changes[i];
                try
                {
                    if (change.Installed && File.Exists(change.Destination))
                    {
                        File.Delete(change.Destination);
                    }
                    if (change.HadExisting)
                    {
                        File.Move(change.Backup, change.Destination);
                    }
                }
                catch (Exception rollbackError)
                {
                    rollbackErrors.Add(rollbackError);
                }
            }

            for (var i = createdDirectories.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Directory.Exists(createdDirectories[i]) &&
                        !Directory.EnumerateFileSystemEntries(createdDirectories[i]).Any())
                    {
                        Directory.Delete(createdDirectories[i]);
                    }
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[SystemTools] 临时安装目录清理失败: {cleanupError.Message}");
                }
            }

            canDeleteBackup = rollbackErrors.Count == 0;
            if (!canDeleteBackup)
            {
                throw new AggregateException($"依赖安装失败，未恢复的原始文件保留在 {backupPath}",
                    new[] { installError }.Concat(rollbackErrors));
            }

            throw;
        }
        finally
        {
            if (canDeleteBackup)
            {
                TryDeleteDirectory(backupPath);
            }
        }
    }

    private static void TrackCreatedDirectories(
        string directoryPath,
        string rootPath,
        List<string> createdDirectories)
    {
        var fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar);
        var current = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        var missing = new Stack<string>();
        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase) &&
               !Directory.Exists(current))
        {
            missing.Push(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
            {
                break;
            }
            current = parent.TrimEnd(Path.DirectorySeparatorChar);
        }

        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            if (!createdDirectories.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                createdDirectories.Add(dir);
            }
        }
    }

    private static async Task<string> CalculateMd5Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await MD5.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    internal static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SystemTools] 临时文件清理失败: {path}: {ex.Message}");
        }
    }

    internal static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SystemTools] 临时依赖文件清理失败: {path}: {ex.Message}");
        }
    }
}
