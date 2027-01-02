using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Services;

public class CameraCaptureService : IDisposable
{
    private const int MaxConsecutiveReadFailures = 75;
    private const int CapturePollIntervalMs = 33;
    private const int DefaultStopWaitMs = 1000;
    private const int DefaultReservationWaitMs = 2000;

    private static readonly object CameraReservationLock = new();
    private static readonly Dictionary<int, TaskCompletionSource> CameraReservations = [];

    private readonly object _lifecycleLock = new();
    // Stopping an unused service must not require the optional OpenCV assembly.
    private IDisposable? _capture;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private int? _reservedCameraIndex;
    private TaskCompletionSource? _reservationTcs;
    private long _sessionId;
    private Task _stopTask = Task.CompletedTask;
    private bool _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return !_disposed &&
                       _stopTask.IsCompleted &&
                       _captureTask is { IsCompleted: false };
            }
        }
    }

    public int? ActiveCameraIndex
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _reservedCameraIndex;
            }
        }
    }

    public CameraCaptureBackend ActiveBackend { get; private set; } = CameraCaptureBackend.Auto;

    // Preserve the public event without an EventHandler<Mat> backing field.
    // The host may inspect the plugin before optional assemblies are available.
    private readonly object _handlerLock = new();
    private Delegate? _frameCaptured;

    public event EventHandler<Mat>? FrameCaptured
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        add { lock (_handlerLock) _frameCaptured = Delegate.Combine(_frameCaptured, value); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        remove { lock (_handlerLock) _frameCaptured = Delegate.Remove(_frameCaptured, value); }
    }

    public event EventHandler<string>? CaptureFailed;

    public async Task<bool> StartAsync(
        int cameraIndex = 0,
        int width = 640,
        int height = 480,
        CameraCaptureBackend preferredBackend = CameraCaptureBackend.DirectShow,
        bool allowBackendFallback = true,
        CancellationToken cancellationToken = default)
    {
        var waited = await WaitForCameraReleaseAsync(cameraIndex, DefaultReservationWaitMs, cancellationToken)
            .ConfigureAwait(false);
        if (!waited || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return await Task.Run(
            () => Start(cameraIndex, width, height, preferredBackend, allowBackendFallback),
            cancellationToken).ConfigureAwait(false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool Start(
        int cameraIndex = 0,
        int width = 640,
        int height = 480,
        CameraCaptureBackend preferredBackend = CameraCaptureBackend.DirectShow,
        bool allowBackendFallback = true)
    {
        if (!RequestStop().Wait(DefaultStopWaitMs)) return false;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_stopTask.IsCompleted || _captureTask != null ||
                !TryReserveCamera(cameraIndex, out var reservationTcs))
            {
                return false;
            }

            VideoCapture? capture = null;
            CancellationTokenSource? pendingCts = null;
            var reservationOwnedByFields = false;
            try
            {
                var (openedCapture, actualBackend) = OpenCapture(cameraIndex, preferredBackend, allowBackendFallback);
                capture = openedCapture;
                if (openedCapture == null || !openedCapture.IsOpened())
                {
                    capture?.Dispose();
                    ReleaseCameraReservation(cameraIndex, reservationTcs);
                    return false;
                }

                TryApplyCaptureDimensions(openedCapture, width, height);

                var sessionId = ++_sessionId;
                var cts = new CancellationTokenSource();
                pendingCts = cts;
                var token = cts.Token;
                var captureTask = Task.Run(() => CaptureLoop(openedCapture, token, sessionId), token);

                _capture = openedCapture;
                _cts = cts;
                _captureTask = captureTask;
                _reservedCameraIndex = cameraIndex;
                _reservationTcs = reservationTcs;
                ActiveBackend = actualBackend;
                reservationOwnedByFields = true;
                pendingCts = null;
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SystemTools] 启动摄像头失败: {ex.Message}");
                pendingCts?.Dispose();
                capture?.Dispose();
                if (!reservationOwnedByFields)
                {
                    ReleaseCameraReservation(cameraIndex, reservationTcs);
                }
                return false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (VideoCapture? Capture, CameraCaptureBackend Backend) OpenCapture(
        int cameraIndex,
        CameraCaptureBackend preferredBackend,
        bool allowBackendFallback)
    {
        var backends = new List<CameraCaptureBackend> { preferredBackend };
        if (allowBackendFallback && preferredBackend == CameraCaptureBackend.DirectShow && OperatingSystem.IsWindows())
        {
            backends.Add(CameraCaptureBackend.MediaFoundation);
        }

        foreach (var backend in backends)
        {
            var api = backend switch
            {
                CameraCaptureBackend.DirectShow => VideoCaptureAPIs.DSHOW,
                CameraCaptureBackend.MediaFoundation => VideoCaptureAPIs.MSMF,
                _ => VideoCaptureAPIs.ANY
            };

            if (backend == CameraCaptureBackend.MediaFoundation &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS")))
            {
                // 避免 Windows MSMF 硬件转换导致部分 USB/展台摄像头打开耗时过长或挂起。
                Environment.SetEnvironmentVariable("OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS", "0");
            }

            VideoCapture? candidate = null;
            try
            {
                candidate = new VideoCapture(cameraIndex, api);
                if (candidate.IsOpened())
                {
                    return (candidate, backend);
                }

                candidate.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SystemTools] 使用后端 {backend} 打开摄像头 #{cameraIndex} 失败: {ex.Message}");
                candidate?.Dispose();
            }
        }

        return (null, CameraCaptureBackend.Auto);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TryApplyCaptureDimensions(VideoCapture capture, int width, int height)
    {
        try
        {
            if (width > 0)
            {
                capture.FrameWidth = width;
            }
            if (height > 0)
            {
                capture.FrameHeight = height;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 设置摄像头分辨率失败（将使用设备默认值）: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DeliverFrame(Mat frame)
    {
        Delegate? handlers;
        lock (_handlerLock) handlers = _frameCaptured;
        if (handlers == null) return;

        // Each subscriber owns its own copy. One preview can dispose a frame
        // immediately without invalidating the frame for the next subscriber.
        foreach (EventHandler<Mat> handler in handlers.GetInvocationList())
        {
            var copy = frame.Clone();
            try { handler(this, copy); }
            catch
            {
                copy.Dispose();
                throw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CaptureLoop(VideoCapture capture, CancellationToken cancellationToken, long sessionId)
    {
        var consecutiveFailures = 0;
        string? failureReason = null;

        try
        {
            using var frame = new Mat();
            while (!cancellationToken.IsCancellationRequested)
            {
                var readOk = capture.Read(frame);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (readOk && !frame.Empty())
                {
                    consecutiveFailures = 0;
                    DeliverFrame(frame);
                }
                else
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= MaxConsecutiveReadFailures)
                    {
                        failureReason = "摄像头画面中断，请检查设备连接、权限或切换其他摄像头。";
                        break;
                    }
                }

                if (cancellationToken.WaitHandle.WaitOne(CapturePollIntervalMs))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 摄像头采集循环异常退出: {ex.Message}");
            failureReason = "摄像头采集意外中断，请重试或切换其他摄像头。";
        }

        if (failureReason != null && !cancellationToken.IsCancellationRequested)
        {
            IDisposable? ownedCapture = null;
            CancellationTokenSource? ownedCts = null;
            int? ownedIndex = null;
            TaskCompletionSource? ownedReservationTcs = null;

            lock (_lifecycleLock)
            {
                if (_sessionId == sessionId && ReferenceEquals(_capture, capture))
                {
                    ownedCapture = _capture;
                    ownedCts = _cts;
                    ownedIndex = _reservedCameraIndex;
                    ownedReservationTcs = _reservationTcs;

                    _capture = null;
                    _cts = null;
                    _captureTask = null;
                    _reservedCameraIndex = null;
                    _reservationTcs = null;
                    ActiveBackend = CameraCaptureBackend.Auto;
                }
            }

            if (ownedCapture != null)
            {
                ReleaseCapture(ownedCapture, ownedCts, ownedIndex, ownedReservationTcs);
            }

            if (ownedCapture != null) CaptureFailed?.Invoke(this, failureReason);
        }
    }

    public void Stop() => RequestStop().Wait(DefaultStopWaitMs);

    public async Task StopAsync()
    {
        try { await RequestStop().WaitAsync(TimeSpan.FromMilliseconds(DefaultStopWaitMs)).ConfigureAwait(false); }
        catch (TimeoutException) { /* The background task retains ownership of the camera. */ }
    }

    private Task RequestStop()
    {
        lock (_lifecycleLock)
        {
            if (_captureTask == null) return _stopTask;

            var cts = _cts;
            var captureTask = _captureTask;
            var capture = _capture;
            var cameraIndex = _reservedCameraIndex;
            var reservationTcs = _reservationTcs;
            _cts = null;
            _captureTask = null;
            _capture = null;
            _reservedCameraIndex = null;
            _reservationTcs = null;
            _sessionId++;
            ActiveBackend = CameraCaptureBackend.Auto;
            cts?.Cancel();

            // A failing read may itself need the lifecycle lock. Keep the reservation
            // until Read and all callbacks have unwound, even after a timed-out Stop.
            return _stopTask = Task.Run(async () =>
            {
                try { await captureTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SystemTools] 停止摄像头采集时发生异常：{ex.Message}");
                }
                finally { ReleaseCapture(capture, cts, cameraIndex, reservationTcs); }
            });
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReleaseCapture(
        IDisposable? capture,
        CancellationTokenSource? cts,
        int? cameraIndex,
        TaskCompletionSource? reservationTcs)
    {
        try
        {
            if (capture is VideoCapture video && video.IsOpened())
            {
                video.Release();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 释放摄像头失败: {ex.Message}");
        }
        finally
        {
            try { capture?.Dispose(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            cts?.Dispose();
            if (cameraIndex is { } index)
            {
                ReleaseCameraReservation(index, reservationTcs);
            }
        }
    }

    private static async Task<bool> WaitForCameraReleaseAsync(
        int cameraIndex,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        Task? pendingReleaseTask;
        lock (CameraReservationLock)
        {
            pendingReleaseTask = CameraReservations.TryGetValue(cameraIndex, out var tcs)
                ? tcs.Task
                : null;
        }

        if (pendingReleaseTask == null)
        {
            return true;
        }

        try
        {
            var delayTask = Task.Delay(timeoutMs, cancellationToken);
            var completed = await Task.WhenAny(pendingReleaseTask, delayTask).ConfigureAwait(false);
            return ReferenceEquals(completed, pendingReleaseTask);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static bool TryReserveCamera(int cameraIndex, out TaskCompletionSource? reservationTcs)
    {
        lock (CameraReservationLock)
        {
            if (CameraReservations.ContainsKey(cameraIndex))
            {
                reservationTcs = null;
                return false;
            }

            reservationTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CameraReservations[cameraIndex] = reservationTcs;
            return true;
        }
    }

    private static void ReleaseCameraReservation(int cameraIndex, TaskCompletionSource? reservationTcs)
    {
        TaskCompletionSource? toComplete = null;
        lock (CameraReservationLock)
        {
            if (CameraReservations.TryGetValue(cameraIndex, out var current) &&
                (reservationTcs == null || ReferenceEquals(current, reservationTcs)))
            {
                CameraReservations.Remove(cameraIndex);
                toComplete = current;
            }
        }

        toComplete?.TrySetResult();
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }
        _ = RequestStop();

        GC.SuppressFinalize(this);
    }
}
