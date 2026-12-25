using System;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace SystemTools.Triggers;

internal static class TriggerUiThreadHelper
{
    /// <summary>
    /// 确保触发器动作在 Avalonia UI 线程上执行，并在入队前与执行前两次复核存活条件。
    /// 后台线程统一通过非阻塞 <see cref="Dispatcher.Post(Action)"/> 投递，避免与 UI 线程的卸载流程死锁。
    /// </summary>
    public static void RunOnUiThread(
        Func<bool> canExecute,
        Action action,
        ILogger logger,
        string errorMessage)
    {
        if (!canExecute())
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ExecuteSafely(canExecute, action, logger, errorMessage);
            return;
        }

        Dispatcher.UIThread.Post(() => ExecuteSafely(canExecute, action, logger, errorMessage));
    }

    private static void ExecuteSafely(
        Func<bool> canExecute,
        Action action,
        ILogger logger,
        string errorMessage)
    {
        if (!canExecute())
        {
            return;
        }

        try
        {
            action();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ErrorMessage}", errorMessage);
        }
    }
}
