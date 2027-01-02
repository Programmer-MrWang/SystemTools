using System;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Shared;

namespace SystemTools.Services;

public sealed class FaceRecognitionLease : IDisposable
{
    private Action? _onDispose;

    internal FaceRecognitionLease(FaceRecognitionService service, Action onDispose)
    {
        Service = service;
        _onDispose = onDispose;
    }

    public FaceRecognitionService Service { get; }

    public void Dispose()
    {
        Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}

/// <summary>
/// 统一托管 YuNet + SFace 人脸识别引擎实例：支持引用计数复用与 60 秒空闲自动卸载。
/// </summary>
public sealed class FaceRecognitionRuntimeHost : IDisposable
{
    public static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromSeconds(60);

    // Initialization and unload may block in native code. Only these operations use
    // the async gate. Returning a lease and shutting down never wait on that gate.
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly object _leaseLock = new();
    private readonly Func<FaceRecognitionService?> _create;
    private readonly TimeSpan _idleDelay;
    private FaceRecognitionService? _service;
    private int _activeLeaseCount;
    private CancellationTokenSource? _idleCts;
    private bool _disposed;

    public FaceRecognitionRuntimeHost() : this(CreateService, IdleUnloadDelay) { }

    internal FaceRecognitionRuntimeHost(Func<FaceRecognitionService?> create, TimeSpan idleDelay)
    {
        _create = create;
        _idleDelay = idleDelay;
    }

    private static FaceRecognitionService? CreateService()
    {
        DependencyPaths.RefreshResolvers();
        var service = new FaceRecognitionService(DependencyPaths.GetDependencyRoot());
        if (service.Initialize()) return service;
        service.Dispose();
        return null;
    }

    public async Task<FaceRecognitionLease?> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_leaseLock)
            {
                if (_disposed) return null;
                CancelIdleUnloadLocked();
                if (_service != null)
                {
                    _activeLeaseCount++;
                    return new FaceRecognitionLease(_service, ReleaseLease);
                }
            }

            var candidate = await Task.Run(_create, cancellationToken).ConfigureAwait(false);
            if (candidate == null) return null;
            lock (_leaseLock)
            {
                if (!_disposed && !cancellationToken.IsCancellationRequested)
                {
                    _service = candidate;
                    _activeLeaseCount++;
                    return new FaceRecognitionLease(candidate, ReleaseLease);
                }
            }

            candidate.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally { _stateLock.Release(); }
    }

    public Task<bool> TryUnloadAsync() => UnloadAsync(null, null);

    internal Task<bool> TryUnloadAndRemoveAsync(Action remove) => UnloadAsync(null, remove);

    private async Task<bool> UnloadAsync(CancellationTokenSource? expectedIdle, Action? remove)
    {
        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            FaceRecognitionService? old;
            lock (_leaseLock)
            {
                if (_activeLeaseCount > 0 || (expectedIdle != null && _idleCts != expectedIdle))
                    return false;
                CancelIdleUnloadLocked();
                old = _service;
                _service = null;
            }

            if (old != null || remove != null)
                await Task.Run(() =>
                {
                    old?.Dispose();
                    remove?.Invoke();
                }).ConfigureAwait(false);
            return true;
        }
        finally { _stateLock.Release(); }
    }

    private void ReleaseLease()
    {
        CancellationTokenSource? timer;
        lock (_leaseLock)
        {
            if (--_activeLeaseCount != 0) return;
            timer = _disposed ? null : new CancellationTokenSource();
            _idleCts = timer;
        }
        _ = UnloadWhenIdleAsync(timer);
    }

    private async Task UnloadWhenIdleAsync(CancellationTokenSource? timer)
    {
        try
        {
            if (timer != null) await Task.Delay(_idleDelay, timer.Token).ConfigureAwait(false);
            await UnloadAsync(timer, null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timer?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 卸载人脸识别模型失败：{ex.Message}");
        }
        finally
        {
            lock (_leaseLock)
            {
                if (ReferenceEquals(_idleCts, timer)) _idleCts = null;
                timer?.Dispose();
            }
        }
    }

    private void CancelIdleUnloadLocked()
    {
        var old = _idleCts;
        _idleCts = null;
        old?.Cancel();
    }

    public void Dispose()
    {
        lock (_leaseLock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelIdleUnloadLocked();
            if (_activeLeaseCount > 0) return; // The last lease owns final disposal.
        }
        _ = UnloadWhenIdleAsync(null);
    }
}
