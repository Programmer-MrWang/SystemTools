using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace SystemTools.Shared;

internal sealed record ZipExtractionLimits(
    int MaxEntryCount,
    long MaxSingleEntryBytes,
    long MaxTotalUncompressedBytes);

internal static class SafeZipExtractor
{
    private const int CopyBufferBytes = 81920;

    public static void ExtractToDirectorySafely(
        string archivePath,
        string destinationDirectory,
        ZipExtractionLimits limits,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentNullException.ThrowIfNull(limits);

        Directory.CreateDirectory(destinationDirectory);
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        if (!destinationRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            destinationRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > limits.MaxEntryCount)
        {
            throw new InvalidDataException(
                $"压缩包条目数量（{archive.Entries.Count}）超出安全限制（{limits.MaxEntryCount}）。");
        }

        var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = 0L;
        var buffer = new byte[CopyBufferBytes];

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            if (Path.IsPathRooted(entry.FullName) || entry.FullName.Contains(':'))
            {
                throw new InvalidDataException($"压缩包包含非法绝对路径条目：{entry.FullName}");
            }

            var targetPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!targetPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"压缩包包含非法路径穿越条目：{entry.FullName}");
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

            // Stream and count actual decompressed bytes to guard against spoofed ZIP headers (Zip Bomb).
            var entryBytes = 0L;
            using var sourceStream = entry.Open();
            using var destinationStream = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);
            int bytesRead;
            while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entryBytes += bytesRead;
                totalBytes += bytesRead;

                if (entryBytes > limits.MaxSingleEntryBytes)
                {
                    throw new InvalidDataException(
                        $"压缩包内文件「{entry.FullName}」解压体积超出安全限制。");
                }

                if (totalBytes > limits.MaxTotalUncompressedBytes)
                {
                    throw new InvalidDataException("压缩包总解压体积超出安全限制。");
                }

                destinationStream.Write(buffer, 0, bytesRead);
            }
        }
    }
}
