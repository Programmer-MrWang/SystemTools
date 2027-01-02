using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace SystemTools.Helpers;

/// <summary>Cancellation also ends the wait when the host owns a non-cancellable authorization window.</summary>
internal static class AiUiOperation
{
    internal static async Task<bool> RunAsync(Func<CancellationToken, Task<bool>> show, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ui = Dispatcher.UIThread;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var linked = lifetime.Token;
        void OnShutdown(object? sender, EventArgs args)
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Task<bool> Start() => linked.IsCancellationRequested ? Task.FromCanceled<bool>(linked) : show(linked);

        ui.ShutdownStarted += OnShutdown;
        try
        {
            var task = ui.CheckAccess() ? Start() : ui.InvokeAsync(Start);
            return await task.WaitAsync(linked).ConfigureAwait(false);
        }
        finally { ui.ShutdownStarted -= OnShutdown; }
    }
}
