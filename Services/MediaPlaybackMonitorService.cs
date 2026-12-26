using Avalonia;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinMedia = Windows.Media.Control;

namespace SystemTools.Services;

internal interface IMediaPlaybackBackend : IDisposable
{
    event EventHandler<bool>? StateHintChanged;

    Task EnsureInitializedAsync(CancellationToken cancellationToken);

    bool QueryIsPlaying(bool resyncSessions);

    void Reset();
}

internal sealed class WindowsSmtcMediaPlaybackBackend : IMediaPlaybackBackend
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly object _backendLock = new();
    private readonly List<WinMedia.GlobalSystemMediaTransportControlsSession> _subscribedSessions = [];
    private WinMedia.GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private bool _sessionsSubscribed;
    private int _disposed;

    public event EventHandler<bool>? StateHintChanged;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        lock (_backendLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            if (_sessionManager is not null)
            {
                return;
            }
        }

        var manager = await WinMedia.GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
            .AsTask()
            .WaitAsync(RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (manager is null)
        {
            throw new InvalidOperationException("无法获取 Windows 媒体传输控制会话管理器。");
        }

        lock (_backendLock)
        {
            if (_disposed != 0 || _sessionManager is not null)
            {
                return;
            }

            _sessionManager = manager;
            _sessionsSubscribed = false;
            manager.SessionsChanged += OnSessionsChanged;
            manager.CurrentSessionChanged += OnCurrentSessionChanged;
        }
    }

    public bool QueryIsPlaying(bool resyncSessions)
    {
        WinMedia.GlobalSystemMediaTransportControlsSessionManager? manager;
        lock (_backendLock)
        {
            if (_disposed != 0)
            {
                return false;
            }

            manager = _sessionManager;
        }

        if (manager is null)
        {
            throw new InvalidOperationException("SMTC 会话管理器尚未初始化。");
        }

        // GetSessions 自身抛错代表 Broker 断连或失效，向上抛出以触发复位与冷却。
        var sessions = manager.GetSessions();
        if (sessions is null)
        {
            return false;
        }

        lock (_backendLock)
        {
            if (_disposed != 0 || !ReferenceEquals(_sessionManager, manager))
            {
                return false;
            }

            if (resyncSessions || !_sessionsSubscribed || sessions.Count != _subscribedSessions.Count)
            {
                ResubscribeSessionsLocked(sessions);
            }
        }

        foreach (var session in sessions)
        {
            if (session is null)
            {
                continue;
            }

            try
            {
                var playbackInfo = session.GetPlaybackInfo();
                if (playbackInfo?.PlaybackStatus ==
                    WinMedia.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    return true;
                }
            }
            catch
            {
                // 单个正在关闭的媒体会话可能抛 COMException，不能影响其他正常播放会话。
            }
        }

        return false;
    }

    public void Reset()
    {
        lock (_backendLock)
        {
            ResetLocked();
        }
    }

    public void Dispose()
    {
        lock (_backendLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ResetLocked();
        }
    }

    private void ResubscribeSessionsLocked(IReadOnlyList<WinMedia.GlobalSystemMediaTransportControlsSession> sessions)
    {
        UnsubscribeSessionsLocked();

        foreach (var session in sessions)
        {
            if (session is null)
            {
                continue;
            }

            try
            {
                session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                _subscribedSessions.Add(session);
            }
            catch
            {
                // 忽略瞬时失效会话。
            }
        }

        _sessionsSubscribed = true;
    }

    private void ResetLocked()
    {
        UnsubscribeSessionsLocked();

        var manager = _sessionManager;
        _sessionManager = null;
        _sessionsSubscribed = false;

        if (manager is not null)
        {
            try
            {
                manager.SessionsChanged -= OnSessionsChanged;
            }
            catch
            {
            }

            try
            {
                manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            catch
            {
            }
        }
    }

    private void UnsubscribeSessionsLocked()
    {
        foreach (var session in _subscribedSessions)
        {
            try
            {
                session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            }
            catch
            {
            }
        }

        _subscribedSessions.Clear();
    }

    private void OnSessionsChanged(
        WinMedia.GlobalSystemMediaTransportControlsSessionManager sender,
        WinMedia.SessionsChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StateHintChanged?.Invoke(this, true);
    }

    private void OnCurrentSessionChanged(
        WinMedia.GlobalSystemMediaTransportControlsSessionManager sender,
        WinMedia.CurrentSessionChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StateHintChanged?.Invoke(this, true);
    }

    private void OnPlaybackInfoChanged(
        WinMedia.GlobalSystemMediaTransportControlsSession sender,
        WinMedia.PlaybackInfoChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StateHintChanged?.Invoke(this, false);
    }
}

internal sealed class MediaPlaybackMonitorService : IDisposable
{
    private static readonly TimeSpan DefaultRefreshThrottle = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DefaultRetryCooldown = TimeSpan.FromSeconds(5);

    private readonly IMediaPlaybackBackend? _backend;
    private readonly Action _notifyStatusChanged;
    private readonly Func<DateTimeOffset> _utcNowProvider;
    private readonly TimeSpan _refreshThrottle;
    private readonly TimeSpan _retryCooldown;
    private readonly ILogger<MediaPlaybackMonitorService>? _logger;
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;

    private int _isPlaying;
    private int _disposed;
    private bool _refreshInFlight;
    private bool _refreshPending;
    private bool _resyncPending;
    private bool _isInitialized;
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextRetryUtc = DateTimeOffset.MinValue;

    public MediaPlaybackMonitorService(
        ILogger<MediaPlaybackMonitorService> logger,
        IRulesetService rulesetService)
    {
        _logger = logger;
        _utcNowProvider = static () => DateTimeOffset.UtcNow;
        _refreshThrottle = DefaultRefreshThrottle;
        _retryCooldown = DefaultRetryCooldown;
        _disposeToken = _disposeCts.Token;
        _notifyStatusChanged = () => NotifyRulesetOnUiThread(rulesetService);

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        {
            _backend = new WindowsSmtcMediaPlaybackBackend();
            _backend.StateHintChanged += OnBackendStateHintChanged;
        }
    }

    internal MediaPlaybackMonitorService(
        IMediaPlaybackBackend? backend,
        Action notifyStatusChanged,
        Func<DateTimeOffset>? utcNowProvider = null,
        TimeSpan? refreshThrottle = null,
        TimeSpan? retryCooldown = null,
        ILogger<MediaPlaybackMonitorService>? logger = null)
    {
        _backend = backend;
        _notifyStatusChanged = notifyStatusChanged ?? throw new ArgumentNullException(nameof(notifyStatusChanged));
        _utcNowProvider = utcNowProvider ?? (static () => DateTimeOffset.UtcNow);
        _refreshThrottle = refreshThrottle ?? DefaultRefreshThrottle;
        _retryCooldown = retryCooldown ?? DefaultRetryCooldown;
        _logger = logger;
        _disposeToken = _disposeCts.Token;

        if (_backend is not null)
        {
            _backend.StateHintChanged += OnBackendStateHintChanged;
        }
    }

    public void Start()
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        RequestRefresh(resyncSessions: true);
    }

    public bool IsMediaPlaying()
    {
        if (_backend is null || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var current = Volatile.Read(ref _isPlaying) != 0;
        var shouldRequestRefresh = false;
        var resync = false;

        var now = _utcNowProvider();
        lock (_stateLock)
        {
            if (_disposed == 0 && now >= _nextRetryUtc)
            {
                if (!_isInitialized)
                {
                    shouldRequestRefresh = true;
                    resync = true;
                }
                else if (now - _lastRefreshUtc >= _refreshThrottle)
                {
                    shouldRequestRefresh = true;
                }
            }
        }

        if (shouldRequestRefresh)
        {
            RequestRefresh(resync);
        }

        return current;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_backend is not null)
        {
            _backend.StateHintChanged -= OnBackendStateHintChanged;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }

        try
        {
            _backend?.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "释放媒体播放监控后端时出现异常");
        }
    }

    private void OnBackendStateHintChanged(object? sender, bool resyncSessions)
    {
        RequestRefresh(resyncSessions);
    }

    private void RequestRefresh(bool resyncSessions)
    {
        if (_backend is null)
        {
            return;
        }

        var shouldStartLoop = false;
        lock (_stateLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            if (_utcNowProvider() < _nextRetryUtc)
            {
                return;
            }

            if (resyncSessions)
            {
                _resyncPending = true;
            }

            _refreshPending = true;
            if (!_refreshInFlight)
            {
                _refreshInFlight = true;
                shouldStartLoop = true;
            }
        }

        if (shouldStartLoop)
        {
            _ = Task.Run(ProcessRefreshLoopAsync);
        }
    }

    private async Task ProcessRefreshLoopAsync()
    {
        var backend = _backend;
        if (backend is null)
        {
            lock (_stateLock)
            {
                _refreshInFlight = false;
            }

            return;
        }

        while (true)
        {
            bool shouldInitialize;
            bool resync;
            lock (_stateLock)
            {
                if (_disposed != 0)
                {
                    _refreshInFlight = false;
                    return;
                }

                shouldInitialize = !_isInitialized;
                resync = _resyncPending || shouldInitialize;
                _refreshPending = false;
                _resyncPending = false;
            }

            try
            {
                if (shouldInitialize)
                {
                    await backend.EnsureInitializedAsync(_disposeToken).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (_disposed != 0)
                        {
                            _refreshInFlight = false;
                            return;
                        }

                        _isInitialized = true;
                    }
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    lock (_stateLock)
                    {
                        _refreshInFlight = false;
                    }

                    return;
                }

                var isPlaying = backend.QueryIsPlaying(resync);
                lock (_stateLock)
                {
                    _lastRefreshUtc = _utcNowProvider();
                    _nextRetryUtc = DateTimeOffset.MinValue;
                }

                UpdatePlaybackState(isPlaying);
            }
            catch (OperationCanceledException) when (_disposeToken.IsCancellationRequested)
            {
                lock (_stateLock)
                {
                    _refreshInFlight = false;
                }

                return;
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
                lock (_stateLock)
                {
                    _refreshInFlight = false;
                }

                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "刷新媒体播放状态失败，已复位为未播放并将在 {CooldownSeconds} 秒后重试",
                    _retryCooldown.TotalSeconds);

                try
                {
                    backend.Reset();
                }
                catch (Exception resetEx)
                {
                    _logger?.LogDebug(resetEx, "重置媒体播放监控后端失败");
                }

                var now = _utcNowProvider();
                lock (_stateLock)
                {
                    _isInitialized = false;
                    _lastRefreshUtc = now;
                    _nextRetryUtc = now + _retryCooldown;
                    _refreshPending = false;
                    _resyncPending = false;
                }

                // 异常时必须复位为 false，绝不锁死陈旧的 true 状态。
                UpdatePlaybackState(false);
            }

            lock (_stateLock)
            {
                if (_disposed == 0 && _refreshPending && _utcNowProvider() >= _nextRetryUtc)
                {
                    continue;
                }

                _refreshInFlight = false;
                return;
            }
        }
    }

    private void UpdatePlaybackState(bool isPlaying)
    {
        var nextValue = isPlaying ? 1 : 0;
        var previousValue = Interlocked.Exchange(ref _isPlaying, nextValue);
        if (previousValue == nextValue || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _notifyStatusChanged();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "通知媒体播放规则集状态变更失败");
        }
    }

    private void NotifyRulesetOnUiThread(IRulesetService rulesetService)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Application.Current is null)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                rulesetService.NotifyStatusChanged();
            }

            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                rulesetService.NotifyStatusChanged();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "在 UI 线程通知媒体播放规则集状态变更失败");
            }
        });
    }
}
