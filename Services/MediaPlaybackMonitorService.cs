using Avalonia;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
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
    // A broker operation can block inside COM. Locks protect only local ownership,
    // never the WinRT calls or event accessors. Old callbacks carry their generation.
    private readonly object _backendLock = new();
    private Subscription? _current;
    private int _generation;
    private bool _disposed;
    public event EventHandler<bool>? StateHintChanged;

    private sealed class Subscription(WindowsSmtcMediaPlaybackBackend owner,
        WinMedia.GlobalSystemMediaTransportControlsSessionManager manager)
    {
        internal WinMedia.GlobalSystemMediaTransportControlsSessionManager Manager => manager;
        internal List<WinMedia.GlobalSystemMediaTransportControlsSession> Sessions = [];
        internal void OnManager(WinMedia.GlobalSystemMediaTransportControlsSessionManager sender, WinMedia.SessionsChangedEventArgs args)
            => owner.Hint(this, true);
        internal void OnCurrent(WinMedia.GlobalSystemMediaTransportControlsSessionManager sender, WinMedia.CurrentSessionChangedEventArgs args)
            => owner.Hint(this, true);
        internal void OnPlayback(WinMedia.GlobalSystemMediaTransportControlsSession sender, WinMedia.PlaybackInfoChangedEventArgs args)
            => owner.Hint(this, false);
        internal void Detach()
        {
            try { manager.SessionsChanged -= OnManager; } catch { }
            try { manager.CurrentSessionChanged -= OnCurrent; } catch { }
            DetachSessions(Sessions);
        }
        internal void DetachSessions(IEnumerable<WinMedia.GlobalSystemMediaTransportControlsSession> sessions)
        {
            foreach (var session in sessions)
            {
                try { session.PlaybackInfoChanged -= OnPlayback; } catch { }
            }
        }
    }

    private void Hint(Subscription subscription, bool resync)
    {
        lock (_backendLock)
        {
            if (_disposed || _current != subscription) return;
        }
        StateHintChanged?.Invoke(this, resync);
    }

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        int generation;
        lock (_backendLock)
        {
            if (_disposed || _current != null) return;
            generation = _generation;
        }

        var manager = await WinMedia.GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
            .AsTask(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("无法获取 Windows 媒体会话管理器。");
        var pending = new Subscription(this, manager);
        var adopted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            manager.SessionsChanged += pending.OnManager;
            manager.CurrentSessionChanged += pending.OnCurrent;
            lock (_backendLock)
            {
                if (_disposed || _current != null || generation != _generation || cancellationToken.IsCancellationRequested)
                    return;
                _current = pending;
                adopted = true;
            }
        }
        finally { if (!adopted) pending.Detach(); }
    }

    public bool QueryIsPlaying(bool resyncSessions)
    {
        Subscription context;
        lock (_backendLock)
        {
            if (_disposed) return false;
            context = _current ?? throw new InvalidOperationException("SMTC 会话管理器尚未初始化。");
        }
        var sessions = context.Manager.GetSessions().Where(item => item != null).ToArray();
        var previous = context.Sessions;
        if (resyncSessions || !SameSessions(previous, sessions))
        {
            var next = new List<WinMedia.GlobalSystemMediaTransportControlsSession>();
            // Keep existing registrations for surviving objects, even when order changes.
            var added = new List<WinMedia.GlobalSystemMediaTransportControlsSession>();
            foreach (var session in sessions)
            {
                if (!previous.Any(item => ReferenceEquals(item, session)))
                {
                    try { session.PlaybackInfoChanged += context.OnPlayback; }
                    catch { continue; }
                    added.Add(session);
                }
                next.Add(session);
            }

            var active = false;
            lock (_backendLock)
            {
                if (!_disposed && _current == context)
                {
                    context.Sessions = next;
                    active = true;
                }
            }
            if (!active)
            {
                context.DetachSessions(added);
                return false;
            }
            context.DetachSessions(previous.Where(old => !next.Any(item => ReferenceEquals(old, item))));
        }

        var readable = false;
        foreach (var session in sessions)
        {
            try
            {
                var info = session.GetPlaybackInfo();
                if (info == null) continue;
                var playing = info.PlaybackStatus == WinMedia.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                readable = true;
                if (playing) return true;
            }
            catch { /* A closing session cannot invalidate a different playing session. */ }
        }
        if (!readable && sessions.Length > 0) throw new InvalidOperationException("无法读取任何媒体会话。");
        return false;
    }

    internal static bool SameSessions<T>(IReadOnlyList<T> previous, IReadOnlyList<T> next) where T : class =>
        previous.Count == next.Count && next.All(current => previous.Any(old => ReferenceEquals(old, current)));

    public void Reset() => Detach(false);
    public void Dispose() => Detach(true);

    private void Detach(bool disposing)
    {
        Subscription? previous;
        lock (_backendLock)
        {
            if (disposing) _disposed = true;
            _generation++;
            previous = _current;
            _current = null;
        }
        if (previous != null) _ = Task.Run(previous.Detach);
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

    private readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(5);
    private readonly System.Threading.Timer _retry;
    private readonly SemaphoreSlim _brokerSlots = new(2, 2);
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
        _retry = new System.Threading.Timer(_ => RetryIfDue());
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
        ILogger<MediaPlaybackMonitorService>? logger = null,
        TimeSpan? requestTimeout = null)
    {
        _backend = backend;
        if (requestTimeout.HasValue) _requestTimeout = requestTimeout.Value;
        _notifyStatusChanged = notifyStatusChanged ?? throw new ArgumentNullException(nameof(notifyStatusChanged));
        _utcNowProvider = utcNowProvider ?? (static () => DateTimeOffset.UtcNow);
        _refreshThrottle = refreshThrottle ?? DefaultRefreshThrottle;
        _retryCooldown = retryCooldown ?? DefaultRetryCooldown;
        _logger = logger;
        _disposeToken = _disposeCts.Token;
        _retry = new System.Threading.Timer(_ => RetryIfDue());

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
            lock (_stateLock) _retry.Dispose();
            _ = _disposeCts.CancelAsync().ContinueWith(completed =>
            {
                _ = completed.Exception;
                _disposeCts.Dispose();
            }, TaskScheduler.Default);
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

    private void RetryIfDue()
    {
        lock (_stateLock)
        {
            if (_disposed != 0 || _isInitialized) return;
            var wait = _nextRetryUtc - _utcNowProvider();
            if (wait > TimeSpan.Zero)
            {
                _retry.Change(wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : wait,
                    Timeout.InfiniteTimeSpan);
                return;
            }
        }
        RequestRefresh(true);
    }

    private async Task<bool> QueryWithTimeoutAsync(IMediaPlaybackBackend backend, bool initialize, bool resync)
    {
        // Bound abandoned synchronous WinRT calls. One replacement can recover
        // while an old broker is stuck, without adding a worker on every retry.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_disposeToken);
        if (!_brokerSlots.Wait(0)) throw new TimeoutException("媒体会话服务仍无响应。");
        var token = request.Token;
        var job = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (initialize) await backend.EnsureInitializedAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return backend.QueryIsPlaying(resync);
            }
            finally { _brokerSlots.Release(); }
        });
        try { return await job.WaitAsync(_requestTimeout, _disposeToken).ConfigureAwait(false); }
        catch
        {
            _ = request.CancelAsync();
            _ = job.ContinueWith(faulted => { _ = faulted.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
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
                var isPlaying = await QueryWithTimeoutAsync(backend, shouldInitialize, resync).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_disposed != 0)
                    {
                        _refreshInFlight = false;
                        return;
                    }
                    _isInitialized = true;
                    _retry.Change(Timeout.Infinite, Timeout.Infinite);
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
                    if (_disposed == 0) _retry.Change(_retryCooldown, Timeout.InfiniteTimeSpan);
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
