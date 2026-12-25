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

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly object _leaseLock = new();
    private FaceRecognitionService? _service;
    private int _activeLeaseCount;
    private long _idleGeneration;
    private CancellationTokenSource? _idleCts;
    private bool _disposed;

    public async Task<FaceRecognitionLease?> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return null;
            }

            CancelIdleUnloadTimer();

            if (_service == null)
            {
                var candidate = await Task.Run(() =>
                {
                    DependencyPaths.RefreshResolvers();
                    var service = new FaceRecognitionService(DependencyPaths.GetDependencyRoot());
                    if (!service.Initialize())
                    {
                        service.Dispose();
                        return null;
                    }

                    return service;
                }, cancellationToken).ConfigureAwait(false);

                if (candidate == null || _disposed)
                {
                    candidate?.Dispose();
                    return null;
                }

                _service = candidate;
            }

            lock (_leaseLock)
            {
                _activeLeaseCount++;
                _idleGeneration++;
            }

            return new FaceRecognitionLease(_service, ReleaseLease);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<bool> TryUnloadAsync()
    {
        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_leaseLock)
            {
                if (_activeLeaseCount > 0)
                {
                    return false;
                }
            }

            CancelIdleUnloadTimer();
            var toDispose = _service;
            _service = null;
            if (toDispose != null)
            {
                await Task.Run(toDispose.Dispose).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void ReleaseLease()
    {
        long generation;
        CancellationTokenSource cts;
        lock (_leaseLock)
        {
            if (_activeLeaseCount > 0)
            {
                _activeLeaseCount--;
            }

            if (_activeLeaseCount > 0 || _disposed)
            {
                return;
            }

            _idleCts?.Cancel();
            _idleCts?.Dispose();
            cts = new CancellationTokenSource();
            _idleCts = cts;
            generation = ++_idleGeneration;
        }

        _ = ScheduleIdleUnloadAsync(generation, cts.Token);
    }

    private async Task ScheduleIdleUnloadAsync(long generation, CancellationToken token)
    {
        try
        {
            await Task.Delay(IdleUnloadDelay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_leaseLock)
            {
                if (_disposed || _activeLeaseCount > 0 || _idleGeneration != generation)
                {
                    return;
                }
            }

            var toDispose = _service;
            _service = null;
            toDispose?.Dispose();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void CancelIdleUnloadTimer()
    {
        lock (_leaseLock)
        {
            _idleGeneration++;
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
        }
    }

    public void Dispose()
    {
        lock (_leaseLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _idleGeneration++;
            _idleCts?.Cancel();
            _idleCts?.Dispose();
            _idleCts = null;
        }

        _stateLock.Wait();
        try
        {
            _service?.Dispose();
            _service = null;
        }
        finally
        {
            _stateLock.Release();
        }
    }
}
