using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Settings;

namespace SystemTools.Shared;

/// <summary>
/// Stage and verify the entire batch on the destination volume. Keep replaced files
/// until every rename succeeds. Source cleanup is a separate, post-commit phase.
/// </summary>
internal sealed class FileTransfer
{
    private sealed record Entry(string Source, string Target, string Staged, string? Backup, byte[] Hash);
    private readonly List<Entry> _files = [];
    private readonly List<string> _sourceFolders = [];
    private readonly List<string> _created = [];
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileConflictPolicy _conflicts;
    private readonly CancellationToken _token;
    private readonly string _staging;
    private int _committed;

    private FileTransfer(string parent, FileConflictPolicy conflicts, CancellationToken token)
    {
        _staging = Path.Combine(parent, $".SystemTools-transfer-{Guid.NewGuid():N}");
        _conflicts = conflicts;
        _token = token;
    }

    internal static async Task ExecuteAsync(string source, string destination, string type,
        FileConflictPolicy conflicts, bool move, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (type is not ("文件" or "文件夹") || !Enum.IsDefined(conflicts))
            throw new ArgumentException("文件操作类型或冲突策略无效。");
        token.ThrowIfCancellationRequested();
        var folder = type == "文件夹";
        var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (folder && new DirectoryInfo(from).Parent == null)
            throw new InvalidOperationException("请选择具体的源文件夹，不能操作整个磁盘或共享根目录。");
        if (folder || Directory.Exists(to) || Path.EndsInDirectorySeparator(destination))
            to = Path.Combine(to, Path.GetFileName(from));

        if (SameOrChild(to, from) || SameOrChild(from, to))
            throw new InvalidOperationException("源和目标不能相同或相互包含。");
        var parent = Path.GetDirectoryName(to) ?? throw new IOException("目标路径不完整。");
        CheckParents(from);
        CheckParents(to);
        if (folder && !Directory.Exists(from)) throw new DirectoryNotFoundException(from);
        if (!folder && !File.Exists(from)) throw new FileNotFoundException("找不到源文件。", from);
        var transfer = new FileTransfer(parent, conflicts, token);
        await transfer.RunAsync(from, to, folder, move).ConfigureAwait(false);
    }

    private static bool SameOrChild(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void CheckParents(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"路径包含链接或重解析点，请选择实际路径：{current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private void EnsureDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        if (Path.GetDirectoryName(path) is { } parent) EnsureDirectory(parent);
        Directory.CreateDirectory(path);
        _created.Add(path);
    }

    private async Task RunAsync(string source, string target, bool folder, bool move)
    {
        var preserve = false;
        var complete = false;
        try
        {
            EnsureDirectory(Path.GetDirectoryName(_staging)!);
            Directory.CreateDirectory(_staging);
            if (folder) await StageTreeAsync(source, target).ConfigureAwait(false);
            else await StageAsync(source, target).ConfigureAwait(false);

            foreach (var file in _files)
            {
                _token.ThrowIfCancellationRequested();
                CheckParents(file.Target);
                if (file.Backup != null) File.Replace(file.Staged, file.Target, file.Backup);
                else File.Move(file.Staged, file.Target);
                _committed++;
            }
            _token.ThrowIfCancellationRequested();
            complete = true;
        }
        catch (Exception error)
        {
            var failures = new List<Exception>();
            for (var i = _committed - 1; i >= 0; i--)
            {
                var file = _files[i];
                try
                {
                    await VerifyAsync(file.Target, file.Hash, CancellationToken.None).ConfigureAwait(false);
                    if (file.Backup != null) File.Move(file.Backup, file.Target, overwrite: true);
                    else RemoveOwnedFile(file.Target);
                }
                catch (Exception ex) { failures.Add(ex); }
            }
            // ReplaceFile can report failure after moving the original to backup.
            // Preserve such a backup even when the commit count wasn't incremented.
            preserve = failures.Count > 0 || _files.Any(f => File.Exists(f.Backup));
            if (preserve)
                throw new AggregateException($"还原未完成，保留备份供检查：{_staging}", failures.Prepend(error));
            throw;
        }
        finally
        {
            if (!preserve) CleanStaging();
            if (!complete) RemoveEmptyDirectories(_created);
        }

        if (!move) return;
        foreach (var file in _files)
        {
            _token.ThrowIfCancellationRequested();
            // Hold the committed file read-only until the original is removed. If
            // either side changed, stop with both copies available to the user.
            using var committed = File.OpenRead(file.Target);
            await VerifyAsync(committed, file.Hash, _token).ConfigureAwait(false);
            CheckParents(file.Source);
            await RemoveVerifiedSourceAsync(file).ConfigureAwait(false);
        }
        RemoveEmptyDirectories(_sourceFolders);
    }

    private async Task RemoveVerifiedSourceAsync(Entry file)
    {
        // Rename first so a replacement arriving at the old pathname cannot be
        // deleted after verification. Never overwrite a newly arrived source.
        var pending = Path.Combine(Path.GetDirectoryName(file.Source)!, $".SystemTools-moving-{Guid.NewGuid():N}");
        _token.ThrowIfCancellationRequested();
        File.Move(file.Source, pending);
        try
        {
            await VerifyAsync(pending, file.Hash, _token).ConfigureAwait(false);
            _token.ThrowIfCancellationRequested();
            File.Delete(pending);
        }
        catch (Exception error)
        {
            try { File.Move(pending, file.Source); }
            catch (Exception restore)
            {
                throw new AggregateException($"源文件已变化或被占用，保留原始文件：{pending}", error, restore);
            }
            throw;
        }
    }

    private async Task StageTreeAsync(string root, string destination)
    {
        var work = new Stack<(string From, string To)>();
        work.Push((root, destination));
        while (work.TryPop(out var pair))
        {
            _token.ThrowIfCancellationRequested();
            CheckParents(pair.From);
            CheckParents(pair.To);
            EnsureDirectory(pair.To);
            _sourceFolders.Add(pair.From);
            foreach (var entry in new DirectoryInfo(pair.From).EnumerateFileSystemInfos())
            {
                _token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.Name == Path.GetFileName(_staging))
                    throw new IOException($"无法安全合并链接或嵌套目录：{entry.FullName}");
                var target = Path.Combine(pair.To, entry.Name);
                if (entry is DirectoryInfo) work.Push((entry.FullName, target));
                else await StageAsync(entry.FullName, target).ConfigureAwait(false);
            }
        }
    }

    private async Task StageAsync(string source, string target)
    {
        CheckParents(target);
        if (Directory.Exists(target)) throw new IOException($"同名文件夹已存在：{target}");
        var staged = Path.Combine(_staging, $"{_files.Count}.new");
        string? backup = null;
        if (_conflicts == FileConflictPolicy.Skip && (File.Exists(target) || _reserved.Contains(target))) return;
        using var input = File.OpenRead(source);
        if (File.Exists(target) || _reserved.Contains(target))
        {
            switch (_conflicts)
            {
                case FileConflictPolicy.Skip: return;
                case FileConflictPolicy.Fail: throw new IOException($"目标文件已存在：{target}");
                case FileConflictPolicy.KeepBoth:
                    var name = Path.GetFileNameWithoutExtension(target);
                    var extension = Path.GetExtension(target);
                    var directory = Path.GetDirectoryName(target)!;
                    for (var n = 2; ; n++)
                    {
                        _token.ThrowIfCancellationRequested();
                        var alternative = Path.Combine(directory, $"{name} ({n}){extension}");
                        if (File.Exists(alternative) || Directory.Exists(alternative) || _reserved.Contains(alternative)) continue;
                        target = alternative;
                        break;
                    }
                    break;
                default:
                    // Detect aliases (short paths, hard links) and busy destinations
                    // while a read handle to the source is still open.
                    using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    backup = Path.Combine(_staging, $"{_files.Count}.old");
                    break;
            }
        }
        if (!_reserved.Add(target)) throw new IOException($"批次内有重复的目标路径：{target}");
        _token.ThrowIfCancellationRequested();
        // Native copy also preserves alternate streams and file timestamps.
        File.Copy(source, staged);
        var hash = await SHA256.HashDataAsync(input, _token).ConfigureAwait(false);
        await VerifyAsync(staged, hash, _token).ConfigureAwait(false);
        _files.Add(new Entry(source, target, staged, backup, hash));
    }

    private static async Task VerifyAsync(string path, byte[] expected, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        await VerifyAsync(file, expected, token).ConfigureAwait(false);
    }

    private static async Task VerifyAsync(FileStream file, byte[] expected, CancellationToken token)
    {
        if (!(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).SequenceEqual(expected))
            throw new IOException($"文件已发生变化，已停止操作：{file.Name}");
    }

    private static void RemoveOwnedFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }

    private static void RemoveEmptyDirectories(List<string> directories)
    {
        for (var i = directories.Count - 1; i >= 0; i--)
        {
            try { Directory.Delete(directories[i], recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skipped or concurrently created files must remain in place.
            }
        }
    }

    private void CleanStaging()
    {
        try
        {
            if (!Directory.Exists(_staging)) return;
            foreach (var path in Directory.EnumerateFiles(_staging)) RemoveOwnedFile(path);
            Directory.Delete(_staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"保留未能清理的中转文件：{ex.Message}");
        }
    }
}
