using ClassIsland.Shared.Helpers;
using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SystemTools.ConfigHandlers;

internal static class AtomicConfigFile
{
    private const uint DeleteAccess = 0x00010000;
    private const uint SynchronizeAccess = 0x00100000;
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const int FileRenameInfoEx = 22;
    private const uint FileRenameFlagReplaceIfExists = 0x00000001;
    private const uint FileRenameFlagPosixSemantics = 0x00000002;

    private const int ErrorInvalidFunction = 1;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidName = 123;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int[] TransientMoveRetryDelaysMs = [15, 30, 60, 120];

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        IntPtr lpFileInformation,
        uint dwBufferSize);

    private static readonly Lazy<JsonSerializerOptions> WriteIndentedOptions = new(() =>
    {
        _ = ConfigureFileHelper.IsBackupEnabled;
        return new JsonSerializerOptions(JsonSerializerOptions.Default)
        {
            WriteIndented = true
        };
    });

    public static byte[] SerializeJsonToUtf8Bytes<T>(T value, bool writeIndented = false)
    {
        _ = ConfigureFileHelper.IsBackupEnabled;
        using var memoryStream = new MemoryStream();
        JsonSerializer.Serialize(memoryStream, value, writeIndented ? WriteIndentedOptions.Value : JsonSerializerOptions.Default);
        return memoryStream.ToArray();
    }

    public static byte[] SerializeJsonToUtf8BytesWithRetry<T>(T value, bool writeIndented = false, int maxAttempts = 3)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return SerializeJsonToUtf8Bytes(value, writeIndented);
            }
            catch (InvalidOperationException) when (attempt < maxAttempts)
            {
                Thread.Sleep(5 * attempt);
            }
        }
    }

    internal static T ReadJsonWithRetry<T>(string path, JsonSerializerOptions? options = null) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(input, options) ?? throw new JsonException("JSON 文档为空。");
            }
            catch (Exception ex) when (attempt < 4 && ex is not (FileNotFoundException or DirectoryNotFoundException) &&
                ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(25 << attempt);
            }
        }
    }

    public static void WriteBytesAtomically(string path, ReadOnlySpan<byte> utf8Bytes)
        => WriteAtomically(path, utf8Bytes, null);

    internal static void WriteStreamAtomically(string path, Action<Stream> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteAtomically(path, default, writer);
    }

    private static void WriteAtomically(string path, ReadOnlySpan<byte> utf8Bytes, Action<Stream>? writer)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("配置文件路径不能为空。", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Use a unique .tmp suffix in the same directory so same-volume replacement stays
        // atomic and *.json enumerations (e.g. FloatingWindowProfileManager) ignore temp files.
        var tempPath = Path.Combine(
            directory ?? string.Empty,
            $".{Path.GetFileName(fullPath)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

        var moved = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                if (writer is null)
                {
                    stream.Write(utf8Bytes);
                }
                else
                {
                    writer(stream);
                }
                stream.Flush(flushToDisk: true);
            }

            MoveWithRetry(tempPath, fullPath);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                TryDeleteTempFile(tempPath);
            }
        }
    }

    public static void WriteTextAtomically(string path, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        WriteBytesAtomically(path, Utf8NoBom.GetBytes(content));
    }

    public static void WriteJsonAtomically<T>(string path, T value, bool writeIndented = false)
    {
        var bytes = SerializeJsonToUtf8BytesWithRetry(value, writeIndented);
        WriteBytesAtomically(path, bytes);
    }

    private static void MoveWithRetry(string sourcePath, string destinationPath)
    {
        if (OperatingSystem.IsWindows())
        {
            for (var attempt = 0; ; attempt++)
            {
                if (TryPosixAtomicRename(sourcePath, destinationPath, out var win32Error))
                {
                    return;
                }

                if (win32Error is ErrorSharingViolation or ErrorLockViolation or ErrorAccessDenied)
                {
                    if (attempt < TransientMoveRetryDelaysMs.Length)
                    {
                        Thread.Sleep(TransientMoveRetryDelaysMs[attempt]);
                        continue;
                    }

                    throw win32Error == ErrorAccessDenied
                        ? new UnauthorizedAccessException("无法原子替换目标配置文件。")
                        : new IOException("目标配置文件正被占用。", unchecked((int)(0x80070000u | (uint)win32Error)));
                }

                if (win32Error is ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter or ErrorInvalidName)
                {
                    break;
                }

                break;
            }
        }

        MoveFileFallbackWithRetry(sourcePath, destinationPath);
    }

    private static void MoveFileFallbackWithRetry(string sourcePath, string destinationPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < TransientMoveRetryDelaysMs.Length && IsTransientSharingOrLockViolation(ex))
            {
                Thread.Sleep(TransientMoveRetryDelaysMs[attempt]);
            }
            catch (UnauthorizedAccessException) when (attempt < TransientMoveRetryDelaysMs.Length)
            {
                Thread.Sleep(TransientMoveRetryDelaysMs[attempt]);
            }
        }
    }

    private static bool TryPosixAtomicRename(string sourcePath, string destinationPath, out int win32Error)
    {
        using var handle = CreateFileW(
            sourcePath,
            DeleteAccess | SynchronizeAccess,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        var nameBytes = Encoding.Unicode.GetBytes(destinationPath);
        var headerSize = IntPtr.Size == 8 ? 20 : 12;
        var bufferSize = headerSize + nameBytes.Length + 2;
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            // Zero-fill entire buffer first (covers 64-bit struct padding and trailing NUL terminator).
            for (var i = 0; i < bufferSize; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }

            Marshal.WriteInt32(buffer, 0, unchecked((int)(FileRenameFlagReplaceIfExists | FileRenameFlagPosixSemantics)));
            Marshal.WriteIntPtr(buffer, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteInt32(buffer, IntPtr.Size * 2, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, headerSize), nameBytes.Length);

            if (SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)bufferSize))
            {
                win32Error = 0;
                return true;
            }

            win32Error = Marshal.GetLastWin32Error();
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsTransientSharingOrLockViolation(IOException ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    internal static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failure for leftover temp files.
        }
    }
}
