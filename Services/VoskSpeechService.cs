using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SystemTools.Shared;

namespace SystemTools.Services;

/// <summary>
/// Owns one persistent speech-recognition worker. The worker keeps the selected model loaded while
/// individual capture leases open and close the microphone for each turn.
/// </summary>
public sealed class VoskSpeechService(ILogger<VoskSpeechService> logger) : IDisposable
{
    private const int WorkerExitTimeoutMilliseconds = 3000;
    private static readonly TimeSpan ModelStartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CaptureStartupTimeout = TimeSpan.FromSeconds(5);
    private readonly ILogger<VoskSpeechService> _logger = logger;
    private readonly object _lock = new();
    private readonly object _stdinLock = new();
    private WorkerSession? _worker;
    private CaptureSession? _capture;
    private object? _exclusiveOwner;
    private long _nextCaptureId;
    private Task _retiringWorkers = Task.CompletedTask;
    private volatile bool _disposed;

    internal bool CanSwapWorker
    {
        get
        {
            lock (_lock)
            {
                return !_disposed && _worker is null && _capture is null &&
                       _exclusiveOwner is null && _retiringWorkers.IsCompleted;
            }
        }
    }

    internal sealed class WorkerSession
    {
        public required Process Process { get; init; }
        public int ModelLeases { get; set; }
        public int Waiters { get; set; }
        public ChildProcessJob? Job { get; set; }
        public TaskCompletionSource<bool> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CaptureSession
    {
        public required long Id { get; init; }
        public required WorkerSession Worker { get; init; }
        public required Action<string, bool> OnText { get; init; }
        public required Action<string> OnError { get; init; }
        public Action? OnSpeechActivity { get; init; }
        public Action<double>? OnAudioLevel { get; init; }
        public object? Owner { get; init; }
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Stopped { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration CancellationRegistration { get; set; }
        public CaptureStopMode RequestedStopMode { get; set; }
        public CaptureStopMode SentStopMode { get; set; }
    }

    private sealed record WorkerCommand(string Type, long CaptureId);

    private sealed record WorkerMessage(
        string? Type,
        string? Text,
        string? Message,
        double? Level,
        long? CaptureId);

    private enum CaptureStopMode
    {
        None,
        Finish,
        Discard
    }

    private enum StartCommandResult
    {
        Sent,
        Canceled,
        Unavailable
    }

    public bool IsDictationActive
    {
        get
        {
            lock (_lock)
            {
                return _capture is not null || _exclusiveOwner is not null;
            }
        }
    }

    public bool IsModelLoaded
    {
        get
        {
            lock (_lock)
            {
                return _worker is not null;
            }
        }
    }

    public event EventHandler? DictationStateChanged;

    /// <summary>Loads the model without opening the microphone.</summary>
    public async Task<IDisposable?> TryAcquireModelAsync(
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onError);

        if (!OperatingSystem.IsWindows())
        {
            onError("语音输入仅支持 Windows 麦克风。");
            return null;
        }

        var worker = await AcquireWorkerAsync(null, onError, cancellationToken).ConfigureAwait(false);
        return worker is null ? null : new ModelLease(this, worker);
    }

    /// <summary>
    /// Reserves speech recognition for a continuous conversation. Other AI chat windows cannot
    /// open the microphone while this session keeps the model warm.
    /// </summary>
    public async Task<ConversationSession?> TryAcquireConversationAsync(
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onError);

        if (!OperatingSystem.IsWindows())
        {
            onError("语音输入仅支持 Windows 麦克风。");
            return null;
        }

        var owner = new object();
        bool isBusy;
        lock (_lock)
        {
            isBusy = _disposed ||
                     _exclusiveOwner is not null ||
                     _capture is not null ||
                     _worker is { ModelLeases: > 0 } or { Waiters: > 0 };
            if (!isBusy)
            {
                _exclusiveOwner = owner;
            }
        }

        if (isBusy)
        {
            onError("另一个 AI 对话窗口正在使用语音输入，请先关闭该语音输入。");
            return null;
        }

        RaiseDictationStateChanged();
        var acquired = false;
        try
        {
            var worker = await AcquireWorkerAsync(owner, onError, cancellationToken).ConfigureAwait(false);
            if (worker is null)
            {
                return null;
            }

            lock (_lock)
            {
                if (_disposed ||
                    !ReferenceEquals(_exclusiveOwner, owner) ||
                    !ReferenceEquals(_worker, worker))
                {
                    return null;
                }

            }

            acquired = true;
            return new ConversationSession(this, worker, owner);
        }
        finally
        {
            if (!acquired)
            {
                ReleaseConversationReservation(owner);
            }
        }
    }

    /// <summary>Starts one microphone capture using an already loaded model.</summary>
    public async Task<IDisposable?> TryStartCaptureAsync(
        Action<string, bool> onText,
        Action<string> onError,
        CancellationToken cancellationToken = default)
        => await TryStartCaptureCoreAsync(
            onText,
            onError,
            onSpeechActivity: null,
            onAudioLevel: null,
            owner: null,
            cancellationToken);

    public async Task<IDisposable?> TryStartCaptureAsync(
        Action<string, bool> onText,
        Action<string> onError,
        Action<double> onAudioLevel,
        CancellationToken cancellationToken = default)
        => await TryStartCaptureCoreAsync(
            onText,
            onError,
            onSpeechActivity: null,
            onAudioLevel: onAudioLevel,
            owner: null,
            cancellationToken);

    private async Task<IDisposable?> TryStartCaptureCoreAsync(
        Action<string, bool> onText,
        Action<string> onError,
        Action? onSpeechActivity,
        Action<double>? onAudioLevel,
        object? owner,
        CancellationToken cancellationToken,
        bool discardOnCancellation = false)
    {
        ArgumentNullException.ThrowIfNull(onText);
        ArgumentNullException.ThrowIfNull(onError);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        WorkerSession? worker;
        CaptureSession capture;
        lock (_lock)
        {
            worker = _worker;
            var ownerCanCapture = owner is null
                ? _exclusiveOwner is null
                : ReferenceEquals(_exclusiveOwner, owner);
            if (_disposed ||
                worker is null ||
                _capture is not null ||
                !ownerCanCapture)
            {
                return null;
            }

            capture = new CaptureSession
            {
                Id = ++_nextCaptureId,
                Worker = worker,
                OnText = onText,
                OnError = onError,
                OnSpeechActivity = onSpeechActivity,
                OnAudioLevel = onAudioLevel,
                Owner = owner
            };
        }

        if (cancellationToken.CanBeCanceled)
        {
            capture.CancellationRegistration = cancellationToken.Register(() =>
            {
                lock (_lock)
                {
                    PromoteStopMode(
                        capture,
                        discardOnCancellation
                            ? CaptureStopMode.Discard
                            : CaptureStopMode.Finish);
                }

                _ = StopCaptureAsync(capture, owner, discardOnCancellation);
            });
        }

        try
        {
            var startResult = TrySendStartCommand(worker, capture, cancellationToken);
            if (startResult == StartCommandResult.Canceled)
            {
                capture.CancellationRegistration.Dispose();
                return null;
            }

            if (startResult == StartCommandResult.Unavailable)
            {
                onError("语音识别工作进程已不可用。");
                capture.CancellationRegistration.Dispose();
                return null;
            }

            var started = await capture.Started.Task.WaitAsync(
                CaptureStartupTimeout,
                cancellationToken);
            if (!started)
            {
                await StopCaptureAsync(capture, owner);
                return null;
            }

            RaiseDictationStateChanged();
            return new CaptureLease(this, capture);
        }
        catch (TimeoutException)
        {
            onError("麦克风已打开，但 5 秒内没有收到音频数据。请检查默认输入设备和麦克风权限。");
            await StopCaptureAsync(capture, owner);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopCaptureAsync(capture, owner, discardOnCancellation);
            return null;
        }
        catch (Exception ex)
        {
            onError($"无法启动语音输入：{ex.Message}");
            await StopCaptureAsync(capture, owner);
            return null;
        }
    }

    /// <summary>
    /// Starts a dictation session whose caller can await <see cref="DictationSession.FinishAsync"/>
    /// to receive the worker's final recognition result before releasing the model.
    /// </summary>
    public async Task<DictationSession?> TryStartDictationSessionAsync(
        Action<string, bool> onText,
        Action<string> onError,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        _ = context;
        var modelLease = await TryAcquireModelAsync(onError, cancellationToken);
        if (modelLease is null)
        {
            return null;
        }

        var captureLease = await TryStartCaptureAsync(onText, onError, cancellationToken);
        if (captureLease is null)
        {
            modelLease.Dispose();
            return null;
        }

        var capture = (CaptureLease)captureLease;
        var modelDisposed = 0;
        void DisposeModelOnce()
        {
            if (Interlocked.Exchange(ref modelDisposed, 1) == 0)
            {
                modelLease.Dispose();
            }
        }

        return new DictationSession(
            async () =>
            {
                try
                {
                    await capture.FinishAsync().ConfigureAwait(false);
                }
                finally
                {
                    DisposeModelOnce();
                }
            },
            async () =>
            {
                try { await capture.CancelAsync().ConfigureAwait(false); }
                finally { DisposeModelOnce(); }
            });
    }

    /// <summary>
    /// Compatibility wrapper used by callers that manage dictation through IDisposable.
    /// Disposing the returned lease gracefully stops capture and releases the model.
    /// </summary>
    public async Task<IDisposable?> TryStartDictationAsync(
        Action<string, bool> onText,
        Action<string> onError,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        return await TryStartDictationSessionAsync(onText, onError, context, cancellationToken);
    }

    public Task StopCaptureAsync() => StopCaptureAsync(expected: null, owner: null);

    /// <summary>
    /// Stops any active capture and synchronously shuts down the worker process on a background thread
    /// without marking this service disposed, allowing future sessions to restart cleanly.
    /// </summary>
    public async Task StopAndUnloadWorkerAsync(CancellationToken cancellationToken = default)
    {
        StopWorker(null, notifyCapture: true);
        Task retiring;
        lock (_lock) retiring = _retiringWorkers;
        await retiring.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopCaptureAsync(
        CaptureSession? expected,
        object? owner,
        bool discardResults = false)
    {
        CaptureSession? capture;
        WorkerSession? worker;
        CaptureStopMode modeToSend;
        var requestedMode = discardResults
            ? CaptureStopMode.Discard
            : CaptureStopMode.Finish;
        lock (_lock)
        {
            capture = _capture;
            if (expected is not null)
            {
                PromoteStopMode(expected, requestedMode);
            }

            if (capture is null ||
                (expected is not null && !ReferenceEquals(capture, expected)) ||
                (owner is not null && !ReferenceEquals(capture.Owner, owner)))
            {
                return;
            }

            PromoteStopMode(capture, requestedMode);
            modeToSend = capture.RequestedStopMode > capture.SentStopMode
                ? capture.RequestedStopMode
                : CaptureStopMode.None;
            if (modeToSend != CaptureStopMode.None)
            {
                capture.SentStopMode = modeToSend;
            }

            worker = capture.Worker;
        }

        try
        {
            if (modeToSend != CaptureStopMode.None &&
                !SendCommand(
                    worker,
                    new WorkerCommand(
                        modeToSend == CaptureStopMode.Discard
                            ? "cancel_capture"
                            : "stop_capture",
                        capture.Id)))
            {
                capture.Stopped.TrySetResult(true);
                ClearCapture(capture);
                RaiseDictationStateChanged();
                return;
            }

            await capture.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VoskSpeech] Capture stop acknowledgement failed");
            StopWorker(worker);
        }
    }

    private static void PromoteStopMode(CaptureSession capture, CaptureStopMode requestedMode)
    {
        if (requestedMode > capture.RequestedStopMode)
        {
            capture.RequestedStopMode = requestedMode;
        }
    }

    private async Task<WorkerSession?> AcquireWorkerAsync(
        object? owner, Action<string> onError, CancellationToken cancellationToken)
    {
        WorkerSession? session = null;
        var acquired = false;
        try
        {
            // The gate spans the final install check and spawn, never the model load
            // or download. Joining a startup does not give anyone else's token control.
            await SpeechDependencyInstaller.ActivationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_lock)
                {
                    if (_disposed) return null;
                    if (!ReferenceEquals(_exclusiveOwner, owner))
                        throw new InvalidOperationException("语音对话正在使用语音识别服务。");
                    session = _worker;
                    if (session != null) session.Waiters++;
                }

                if (session == null)
                {
                    var startInfo = await Task.Run(CreateStartInfo, cancellationToken).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_disposed || !ReferenceEquals(_exclusiveOwner, owner)) return null;
                        cancellationToken.ThrowIfCancellationRequested();
                        session = StartWorkerLocked(startInfo);
                        session.Waiters++;
                    }
                }
            }
            finally
            {
                SpeechDependencyInstaller.ActivationGate.Release();
            }

            if (!await session.Ready.Task.WaitAsync(ModelStartupTimeout, cancellationToken).ConfigureAwait(false))
            {
                onError("语音识别模型加载失败。");
                return null;
            }

            lock (_lock)
            {
                if (_disposed || cancellationToken.IsCancellationRequested ||
                    !ReferenceEquals(_worker, session) || !ReferenceEquals(_exclusiveOwner, owner)) return null;
                session.ModelLeases++;
                acquired = true;
                return session;
            }
        }
        catch (TimeoutException)
        {
            onError("语音识别模型加载超时，请检查模型文件是否完整。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The last waiter tears down an unused process in finally.
        }
        catch (Exception ex)
        {
            onError($"无法加载语音识别模型：{ex.Message}");
        }
        finally
        {
            if (session != null)
            {
                lock (_lock) session.Waiters--;
                if (!acquired) StopWorker(session, onlyIfUnused: true);
            }
        }
        return null;
    }

    private static ProcessStartInfo CreateStartInfo()
    {
        var check = DependencyPaths.CheckSpeechRecognitionDependencies();
        if (!check.IsAvailable) throw new InvalidOperationException(check.Message);
        var modelPath = DependencyPaths.FindSpeechRecognitionModelDirectory();
        var workerPath = DependencyPaths.FindSpeechRecognitionWorkerPath();
        if (modelPath is null || workerPath is null)
            throw new FileNotFoundException("语音识别模型或工作进程不存在。");

        TrustedPackages.VerifyWorker(workerPath);
        var startInfo = new ProcessStartInfo
        {
            FileName = workerPath,
            WorkingDirectory = Path.GetDirectoryName(workerPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(modelPath);
        return startInfo;
    }

    private WorkerSession StartWorkerLocked(ProcessStartInfo startInfo)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var session = new WorkerSession { Process = process };
        process.OutputDataReceived += OnWorkerOutput;
        process.ErrorDataReceived += OnWorkerErrorOutput;
        process.Exited += OnWorkerExited;
        try
        {
            if (!process.Start()) throw new InvalidOperationException("语音识别工作进程未能启动。");
            session.Job = ChildProcessJob.TryCreate();
            if (session.Job != null && !session.Job.TryAssignProcess(process))
            {
                session.Job.Dispose();
                session.Job = null;
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // Stop/exit callbacks observe a fully initialized process and job together.
            _worker = session;
            return session;
        }
        catch
        {
            RetireWorkerLocked(session);
            throw;
        }
    }

    private void RetireWorkerLocked(WorkerSession worker)
    {
        var shutdown = Task.Run(() => ShutdownProcess(worker.Process, worker.Job));
        _retiringWorkers = _retiringWorkers.IsCompleted ? shutdown : Task.WhenAll(_retiringWorkers, shutdown);
    }

    private void OnWorkerOutput(object sender, DataReceivedEventArgs e)
    {
        if (sender is not Process process || string.IsNullOrWhiteSpace(e.Data)) return;

        WorkerSession? worker;
        lock (_lock)
        {
            worker = _worker;
            if (worker is null || !ReferenceEquals(worker.Process, process)) return;
        }

        WorkerMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<WorkerMessage>(e.Data);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "[VoskSpeech] Invalid worker output: {Output}", e.Data);
            return;
        }

        CaptureSession? currentCapture;
        CaptureSession? capture;
        lock (_lock)
        {
            if (!ReferenceEquals(_worker, worker)) return;

            currentCapture = _capture;
            capture = currentCapture;
            if (capture is not null &&
                (!ReferenceEquals(capture.Worker, worker) ||
                 message?.CaptureId != capture.Id))
            {
                capture = null;
            }
        }

        switch (message?.Type)
        {
            case "model_ready":
                worker.Ready.TrySetResult(true);
                break;
            case "capture_started":
                capture?.Started.TrySetResult(true);
                break;
            case "partial" when capture is not null && !string.IsNullOrWhiteSpace(message.Text):
                SafeInvokeText(capture, message.Text!, false);
                break;
            case "speech_activity" when capture is not null:
                SafeInvokeSpeechActivity(capture);
                break;
            case "audio_level" when capture is not null:
                SafeInvokeAudioLevel(capture, message.Level ?? 0);
                break;
            case "final" when capture is not null && !string.IsNullOrWhiteSpace(message.Text):
                SafeInvokeText(capture, message.Text!, true);
                break;
            case "capture_stopped":
                if (capture is not null)
                {
                    ClearCapture(capture);
                    capture.Stopped.TrySetResult(true);
                    RaiseDictationStateChanged();
                }
                break;
            case "error":
            {
                var errorCapture = message.CaptureId is null
                    ? currentCapture
                    : capture;
                if (message.CaptureId is not null && errorCapture is null)
                {
                    break;
                }

                var error = string.IsNullOrWhiteSpace(message.Message)
                    ? "语音识别工作进程发生未知错误。"
                    : message.Message!;
                worker.Ready.TrySetResult(false);
                errorCapture?.Started.TrySetResult(false);
                errorCapture?.Stopped.TrySetResult(true);
                SafeInvokeError(errorCapture, error);
                StopWorker(worker);
                break;
            }
        }
    }

    private void SafeInvokeText(CaptureSession capture, string text, bool isFinal)
    {
        try
        {
            capture.OnText(text, isFinal);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VoskSpeech] Recognition callback failed");
        }
    }

    private void SafeInvokeSpeechActivity(CaptureSession capture)
    {
        try
        {
            capture.OnSpeechActivity?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VoskSpeech] Speech activity callback failed");
        }
    }

    private void SafeInvokeAudioLevel(CaptureSession capture, double level)
    {
        try
        {
            capture.OnAudioLevel?.Invoke(level);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VoskSpeech] Audio level callback failed");
        }
    }

    private void SafeInvokeError(CaptureSession? capture, string message)
    {
        try
        {
            capture?.OnError(message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VoskSpeech] Error callback failed");
        }
    }

    private void RaiseDictationStateChanged()
    {
        var handlers = DictationStateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[VoskSpeech] State change subscriber failed");
            }
        }
    }

    private void OnWorkerErrorOutput(object sender, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.Data))
        {
            _logger.LogDebug("[VoskSpeech.Worker] {Message}", e.Data);
        }
    }

    private void OnWorkerExited(object? sender, EventArgs e)
    {
        if (sender is not Process process) return;

        WorkerSession? worker;
        CaptureSession? capture;
        lock (_lock)
        {
            worker = _worker;
            if (worker is null || !ReferenceEquals(worker.Process, process)) return;
            _worker = null;
            _exclusiveOwner = null;
            capture = _capture;
            _capture = null;
        }

        worker.Ready.TrySetResult(false);
        capture?.Started.TrySetResult(false);
        capture?.Stopped.TrySetResult(true);
        capture?.CancellationRegistration.Dispose();
        if (!_disposed)
        {
            SafeInvokeError(capture, $"语音识别工作进程意外退出（代码 {TryGetExitCode(process)}）。");
        }

        RaiseDictationStateChanged();
        worker.Job?.Dispose();
        process.Dispose();
    }

    private void ClearCapture(CaptureSession expected)
    {
        WorkerSession? workerToStop = null;
        var cleared = false;
        lock (_lock)
        {
            if (ReferenceEquals(_capture, expected))
            {
                _capture = null;
                cleared = true;
                if (_worker is { ModelLeases: 0 } && _exclusiveOwner is null)
                {
                    workerToStop = _worker;
                }
            }
        }

        if (cleared)
        {
            expected.CancellationRegistration.Dispose();
        }

        if (workerToStop is not null)
        {
            StopWorker(workerToStop, onlyIfUnused: true);
        }
    }

    private void ReleaseModel(WorkerSession expected)
    {
        lock (_lock)
        {
            if (expected.ModelLeases > 0) expected.ModelLeases--;
        }
        StopWorker(expected, onlyIfUnused: true);
    }

    private void ReleaseConversationReservation(object owner)
    {
        WorkerSession? worker;
        lock (_lock)
        {
            if (!ReferenceEquals(_exclusiveOwner, owner)) return;
            _exclusiveOwner = null;
            worker = _worker;
        }
        if (worker != null) StopWorker(worker, onlyIfUnused: true);
        RaiseDictationStateChanged();
    }

    private void ReleaseConversation(WorkerSession expected, object owner)
    {
        ReleaseModel(expected);
        ReleaseConversationReservation(owner);
    }

    private StartCommandResult TrySendStartCommand(
        WorkerSession expected,
        CaptureSession capture,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(
            new WorkerCommand("start_capture", capture.Id));
        lock (_stdinLock)
        {
            lock (_lock)
            {
                var ownerCanCapture = capture.Owner is null
                    ? _exclusiveOwner is null
                    : ReferenceEquals(_exclusiveOwner, capture.Owner);
                if (cancellationToken.IsCancellationRequested ||
                    capture.RequestedStopMode != CaptureStopMode.None)
                {
                    return StartCommandResult.Canceled;
                }

                if (_disposed ||
                    !ReferenceEquals(_worker, expected) ||
                    _capture is not null ||
                    !ownerCanCapture ||
                    expected.Process.HasExited)
                {
                    return StartCommandResult.Unavailable;
                }

                _capture = capture;
                if (TryWriteCommandLocked(expected, payload))
                {
                    return StartCommandResult.Sent;
                }

                _capture = null;
                return StartCommandResult.Unavailable;
            }
        }
    }

    private bool SendCommand(WorkerSession expected, WorkerCommand command)
    {
        var payload = JsonSerializer.Serialize(command);
        lock (_stdinLock)
        {
            lock (_lock)
            {
                return TryWriteCommandLocked(expected, payload);
            }
        }
    }

    private bool TryWriteCommandLocked(WorkerSession expected, string payload)
    {
        if (!ReferenceEquals(_worker, expected) || expected.Process.HasExited)
        {
            return false;
        }

        try
        {
            expected.Process.StandardInput.WriteLine(payload);
            expected.Process.StandardInput.Flush();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VoskSpeech] Failed to send worker command {Command}", payload);
            return false;
        }
    }

    private void StopWorker(WorkerSession? expected, bool onlyIfUnused = false, bool notifyCapture = false)
    {
        CaptureSession? capture;
        lock (_lock)
        {
            var worker = _worker;
            if (worker is null || (expected is not null && !ReferenceEquals(worker, expected))) return;
            if (onlyIfUnused && (worker.ModelLeases != 0 || worker.Waiters != 0 ||
                                _exclusiveOwner != null || _capture != null)) return;
            _worker = null;
            _exclusiveOwner = null;
            capture = _capture;
            _capture = null;
            worker.Ready.TrySetResult(false);
            RetireWorkerLocked(worker);
        }

        capture?.Started.TrySetResult(false);
        capture?.Stopped.TrySetResult(true);
        capture?.CancellationRegistration.Dispose();
        if (notifyCapture) SafeInvokeError(capture, "语音识别服务正在停止或更新，请稍后重试。");
        RaiseDictationStateChanged();
    }

    internal static void ShutdownProcess(Process process, IDisposable? job = null)
    {
        try
        {
            if (!process.HasExited)
            {
                try
                {
                    process.StandardInput.WriteLine("shutdown");
                    process.StandardInput.Flush();
                }
                catch
                {
                    // Process stdin may not be redirected or may already be closed.
                }

                if (!process.WaitForExit(WorkerExitTimeoutMilliseconds))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch
            {
                // Process teardown is best effort.
            }
        }
        finally
        {
            job?.Dispose();
            process.Dispose();
        }
    }

    private static int TryGetExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; }
        catch { return -1; }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        StopWorker(null);
        Task retiring;
        lock (_lock) retiring = _retiringWorkers;
        retiring.GetAwaiter().GetResult();
    }

    private sealed class ModelLease(VoskSpeechService service, WorkerSession worker) : IDisposable
    {
        private VoskSpeechService? _service = service;
        public void Dispose() => Interlocked.Exchange(ref _service, null)?.ReleaseModel(worker);
    }

    private sealed class CaptureLease(VoskSpeechService service, CaptureSession capture) : IDisposable
    {
        private readonly VoskSpeechService _ownerService = service;
        private int _stopped;

        public Task FinishAsync()
        {
            return Interlocked.Exchange(ref _stopped, 1) == 0
                ? _ownerService.StopCaptureAsync(capture, capture.Owner, discardResults: false)
                : Task.CompletedTask;
        }

        public Task CancelAsync()
        {
            Volatile.Write(ref _stopped, 1);
            return _ownerService.StopCaptureAsync(capture, capture.Owner, discardResults: true);
        }

        public void Dispose()
        {
            _ = FinishAsync();
        }
    }

    public sealed class DictationSession : IAsyncDisposable, IDisposable
    {
        private readonly object _gate = new();
        private readonly Func<Task> _finishAsync;
        private readonly Func<Task> _cancel;
        private Task? _finishTask;
        private bool _canceled;

        internal DictationSession(Func<Task> finishAsync, Action cancel)
            : this(finishAsync, () => { cancel(); return Task.CompletedTask; }) { }

        internal DictationSession(Func<Task> finishAsync, Func<Task> cancel)
        {
            _finishAsync = finishAsync;
            _cancel = cancel;
        }

        public Task FinishAsync()
        {
            lock (_gate)
            {
                return _finishTask ??= _finishAsync();
            }
        }

        public void Cancel()
        {
            lock (_gate)
            {
                if (_canceled)
                {
                    return;
                }

                _canceled = true;
                var cancelTask = _cancel();
                _finishTask = _finishTask is null ? cancelTask : Task.WhenAll(_finishTask, cancelTask);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await FinishAsync().ConfigureAwait(false);
        }

        public void Dispose()
        {
            _ = FinishAsync();
        }
    }

    public sealed class ConversationSession : IAsyncDisposable
    {
        private VoskSpeechService? _service;
        private readonly WorkerSession _worker;
        private readonly object _owner;

        internal ConversationSession(
            VoskSpeechService service,
            WorkerSession worker,
            object owner)
        {
            _service = service;
            _worker = worker;
            _owner = owner;
        }

        public Task<IDisposable?> TryStartCaptureAsync(
            Action<string, bool> onText,
            Action<string> onError,
            Action onSpeechActivity,
            Action<double>? onAudioLevel = null,
            CancellationToken cancellationToken = default)
        {
            var service = Volatile.Read(ref _service);
            return service is null
                ? Task.FromResult<IDisposable?>(null)
                : service.TryStartCaptureCoreAsync(
                    onText,
                    onError,
                    onSpeechActivity,
                    onAudioLevel,
                    _owner,
                    cancellationToken,
                    discardOnCancellation: true);
        }

        public Task StopCaptureAsync()
        {
            var service = Volatile.Read(ref _service);
            return service is null
                ? Task.CompletedTask
                : service.StopCaptureAsync(expected: null, owner: _owner);
        }

        public Task CancelCaptureAsync()
        {
            var service = Volatile.Read(ref _service);
            return service is null
                ? Task.CompletedTask
                : service.StopCaptureAsync(
                    expected: null,
                    owner: _owner,
                    discardResults: true);
        }

        public async ValueTask DisposeAsync()
        {
            var service = Interlocked.Exchange(ref _service, null);
            if (service is null)
            {
                return;
            }

            await service.StopCaptureAsync(expected: null, owner: _owner);
            service.ReleaseConversation(_worker, _owner);
        }
    }
}
