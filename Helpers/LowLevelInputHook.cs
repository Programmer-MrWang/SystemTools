using System;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SystemTools.Helpers;

internal sealed class LowLevelInputHook : IDisposable
{
    private readonly WINDOWS_HOOK_ID _hookType;
    private readonly Action<WPARAM, LPARAM> _onEvent;
    private UnhookWindowsHookExSafeHandle? _hookHandle;
    private HOOKPROC? _hookProc;
    private int _disposed;

    private LowLevelInputHook(WINDOWS_HOOK_ID hookType, Action<WPARAM, LPARAM> onEvent)
    {
        _hookType = hookType;
        _onEvent = onEvent;
    }

    public bool IsActive =>
        Volatile.Read(ref _disposed) == 0 &&
        _hookHandle is { IsInvalid: false, IsClosed: false };

    public static LowLevelInputHook? TryInstall(
        WINDOWS_HOOK_ID hookType,
        Action<WPARAM, LPARAM> onEvent,
        out int lastWin32Error)
    {
        ArgumentNullException.ThrowIfNull(onEvent);

        var hook = new LowLevelInputHook(hookType, onEvent);
        if (hook.Install(out lastWin32Error))
        {
            return hook;
        }

        hook.Dispose();
        return null;
    }

    private bool Install(out int lastWin32Error)
    {
        _hookProc = HookCallback;
        using var moduleHandle = PInvoke.GetModuleHandle((string?)null);
        SafeHandle? hMod = moduleHandle.IsInvalid ? null : moduleHandle;
        var handle = PInvoke.SetWindowsHookEx(_hookType, _hookProc, hMod, 0);
        if (handle.IsInvalid)
        {
            lastWin32Error = Marshal.GetLastWin32Error();
            handle.Dispose();
            _hookProc = null;
            return false;
        }

        _hookHandle = handle;
        lastWin32Error = 0;
        return true;
    }

    private LRESULT HookCallback(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode >= 0 && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _onEvent(wParam, lParam);
            }
            catch
            {
                // 阻止托管异常跨过 Win32 低级钩子边界导致进程崩溃或钩子链破坏。
            }
        }

        // 现代 Windows 忽略首个 hhk 参数；直接传入 HHOOK.Null 以绕开 SafeHandle 重载的 DangerousAddRef 竞态。
        return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var handle = Interlocked.Exchange(ref _hookHandle, null);
        try
        {
            handle?.Dispose();
        }
        finally
        {
            var proc = Interlocked.Exchange(ref _hookProc, null);
            GC.KeepAlive(proc);
        }
    }
}
