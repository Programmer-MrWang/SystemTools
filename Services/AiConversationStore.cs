using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using SystemTools.ConfigHandlers;
using SystemTools.Models;
using SystemTools.Shared;

namespace SystemTools.Services;

public sealed class AiConversationStore : IDisposable
{
    private const string AttachmentsFolderName = "AiAttachments";
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultMaxDebounceDelay = TimeSpan.FromMilliseconds(1000);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    // Lock order is strictly acyclic: _ioLock -> _stateLock. Never call synchronous Dispatcher.Invoke while holding either lock.
    private readonly object _ioLock = new();
    private readonly object _stateLock = new();
    private readonly string _filePath;
    private readonly string _attachmentsDirectory;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _maxDebounceDelay;
    private readonly Timer _debounceTimer;
    private readonly Dictionary<string, long> _pendingDeleteFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activePersistingFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _persistedSinceStartup = new(StringComparer.OrdinalIgnoreCase);

    private long _dirtyVersion;
    private long _persistedVersion;
    private long _diskWriteCount;
    private long _firstPendingTimestamp;
    private bool _flushDueNow;
    private bool _drainScheduled;
    private bool _disposed;
    private bool _uiShutdownSubscribed;
    private int _uiDispatcherShuttingDown;
    private PendingSnapshot? _pendingSnapshot;

    public AiConversationStore()
        : this(ResolveDefaultConfigFolder(), DefaultDebounceDelay, DefaultMaxDebounceDelay)
    {
    }

    internal AiConversationStore(string configFolder, TimeSpan debounceDelay, TimeSpan maxDebounceDelay)
    {
        if (string.IsNullOrWhiteSpace(configFolder))
        {
            throw new ArgumentException("配置目录不能为空。", nameof(configFolder));
        }

        if (debounceDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay));
        }

        if (maxDebounceDelay < debounceDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDebounceDelay));
        }

        _filePath = Path.Combine(configFolder, "AiConversations.json");
        _attachmentsDirectory = Path.Combine(configFolder, AttachmentsFolderName);
        _debounceDelay = debounceDelay;
        _maxDebounceDelay = maxDebounceDelay;
        _debounceTimer = new Timer(OnDebounceTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Load();
    }

    public ObservableCollection<AiConversation> Conversations { get; } = [];

    public Guid? ActiveConversationId { get; private set; }

    public string? LastLoadError { get; private set; }

    internal string AttachmentsDirectory => _attachmentsDirectory;

    internal long DiskWriteCount => Volatile.Read(ref _diskWriteCount);

    public AiConversation CreateConversation()
    {
        var now = DateTimeOffset.Now;
        var conversation = new AiConversation
        {
            CreatedAt = now,
            UpdatedAt = now
        };

        Conversations.Insert(0, conversation);
        ActiveConversationId = conversation.Id;
        ScheduleSave();
        return conversation;
    }

    public void SetActiveConversation(AiConversation? conversation)
    {
        ActiveConversationId = conversation?.Id;
        ScheduleSave();
    }

    public void Touch(AiConversation conversation)
    {
        conversation.UpdatedAt = DateTimeOffset.Now;
        var index = Conversations.IndexOf(conversation);
        if (index > 0)
        {
            Conversations.Move(index, 0);
        }
    }

    public bool DeleteConversation(AiConversation conversation)
    {
        var attachments = conversation.Messages
            .SelectMany(message => message.Attachments)
            .ToList();

        var removed = Conversations.Remove(conversation);
        if (!removed)
        {
            return false;
        }

        ScheduleDeleteAttachments(attachments);
        foreach (var attachment in attachments)
        {
            attachment.Dispose();
        }

        if (ActiveConversationId == conversation.Id)
        {
            ActiveConversationId = Conversations.FirstOrDefault()?.Id;
        }

        ScheduleSave();
        return true;
    }

    public void ScheduleDeleteAttachments(IEnumerable<AiAttachment> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        lock (_stateLock)
        {
            foreach (var attachment in attachments)
            {
                if (IsValidStorageFileName(attachment.StorageFileName))
                {
                    // An older write still in flight must not consume a newer deletion request.
                    _pendingDeleteFiles[attachment.StorageFileName!] = Volatile.Read(ref _dirtyVersion) + 1;
                }
            }
        }
    }

    public async Task PersistAttachmentsAsync(
        IEnumerable<AiAttachment> attachments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        var list = attachments.ToList();
        if (list.Count == 0)
        {
            return;
        }

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_attachmentsDirectory);

            foreach (var attachment in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PersistAttachmentCore(attachment);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReadAttachmentBytesAsync(
        AiAttachment attachment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (attachment.Data is { Length: > 0 } inlineData)
        {
            return inlineData;
        }

        var path = TryResolveAttachmentPath(attachment);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ReadAttachmentTextAsync(
        AiAttachment attachment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (attachment.Text is not null)
        {
            return attachment.Text;
        }

        var path = TryResolveAttachmentPath(attachment);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllTextAsync(path, Utf8NoBom, cancellationToken).ConfigureAwait(false);
    }

    public void ScheduleSave()
    {
        Interlocked.Increment(ref _dirtyVersion);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (_firstPendingTimestamp == 0)
            {
                _firstPendingTimestamp = now;
                _flushDueNow = false;
                _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
                return;
            }

            var remainingUntilCap = _maxDebounceDelay - Stopwatch.GetElapsedTime(_firstPendingTimestamp, now);
            if (remainingUntilCap <= TimeSpan.Zero)
            {
                if (!_flushDueNow)
                {
                    _flushDueNow = true;
                    _debounceTimer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
                }
            }
            else
            {
                var nextDelay = remainingUntilCap < _debounceDelay ? remainingUntilCap : _debounceDelay;
                _debounceTimer.Change(nextDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Save()
    {
        Interlocked.Increment(ref _dirtyVersion);
        FlushPendingSynchronously();
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _persistedVersion) < Volatile.Read(ref _dirtyVersion))
        {
            FlushPendingSynchronously();
        }

        bool shouldUnsubscribeUiShutdown;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _firstPendingTimestamp = 0;
            _flushDueNow = false;
            _pendingSnapshot = null;
            shouldUnsubscribeUiShutdown = _uiShutdownSubscribed;
            _uiShutdownSubscribed = false;
        }

        _debounceTimer.Dispose();

        if (shouldUnsubscribeUiShutdown)
        {
            Dispatcher.UIThread.ShutdownStarted -= OnUiDispatcherShutdownStarted;
        }
    }

    internal string? TryResolveAttachmentPath(AiAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        var directory = string.IsNullOrWhiteSpace(attachment.StorageDirectory)
            ? _attachmentsDirectory
            : attachment.StorageDirectory;
        return TryResolveAttachmentPath(directory, attachment.StorageFileName);
    }

    internal static string? TryResolveAttachmentPath(string? attachmentsDirectory, string? storageFileName)
    {
        if (string.IsNullOrWhiteSpace(attachmentsDirectory) || !IsValidStorageFileName(storageFileName))
        {
            return null;
        }

        try
        {
            var normalizedRoot = Path.GetFullPath(attachmentsDirectory);
            if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                normalizedRoot += Path.DirectorySeparatorChar;
            }

            var candidatePath = Path.GetFullPath(Path.Combine(normalizedRoot, storageFileName!));
            return candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                ? candidatePath
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidStorageFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
        {
            return false;
        }

        if (fileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);
    }

    private static string ResolveDefaultConfigFolder()
    {
        return GlobalConstants.PluginConfigFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClassIsland",
            "Plugins",
            "SystemTools");
    }

    private void PersistAttachmentCore(AiAttachment attachment)
    {
        attachment.StorageDirectory = _attachmentsDirectory;

        if (attachment.IsExternalized)
        {
            var existingPath = TryResolveAttachmentPath(_attachmentsDirectory, attachment.StorageFileName);
            if (existingPath is not null && File.Exists(existingPath))
            {
                ClearInMemoryPayload(attachment);
                return;
            }
        }

        if (attachment.Kind is AiAttachmentKind.Image or AiAttachmentKind.Pdf)
        {
            if (attachment.Data is not { Length: > 0 } data)
            {
                return;
            }

            var fileName = AllocateUniqueFileName(attachment, ".bin");
            var targetPath = Path.Combine(_attachmentsDirectory, fileName);
            TrackActiveWrite(fileName);
            try
            {
                AtomicConfigFile.WriteBytesAtomically(targetPath, data);
                attachment.StorageFileName = fileName;
                attachment.Size = data.LongLength;
                attachment.Data = null;
            }
            finally
            {
                CompleteActiveWrite(fileName);
            }
        }
        else if (attachment.Kind == AiAttachmentKind.Text)
        {
            if (attachment.Text is null)
            {
                return;
            }

            var fileName = AllocateUniqueFileName(attachment, ".txt");
            var targetPath = Path.Combine(_attachmentsDirectory, fileName);
            TrackActiveWrite(fileName);
            try
            {
                AtomicConfigFile.WriteTextAtomically(targetPath, attachment.Text);
                attachment.StorageFileName = fileName;
                attachment.Text = null;
            }
            finally
            {
                CompleteActiveWrite(fileName);
            }
        }
    }

    private string AllocateUniqueFileName(AiAttachment attachment, string extension)
    {
        if (attachment.Id == Guid.Empty)
        {
            attachment.Id = Guid.NewGuid();
        }

        var candidate = $"{attachment.Id:N}{extension}";
        if (!File.Exists(Path.Combine(_attachmentsDirectory, candidate)))
        {
            return candidate;
        }

        // Avoid overwriting another attachment on unexpected GUID collision.
        attachment.Id = Guid.NewGuid();
        return $"{attachment.Id:N}{extension}";
    }

    private void TrackActiveWrite(string fileName)
    {
        lock (_stateLock)
        {
            _activePersistingFiles.Add(fileName);
            _persistedSinceStartup.Add(fileName);
        }
    }

    private void CompleteActiveWrite(string fileName)
    {
        lock (_stateLock)
        {
            _activePersistingFiles.Remove(fileName);
        }
    }

    private static void ClearInMemoryPayload(AiAttachment attachment)
    {
        if (attachment.Kind is AiAttachmentKind.Image or AiAttachmentKind.Pdf)
        {
            attachment.Data = null;
        }
        else if (attachment.Kind == AiAttachmentKind.Text)
        {
            attachment.Text = null;
        }
    }

    private void OnDebounceTimerFired(object? state)
    {
        try
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _firstPendingTimestamp = 0;
                _flushDueNow = false;
            }

            if (Volatile.Read(ref _persistedVersion) >= Volatile.Read(ref _dirtyVersion))
            {
                return;
            }

            if (ShouldCaptureSnapshotOnUiThread())
            {
                Dispatcher.UIThread.Post(CaptureSnapshotOnUiThreadAndQueueDrain, DispatcherPriority.Normal);
                return;
            }

            FlushPendingSynchronously();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SystemTools] AI 对话防抖保存回调失败：{ex.GetType().Name}");
        }
    }

    private bool ShouldCaptureSnapshotOnUiThread()
    {
        if (Application.Current is null ||
            Volatile.Read(ref _uiDispatcherShuttingDown) != 0 ||
            !Dispatcher.UIThread.SupportsRunLoops ||
            Dispatcher.UIThread.CheckAccess())
        {
            return false;
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (!_uiShutdownSubscribed)
            {
                Dispatcher.UIThread.ShutdownStarted += OnUiDispatcherShutdownStarted;
                _uiShutdownSubscribed = true;
            }
        }

        return Volatile.Read(ref _uiDispatcherShuttingDown) == 0;
    }

    private void OnUiDispatcherShutdownStarted(object? sender, EventArgs e)
    {
        Volatile.Write(ref _uiDispatcherShuttingDown, 1);
    }

    private void CaptureSnapshotOnUiThreadAndQueueDrain()
    {
        try
        {
            var version = Volatile.Read(ref _dirtyVersion);
            if (Volatile.Read(ref _persistedVersion) >= version)
            {
                return;
            }

            var snapshot = CaptureSnapshot(version);
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                if (_pendingSnapshot is null || version >= _pendingSnapshot.Value.Version)
                {
                    _pendingSnapshot = snapshot;
                }

                if (!_drainScheduled)
                {
                    _drainScheduled = true;
                    _ = Task.Run(DrainSnapshotsToDisk);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SystemTools] AI 对话快照创建失败：{ex.GetType().Name}");
        }
    }

    // Only copy mutable state here. The background writer must never enumerate a live UI collection.
    internal PendingSnapshot CaptureSnapshot(long version)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var conversations = new List<ConversationSnapshot>(Conversations.Count);
                foreach (var conversation in Conversations)
                {
                    var messages = new List<MessageSnapshot>(conversation.Messages.Count);
                    foreach (var message in conversation.Messages)
                    {
                        messages.Add(new MessageSnapshot(
                            message.Id, CaptureAttachments(message, referenced), message.ToolExecutions?.ToArray(),
                            message.Role, message.Content));
                    }

                    conversations.Add(new ConversationSnapshot(
                        conversation.Id, conversation.Title, conversation.CreatedAt, conversation.UpdatedAt, messages));
                }

                return new PendingSnapshot(version, new StoreSnapshot(ActiveConversationId, conversations), referenced);
            }
            catch (InvalidOperationException) when (attempt < 3)
            {
                // A headless caller can mutate a collection while a timer is taking a snapshot.
                Thread.Yield();
            }
        }
    }

    private static IReadOnlyList<AttachmentSnapshot> CaptureAttachments(
        AiConversationMessage message, HashSet<string> referenced)
    {
        if (message.Attachments.Count == 0) return [];

        var attachments = new List<AttachmentSnapshot>(message.Attachments.Count);
        foreach (var attachment in message.Attachments)
        {
            var file = attachment.StorageFileName;
            if (IsValidStorageFileName(file))
            {
                referenced.Add(file!);
            }

            // Only a failed migration or a legacy caller can still have inline bytes.
            attachments.Add(new AttachmentSnapshot(
                attachment.Id, attachment.FileName, attachment.Kind, attachment.MediaType,
                attachment.Size, file, attachment.Data?.ToArray(), attachment.Text));
        }

        return attachments;
    }

    // Caller holds _ioLock. Publish a version and release unreferenced files only after the atomic rename.
    private void PersistSnapshot(PendingSnapshot snapshot)
    {
        AtomicConfigFile.WriteStreamAtomically(_filePath, output =>
            JsonSerializer.Serialize(output, snapshot.Document, SerializerOptions));
        Volatile.Write(ref _persistedVersion, snapshot.Version);
        Interlocked.Increment(ref _diskWriteCount);
        DrainPendingDeletionsBestEffort(snapshot);
    }

    private void DrainSnapshotsToDisk()
    {
        while (true)
        {
            PendingSnapshot snapshot;
            lock (_stateLock)
            {
                if (_pendingSnapshot is null)
                {
                    _drainScheduled = false;
                    return;
                }

                snapshot = _pendingSnapshot.Value;
                _pendingSnapshot = null;
            }

            lock (_ioLock)
            {
                if (snapshot.Version <= Volatile.Read(ref _persistedVersion))
                {
                    continue;
                }

                try
                {
                    PersistSnapshot(snapshot);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[SystemTools] 后台保存 AI 对话失败：{ex.GetType().Name}");
                }
            }
        }
    }

    private void FlushPendingSynchronously()
    {
        lock (_ioLock)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var versionToPersist = Volatile.Read(ref _dirtyVersion);
                if (Volatile.Read(ref _persistedVersion) >= versionToPersist)
                {
                    ClearPendingStateIfCurrent(versionToPersist);
                    return;
                }

                try
                {
                    PersistSnapshot(CaptureSnapshot(versionToPersist));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[SystemTools] 保存 AI 对话失败：{ex.GetType().Name}");
                    return;
                }

                if (Volatile.Read(ref _dirtyVersion) == versionToPersist)
                {
                    ClearPendingStateIfCurrent(versionToPersist);
                    return;
                }
            }
        }
    }

    private void DrainPendingDeletionsBestEffort(PendingSnapshot snapshot)
    {
        List<string> candidates;
        lock (_stateLock)
        {
            if (_pendingDeleteFiles.Count == 0)
            {
                return;
            }

            candidates = [];
            foreach (var (fileName, minimumVersion) in _pendingDeleteFiles.ToArray())
            {
                if (snapshot.Version < minimumVersion)
                {
                    continue;
                }

                if (snapshot.ReferencedFiles.Contains(fileName))
                {
                    _pendingDeleteFiles.Remove(fileName);
                    continue;
                }

                if (_activePersistingFiles.Contains(fileName))
                {
                    continue;
                }

                _pendingDeleteFiles.Remove(fileName);
                candidates.Add(fileName);
            }
        }

        foreach (var fileName in candidates)
        {
            TryDeleteAttachmentFile(fileName);
        }
    }

    private void ClearPendingStateIfCurrent(long persistedVersion)
    {
        lock (_stateLock)
        {
            if (_pendingSnapshot is { } pending && pending.Version <= persistedVersion)
            {
                _pendingSnapshot = null;
            }

            if (Volatile.Read(ref _dirtyVersion) == persistedVersion)
            {
                _firstPendingTimestamp = 0;
                _flushDueNow = false;
                if (!_disposed)
                {
                    _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    private void Load()
    {
        var migratedAny = false;
        var migrationFailures = 0;
        var seenAttachmentIds = new HashSet<Guid>();
        var initialReferenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(_filePath))
        {
            if (Directory.Exists(_attachmentsDirectory))
            {
                _ = Task.Run(() => CleanupStartupOrphanAttachments(initialReferenced));
            }

            return;
        }

        try
        {
            ConversationStoreDocument? document;
            using (var input = File.OpenRead(_filePath))
            {
                document = JsonSerializer.Deserialize<ConversationStoreDocument>(input, SerializerOptions);
            }
            if (document?.Conversations is null)
            {
                return;
            }

            foreach (var conversation in document.Conversations
                         .Where(x => x is not null)
                         .OrderByDescending(x => x.UpdatedAt))
            {
                conversation.Messages ??= [];
                foreach (var message in conversation.Messages)
                {
                    message.Attachments ??= [];
                    message.IsStreaming = false;

                    foreach (var attachment in message.Attachments)
                    {
                        if (attachment.Id == Guid.Empty || !seenAttachmentIds.Add(attachment.Id))
                        {
                            attachment.Id = Guid.NewGuid();
                            seenAttachmentIds.Add(attachment.Id);
                            migratedAny = true;
                        }

                        attachment.StorageDirectory = _attachmentsDirectory;
                        if (!attachment.IsExternalized &&
                            ((attachment.Kind is AiAttachmentKind.Image or AiAttachmentKind.Pdf &&
                              attachment.Data is { Length: > 0 }) ||
                             (attachment.Kind == AiAttachmentKind.Text && attachment.Text is not null)))
                        {
                            try
                            {
                                Directory.CreateDirectory(_attachmentsDirectory);
                                PersistAttachmentCore(attachment);
                                migratedAny = true;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                migrationFailures++;
                                Debug.WriteLine($"[SystemTools] 旧版附件外置迁移失败: {ex.Message}");
                            }
                        }

                        if (IsValidStorageFileName(attachment.StorageFileName))
                        {
                            initialReferenced.Add(attachment.StorageFileName!);
                        }
                    }

                    message.InitializeRuntimeState();
                }

                Conversations.Add(conversation);
            }

            ActiveConversationId = document.ActiveConversationId;

            if (migratedAny)
            {
                Save();
            }

            if (migrationFailures > 0)
            {
                LastLoadError = $"{migrationFailures} 个旧版附件未能外置落盘，已暂保留内联数据。";
            }
            else if (Directory.Exists(_attachmentsDirectory))
            {
                _ = Task.Run(() => CleanupStartupOrphanAttachments(initialReferenced));
            }
        }
        catch (Exception ex)
        {
            var backupPath = _filePath + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            try
            {
                File.Copy(_filePath, backupPath, overwrite: false);
                LastLoadError = $"{ex.Message}；原文件已备份到 {Path.GetFileName(backupPath)}";
            }
            catch
            {
                LastLoadError = ex.Message;
            }
        }
    }

    private void CleanupStartupOrphanAttachments(HashSet<string> initialReferenced)
    {
        try
        {
            if (!Directory.Exists(_attachmentsDirectory))
            {
                return;
            }

            foreach (var filePath in Directory.EnumerateFiles(_attachmentsDirectory))
            {
                var fileName = Path.GetFileName(filePath);
                if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (initialReferenced.Contains(fileName))
                {
                    continue;
                }

                lock (_stateLock)
                {
                    if (_persistedSinceStartup.Contains(fileName) ||
                        _activePersistingFiles.Contains(fileName))
                    {
                        continue;
                    }
                }

                TryDeleteAttachmentFile(fileName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SystemTools] 清理孤儿附件失败: {ex.Message}");
        }
    }

    private void TryDeleteAttachmentFile(string fileName)
    {
        var path = TryResolveAttachmentPath(_attachmentsDirectory, fileName);
        if (path is null)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[SystemTools] 删除附件文件失败: {fileName}: {ex.Message}");
        }
    }

    private sealed class ConversationStoreDocument
    {
        public Guid? ActiveConversationId { get; init; }

        public List<AiConversation> Conversations { get; init; } = [];
    }

    internal readonly record struct PendingSnapshot(
        long Version,
        StoreSnapshot Document,
        HashSet<string> ReferencedFiles);

    internal readonly record struct StoreSnapshot(Guid? ActiveConversationId, IReadOnlyList<ConversationSnapshot> Conversations);

    internal readonly record struct ConversationSnapshot(
        Guid Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<MessageSnapshot> Messages);

    internal readonly record struct MessageSnapshot(
        Guid Id, IReadOnlyList<AttachmentSnapshot> Attachments,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiToolExecution[]? ToolExecutions,
        string Role, string Content);

    internal readonly record struct AttachmentSnapshot(
        Guid Id, string FileName, AiAttachmentKind Kind, string MediaType, long Size,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StorageFileName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Data,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text);
}
