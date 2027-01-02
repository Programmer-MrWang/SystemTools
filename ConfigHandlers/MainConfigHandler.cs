using Avalonia;
using Avalonia.Threading;
using ClassIsland.Shared;
using ClassIsland.Shared.Helpers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Shared;

namespace SystemTools.ConfigHandlers;

public class MainConfigHandler : IDisposable
{
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultMaxDebounceDelay = TimeSpan.FromMilliseconds(1000);

    private readonly string _configPath;
    private readonly ILogger<MainConfigHandler>? _logger;
    private readonly List<(string Message, string ExceptionType)> _pendingMigrationWarnings = [];
    // Lock order is strictly acyclic: _ioLock -> _stateLock. Never call synchronous Dispatcher.Invoke while holding either lock.
    private readonly object _ioLock = new();
    private readonly object _stateLock = new();
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _maxDebounceDelay;
    private readonly Timer _debounceTimer;

    private MainConfigData _data;
    private long _dirtyVersion;
    private long _persistedVersion;
    private long _diskWriteCount;
    private long _firstPendingTimestamp;
    private bool _flushDueNow;
    private bool _drainScheduled;
    private bool _disposed;
    private int _retryCount;
    private bool _uiShutdownSubscribed;
    private int _uiDispatcherShuttingDown;
    private PendingSnapshot? _pendingSnapshot;

    public MainConfigData Data
    {
        get => _data;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(_data, value))
            {
                return;
            }

            _data.PropertyChanged -= OnDataPropertyChanged;
            _data = value;

            bool shouldSubscribe;
            lock (_stateLock)
            {
                shouldSubscribe = !_disposed;
            }

            if (shouldSubscribe)
            {
                _data.PropertyChanged += OnDataPropertyChanged;
            }
        }
    }

    public bool IsReadOnly { get; }
    internal long DiskWriteCount => Volatile.Read(ref _diskWriteCount);

    public MainConfigHandler(string pluginConfigFolder)
        : this(pluginConfigFolder, null, DefaultDebounceDelay, DefaultMaxDebounceDelay)
    {
    }

    public MainConfigHandler(string pluginConfigFolder, ILogger<MainConfigHandler>? logger)
        : this(pluginConfigFolder, logger, DefaultDebounceDelay, DefaultMaxDebounceDelay)
    {
    }

    internal MainConfigHandler(
        string pluginConfigFolder,
        ILogger<MainConfigHandler>? logger,
        TimeSpan debounceDelay,
        TimeSpan maxDebounceDelay)
    {
        if (debounceDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay));
        }

        if (maxDebounceDelay < debounceDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDebounceDelay));
        }

        Directory.CreateDirectory(pluginConfigFolder);

        _configPath = Path.Combine(pluginConfigFolder, "Main.json");
        _logger = logger ?? IAppHost.TryGetService<ILogger<MainConfigHandler>>();
        _debounceDelay = debounceDelay;
        _maxDebounceDelay = maxDebounceDelay;
        _debounceTimer = new Timer(OnDebounceTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        if (File.Exists(_configPath))
        {
            try { _data = ReadExistingConfig(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A default object must not be allowed to overwrite an unreadable file.
                IsReadOnly = true;
                LogMigrationFailure(ex, "无法读取主配置，已保留原文件。本次启动只使用临时设置。");
                _data = new MainConfigData();
                if (ConfigureFileHelper.IsBackupEnabled && File.Exists(_configPath + ".bak"))
                {
                    try { _data = AtomicConfigFile.ReadJsonWithRetry<MainConfigData>(_configPath + ".bak"); }
                    catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException or JsonException)
                    {
                        LogMigrationFailure(backupError, "主配置备份也无法读取。");
                    }
                }
            }
        }
        else
        {
            _data = new MainConfigData();
            try
            {
                AtomicConfigFile.WriteJsonAtomically(_configPath, _data);
                Interlocked.Increment(ref _diskWriteCount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                LogMigrationFailure(ex, "无法创建初始主配置文件。");
            }
        }

        if (!IsReadOnly && _data.RequiresCredentialMigration)
        {
            try
            {
                AtomicConfigFile.WriteJsonAtomically(_configPath, _data);
                Interlocked.Increment(ref _diskWriteCount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // A readable profile should remain usable if migration cannot be
                // saved. Serialization still encrypts the key on any later save.
                LogMigrationFailure(ex, "无法保存加密后的配置密钥，已保留原配置。");
            }
        }
        if (!IsReadOnly) MigrateBackupCredential();

        SubscribeToChanges();

        GlobalConstants.MainConfig = this;
    }

    private MainConfigData ReadExistingConfig()
    {
        var backup = _configPath + ".bak";
        var enableBackup = ConfigureFileHelper.IsBackupEnabled;
        MainConfigData data;
        try
        {
            data = AtomicConfigFile.ReadJsonWithRetry<MainConfigData>(_configPath);
        }
        catch (JsonException ex) when (enableBackup && File.Exists(backup))
        {
            // Recover only after parsing the backup. Never restore stale settings
            // merely because another program briefly had the live file open.
            data = AtomicConfigFile.ReadJsonWithRetry<MainConfigData>(backup);
            AtomicConfigFile.WriteJsonAtomically(_configPath, data);
            LogMigrationFailure(ex, "主配置格式异常，已恢复有效备份。");
            return data;
        }

        if (enableBackup)
        {
            try { AtomicConfigFile.WriteJsonAtomically(backup, data); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                LogMigrationFailure(ex, "主配置已读取，刷新备份失败。");
            }
        }
        return data;
    }

    private void SubscribeToChanges()
    {
        _data.PropertyChanged += OnDataPropertyChanged;
    }

    private void OnDataPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Only skip truly derived/internal properties. AiApiKey must NOT be skipped even though
        // it carries [JsonIgnore], because settings UI binds to AiApiKey while StoredAiApiKey serializes it.
        if (args.PropertyName is nameof(MainConfigData.FloatingWindowTransparency)
            or nameof(MainConfigData.IsAiApiKeyUnavailable)
            or nameof(MainConfigData.RequiresCredentialMigration))
        {
            return;
        }

        ScheduleSave();
    }

    public void ScheduleSave()
    {
        if (IsReadOnly) return;
        lock (_stateLock)
        {
            if (_disposed) return;
            Interlocked.Increment(ref _dirtyVersion);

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
        if (IsReadOnly) return;
        lock (_stateLock)
        {
            // Explicit saves are supported after disposal by legacy callers.
            Interlocked.Increment(ref _dirtyVersion);
        }
        FlushPendingSynchronously();
    }

    private void ScheduleRetry()
    {
        lock (_stateLock)
        {
            if (_disposed || Volatile.Read(ref _persistedVersion) >= _dirtyVersion) return;
            _firstPendingTimestamp = 0;
            _flushDueNow = false;
            _retryCount = Math.Min(_retryCount + 1, 6);
            _debounceTimer.Change(TimeSpan.FromMilliseconds(125 << _retryCount), Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        bool unsubscribe;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Dispose();
            _pendingSnapshot = null;
            unsubscribe = _uiShutdownSubscribed;
            _uiShutdownSubscribed = false;
        }
        _data.PropertyChanged -= OnDataPropertyChanged;
        if (unsubscribe) Dispatcher.UIThread.ShutdownStarted -= OnUiDispatcherShutdownStarted;

        // Always join the I/O lock, even when the writer has published its version
        // but is still finalizing the previous write or its attachment deletions.
        FlushPendingSynchronously(closing: true);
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
            LogSaveFailure(ex, "主配置防抖保存回调失败。");
            ScheduleRetry();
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
            if (Volatile.Read(ref _disposed)) return;
            var version = Volatile.Read(ref _dirtyVersion);
            if (Volatile.Read(ref _persistedVersion) >= version)
            {
                return;
            }

            var payload = AtomicConfigFile.SerializeJsonToUtf8BytesWithRetry(Data);

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                if (_pendingSnapshot is null || version >= _pendingSnapshot.Value.Version)
                {
                    _pendingSnapshot = new PendingSnapshot(version, payload);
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
            LogSaveFailure(ex, "主配置快照序列化失败。");
            ScheduleRetry();
        }
    }

    private void DrainSnapshotsToDisk()
    {
        while (true)
        {
            PendingSnapshot snapshot;
            lock (_stateLock)
            {
                if (_disposed || _pendingSnapshot is null)
                {
                    _drainScheduled = false;
                    return;
                }

                snapshot = _pendingSnapshot.Value;
                _pendingSnapshot = null;
            }

            lock (_ioLock)
            {
                if (Volatile.Read(ref _disposed) || snapshot.Version <= Volatile.Read(ref _persistedVersion))
                {
                    continue;
                }

                try
                {
                    AtomicConfigFile.WriteBytesAtomically(_configPath, snapshot.Payload);
                    Interlocked.Increment(ref _diskWriteCount);
                    Volatile.Write(ref _persistedVersion, snapshot.Version);
                    ClearPendingStateIfCurrent(snapshot.Version);
                }
                catch (Exception ex)
                {
                    LogSaveFailure(ex, "后台保存主配置文件失败。");
                    ScheduleRetry();
                }
            }
        }
    }

    private void FlushPendingSynchronously(bool closing = false)
    {
        lock (_ioLock)
        {
            // Capture the version promised to this caller. Later edits schedule their
            // own timer, so a busy producer cannot starve a synchronous flush.
            var version = Volatile.Read(ref _dirtyVersion);
            if (Volatile.Read(ref _persistedVersion) >= version)
            {
                ClearPendingStateIfCurrent(version);
                return;
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var payload = AtomicConfigFile.SerializeJsonToUtf8BytesWithRetry(Data);
                    AtomicConfigFile.WriteBytesAtomically(_configPath, payload);
                    Interlocked.Increment(ref _diskWriteCount);
                    Volatile.Write(ref _persistedVersion, version);
                    ClearPendingStateIfCurrent(version);
                    return;
                }
                catch (Exception ex)
                {
                    if (closing && attempt < 2 && ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        Thread.Sleep(50 << attempt);
                        continue;
                    }
                    LogSaveFailure(ex, "保存主配置文件失败。");
                    ScheduleRetry();
                    return;
                }
            }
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
                _retryCount = 0;
                _firstPendingTimestamp = 0;
                _flushDueNow = false;
                if (!_disposed)
                {
                    _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    internal void LogPendingMigrationWarnings(ILogger logger)
    {
        foreach (var warning in _pendingMigrationWarnings)
        {
            logger.LogWarning("[SystemTools] {Message} 异常类型：{ExceptionType}",
                warning.Message, warning.ExceptionType);
        }

        _pendingMigrationWarnings.Clear();
    }

    private void MigrateBackupCredential()
    {
        var backupPath = _configPath + ".bak";
        try
        {
            if (!File.Exists(backupPath)) return;

            // Backups may contain older settings when host backups are disabled.
            // Update only the key, preserving every other field and any unknown data.
            if (JsonNode.Parse(File.ReadAllText(backupPath)) is not JsonObject backup ||
                backup["aiApiKey"] is not JsonValue value ||
                !value.TryGetValue<string>(out var apiKey) ||
                string.IsNullOrEmpty(apiKey) || CredentialProtection.IsProtected(apiKey))
            {
                return;
            }

            backup["aiApiKey"] = CredentialProtection.Protect(apiKey);
            AtomicConfigFile.WriteJsonAtomically(backupPath, backup);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Leave an unreadable/unwritable backup intact, without disclosing keys
            // or turning a backup migration error into a plugin startup failure.
            LogMigrationFailure(ex, "无法更新配置备份中的密钥，已保留原备份。");
        }
    }

    private void LogSaveFailure(Exception exception, string message)
    {
        // Do not pass the exception object through: serializer and provider
        // exceptions can include configuration fragments or secrets in their messages.
        if (_logger is not null)
        {
            _logger.LogWarning("[SystemTools] {Message} 异常类型：{ExceptionType}",
                message, exception.GetType().Name);
            return;
        }

        Console.Error.WriteLine($"[SystemTools] {message} 异常类型：{exception.GetType().Name}");
    }

    private void LogMigrationFailure(Exception exception, string message)
    {
        if (_logger is not null)
        {
            // Do not pass the exception object through: parser and provider
            // exceptions can include configuration fragments in their messages.
            _logger.LogWarning("[SystemTools] {Message} 异常类型：{ExceptionType}",
                message, exception.GetType().Name);
            return;
        }

        _pendingMigrationWarnings.Add((message, exception.GetType().Name));

        // The first plugin initialization can happen before the host logger is available.
        Console.Error.WriteLine($"[SystemTools] {message}");
    }

    private readonly record struct PendingSnapshot(long Version, byte[] Payload);
}
