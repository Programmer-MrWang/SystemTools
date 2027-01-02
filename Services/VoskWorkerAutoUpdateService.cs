using System.IO;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SystemTools.ConfigHandlers;
using SystemTools.Shared;

namespace SystemTools.Services;

/// <summary>
/// Performs a one-time silent background update when a user who already downloaded an older
/// cached VoskWorker launches a newer plugin version. Never downloads for users who have never
/// installed VoskWorker, and never interrupts an active speech session.
/// </summary>
public sealed class VoskWorkerAutoUpdateService : IDisposable
{
    private static readonly TimeSpan DefaultStartupDelay = TimeSpan.FromSeconds(5);

    private readonly MainConfigHandler _configHandler;
    private readonly VoskSpeechService _speechService;
    private readonly ILogger<VoskWorkerAutoUpdateService> _logger;
    private readonly Func<string> _getDependencyRoot;
    private readonly Func<string> _getWorkerDirectory;
    private readonly string _workerUrl;
    private readonly string _expectedMd5;
    private readonly TimeSpan _startupDelay;
    private readonly Func<string, string, string, string, Func<bool>, CancellationToken, Task> _downloadAndInstallAsync;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _started;
    private int _isUpdating;
    private volatile bool _disposed;
    private readonly object _lifetimeLock = new();

    public VoskWorkerAutoUpdateService(
        VoskSpeechService speechService,
        ILogger<VoskWorkerAutoUpdateService> logger)
        : this(
            GlobalConstants.MainConfig ?? throw new InvalidOperationException("MainConfig 尚未初始化。"),
            speechService,
            logger,
            DependencyPaths.GetDependencyRoot,
            DependencyPaths.GetDownloadedSpeechRecognitionWorkerDirectory,
            SpeechDependencyInstaller.VoskWorkerUrl,
            SpeechDependencyInstaller.VoskWorkerMd5,
            DefaultStartupDelay,
            DefaultDownloadAndInstallAsync)
    {
    }

    internal VoskWorkerAutoUpdateService(
        MainConfigHandler configHandler,
        VoskSpeechService speechService,
        ILogger<VoskWorkerAutoUpdateService> logger,
        Func<string> getDependencyRoot,
        Func<string> getWorkerDirectory,
        string workerUrl,
        string expectedMd5,
        TimeSpan startupDelay,
        Func<string, string, string, string, Func<bool>, CancellationToken, Task>? downloadAndInstallAsync = null)
    {
        _configHandler = configHandler;
        _speechService = speechService;
        _logger = logger;
        _getDependencyRoot = getDependencyRoot;
        _getWorkerDirectory = getWorkerDirectory;
        _workerUrl = workerUrl;
        _expectedMd5 = expectedMd5;
        _startupDelay = startupDelay;
        _downloadAndInstallAsync = downloadAndInstallAsync ?? DefaultDownloadAndInstallAsync;
    }

    public bool IsUpdating => Volatile.Read(ref _isUpdating) != 0;

    public event EventHandler? StateChanged;

    public void Start()
    {
        if (_disposed || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        lock (_lifetimeLock)
        {
            if (_disposed) return;
            var token = _disposeCts.Token;
            _ = Task.Run(() => RunOnceAsync(token));
        }
    }

    internal async Task<bool> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !ShouldAttemptSilentUpdate())
        {
            return false;
        }

        if (_startupDelay > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(_startupDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        if (_disposed || !ShouldAttemptSilentUpdate())
        {
            return false;
        }

        if (!await SpeechDependencyInstaller.WorkerInstallGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        Volatile.Write(ref _isUpdating, 1);
        RaiseStateChanged();
        try
        {
            if (_disposed || !ShouldAttemptSilentUpdate())
            {
                return false;
            }

            var dependencyRoot = _getDependencyRoot();
            var workerDirectory = _getWorkerDirectory();
            _logger.LogInformation("[SystemTools] 检测到旧版 VoskWorker，开始后台静默更新。");

            await _downloadAndInstallAsync(
                _workerUrl,
                _expectedMd5,
                dependencyRoot,
                workerDirectory,
                CanSwapWorkerSafely,
                cancellationToken).ConfigureAwait(false);

            RecordAutoUpdateAttempt();
            _logger.LogInformation("[SystemTools] 已静默更新语音识别服务（VoskWorker）至最新版本。");
            return true;
        }
        catch (Exception ex) when (ex is SpeechWorkerBusyException or IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("[SystemTools] 语音识别服务正在使用中，已延后静默更新；可在主设置手动点击更新。");
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            RecordAutoUpdateAttempt();
            _logger.LogWarning(
                ex,
                "[SystemTools] 自动静默更新语音识别服务（VoskWorker）失败，已保留旧版，可在主设置手动点击更新。");
            return false;
        }
        finally
        {
            Volatile.Write(ref _isUpdating, 0);
            SpeechDependencyInstaller.WorkerInstallGate.Release();
            RaiseStateChanged();
        }
    }

    internal bool ShouldAttemptSilentUpdate()
    {
        try
        {
            var workerDirectory = _getWorkerDirectory();
            if (!SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(workerDirectory, _expectedMd5))
            {
                return false;
            }

            return !string.Equals(
                _configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5,
                _expectedMd5,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool CanSwapWorkerSafely() =>
        !_disposed && _speechService.CanSwapWorker;

    private void RecordAutoUpdateAttempt()
    {
        try
        {
            _configHandler.Data.LastVoskWorkerAutoUpdateAttemptMd5 = _expectedMd5;
            _configHandler.ScheduleSave();
        }
        catch
        {
            // Ignore config write failure on shutdown.
        }
    }

    private void RaiseStateChanged()
    {
        var handlers = StateChanged;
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
                _logger.LogDebug(ex, "[SystemTools] VoskWorkerAutoUpdateService StateChanged subscriber failed");
            }
        }
    }

    private static Task DefaultDownloadAndInstallAsync(
        string url,
        string expectedMd5,
        string dependencyRoot,
        string workerDirectory,
        Func<bool> canSwapNow,
        CancellationToken cancellationToken)
    {
        return SpeechDependencyInstaller.DownloadAndInstallWorkerAsync(
            url,
            expectedMd5,
            dependencyRoot,
            workerDirectory,
            stopRunningWorkerAsync: null,
            progress: null,
            cancellationToken,
            canSwapNow);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lifetimeLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignore concurrent cancellation.
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }
}
