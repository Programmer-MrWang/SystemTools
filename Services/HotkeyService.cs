using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace SystemTools.Services;

internal interface IHotkeyPlatformBackend : IDisposable
{
    event EventHandler<int>? HotkeyPressed;

    bool TryRegister(int hotkeyId, int modifierKeys, uint virtualKey, out int win32Error);

    bool Unregister(int hotkeyId);
}

internal sealed class Win32HotkeyPlatformBackend : IHotkeyPlatformBackend
{
    private readonly HotkeyWindow _hotkeyWindow = new();
    private bool _disposed;

    public event EventHandler<int>? HotkeyPressed;

    public Win32HotkeyPlatformBackend()
    {
        _hotkeyWindow.HotkeyPressed += OnWindowHotkeyPressed;
    }

    public bool TryRegister(int hotkeyId, int modifierKeys, uint virtualKey, out int win32Error)
    {
        win32Error = 0;
        if (_disposed)
        {
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }

        try
        {
            if (_hotkeyWindow.Handle == IntPtr.Zero)
            {
                _hotkeyWindow.CreateHandle(new CreateParams());
            }

            if (!PInvoke.RegisterHotKey(
                    new HWND(_hotkeyWindow.Handle),
                    hotkeyId,
                    (HOT_KEY_MODIFIERS)((uint)modifierKeys | 0x4000u), // MOD_NOREPEAT
                    virtualKey))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            return true;
        }
        catch (Win32Exception ex)
        {
            win32Error = ex.NativeErrorCode != 0 ? ex.NativeErrorCode : Marshal.GetLastWin32Error();
            return false;
        }
        catch (Exception)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }
    }

    public bool Unregister(int hotkeyId)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            var handle = _hotkeyWindow.Handle;
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            return PInvoke.UnregisterHotKey(new HWND(handle), hotkeyId);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hotkeyWindow.HotkeyPressed -= OnWindowHotkeyPressed;
        _hotkeyWindow.Dispose();
    }

    private void OnWindowHotkeyPressed(object? sender, int hotkeyId)
    {
        HotkeyPressed?.Invoke(this, hotkeyId);
    }

    private sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;

        public event EventHandler<int>? HotkeyPressed;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                try
                {
                    HotkeyPressed?.Invoke(this, (int)m.WParam);
                }
                catch
                {
                    // 防止单个热键订阅者异常破坏 Win32 消息循环。
                }
            }

            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                try
                {
                    DestroyHandle();
                }
                catch
                {
                }
            }
        }
    }
}

public class HotkeyService : IHotkeyService, IDisposable
{
    private const int ErrorInvalidHandle = 6;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidWindowHandle = 1408;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly ILogger<HotkeyService> _logger;
    private readonly IHotkeyPlatformBackend _backend;
    private readonly bool _marshalToUiThread;
    private readonly object _lock = new();
    private readonly Dictionary<int, HotkeyInfo> _hotkeys = new();
    private int _nextHotkeyId = 0x9000;
    private int _suspendCount;
    private int _disposed;

    public event EventHandler<HotkeyEventArgs>? HotkeyPressed;
    public event EventHandler<HotkeyRegistrationStateChangedEventArgs>? HotkeyRegistrationStateChanged;

    public bool IsSuspended
    {
        get
        {
            lock (_lock)
            {
                return _suspendCount > 0;
            }
        }
    }

    public HotkeyService(ILogger<HotkeyService> logger)
        : this(logger, new Win32HotkeyPlatformBackend(), marshalToUiThread: true)
    {
    }

    internal HotkeyService(
        ILogger<HotkeyService> logger,
        IHotkeyPlatformBackend backend,
        bool marshalToUiThread = false)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _marshalToUiThread = marshalToUiThread;
        _backend.HotkeyPressed += OnBackendHotkeyPressed;
    }

    public int RegisterHotkey(int modifierKeys, uint virtualKey)
    {
        var result = TryRegisterHotkey(modifierKeys, virtualKey);
        if (!result.Succeeded)
        {
            throw new Win32Exception(result.Win32Error, result.ErrorMessage ?? "注册热键失败");
        }

        return result.HotkeyId;
    }

    public HotkeyRegistrationResult TryRegisterHotkey(int modifierKeys, uint virtualKey)
    {
        HotkeyRegistrationStateChangedEventArgs? pendingStateNotification = null;
        var result = InvokeOnHotkeyThread(() =>
        {
            lock (_lock)
            {
                if (_disposed != 0)
                {
                    return new HotkeyRegistrationResult(
                        false,
                        -1,
                        ErrorInvalidHandle,
                        "热键服务已停止");
                }

                if (virtualKey == 0)
                {
                    return new HotkeyRegistrationResult(
                        false,
                        -1,
                        ErrorInvalidParameter,
                        "热键按键无效");
                }

                var display = GetHotkeyDisplay(modifierKeys, virtualKey);

                foreach (var existing in _hotkeys.Values)
                {
                    if (existing.ModifierKeys != modifierKeys || existing.VirtualKey != virtualKey)
                    {
                        continue;
                    }

                    if (_suspendCount == 0 && !existing.IsRegisteredInOs)
                    {
                        if (!_backend.TryRegister(existing.Id, modifierKeys, virtualKey, out var retryError))
                        {
                            var retryMessage = FormatWin32Error(display, retryError);
                            _logger.LogWarning("复用并重新注册热键 {Hotkey} 失败：{Reason}", display, retryMessage);
                            return new HotkeyRegistrationResult(false, -1, retryError, retryMessage);
                        }

                        existing.IsRegisteredInOs = true;
                        pendingStateNotification = new HotkeyRegistrationStateChangedEventArgs(
                            existing.Id,
                            existing.ModifierKeys,
                            existing.VirtualKey,
                            succeeded: true);
                        _logger.LogInformation("热键 {Hotkey} 重新注册成功，ID: {Id}", display, existing.Id);
                    }

                    existing.RefCount++;
                    _logger.LogInformation(
                        "热键 {Hotkey} 已存在，复用已有热键 ID: {Id}（引用计数: {RefCount}，挂起中: {Suspended}）",
                        display, existing.Id, existing.RefCount, _suspendCount > 0);
                    return new HotkeyRegistrationResult(
                        true,
                        existing.Id,
                        DeferredWhileSuspended: _suspendCount > 0);
                }

                var id = AllocateId();
                if (id < 0) return new HotkeyRegistrationResult(false, -1, 1450, "可用的热键编号已用完。");
                if (_suspendCount > 0)
                {
                    _hotkeys[id] = new HotkeyInfo
                    {
                        Id = id,
                        ModifierKeys = modifierKeys,
                        VirtualKey = virtualKey,
                        Display = display,
                        RefCount = 1,
                        IsRegisteredInOs = false
                    };

                    _logger.LogInformation("当前热键已挂起，热键 {Hotkey} (ID: {Id}) 将在恢复后注册", display, id);
                    return new HotkeyRegistrationResult(true, id, DeferredWhileSuspended: true);
                }

                if (!_backend.TryRegister(id, modifierKeys, virtualKey, out var win32Error))
                {
                    var message = FormatWin32Error(display, win32Error);
                    _logger.LogWarning("注册热键 {Hotkey} 失败：{Reason}", display, message);
                    return new HotkeyRegistrationResult(false, -1, win32Error, message);
                }

                _hotkeys[id] = new HotkeyInfo
                {
                    Id = id,
                    ModifierKeys = modifierKeys,
                    VirtualKey = virtualKey,
                    Display = display,
                    RefCount = 1,
                    IsRegisteredInOs = true
                };

                _logger.LogInformation("热键 {Hotkey} 注册成功，ID: {Id}", display, id);
                return new HotkeyRegistrationResult(true, id);
            }
        }, new HotkeyRegistrationResult(false, -1, ErrorInvalidHandle, "热键服务正在关闭"));

        if (pendingStateNotification is not null)
        {
            RaiseRegistrationStateChanged(pendingStateNotification);
        }

        return result;
    }

    private int AllocateId()
    {
        const int first = 0x9000, last = 0xBFFF;
        for (var n = 0; n <= last - first; n++)
        {
            if (_nextHotkeyId is < first or > last) _nextHotkeyId = first;
            var id = _nextHotkeyId++;
            if (!_hotkeys.ContainsKey(id)) return id;
        }
        return -1;
    }

    public void UnregisterHotkey(int hotkeyId)
    {
        if (hotkeyId < 0)
        {
            return;
        }

        InvokeOnHotkeyThread(() =>
        {
            lock (_lock)
            {
                if (_disposed != 0)
                {
                    return;
                }

                if (!_hotkeys.TryGetValue(hotkeyId, out var info))
                {
                    return;
                }

                info.RefCount--;
                if (info.RefCount <= 0)
                {
                    if (info.IsRegisteredInOs)
                    {
                        _backend.Unregister(hotkeyId);
                        info.IsRegisteredInOs = false;
                    }

                    _hotkeys.Remove(hotkeyId);
                    _logger.LogInformation("热键 {Hotkey} (ID: {Id}) 已注销", info.Display, hotkeyId);
                }
                else
                {
                    _logger.LogDebug("热键 {Hotkey} (ID: {Id}) 引用计数减至 {Count}",
                        info.Display, hotkeyId, info.RefCount);
                }
            }
        });
    }

    public bool IsHotkeyRegistered(int modifierKeys, uint virtualKey)
    {
        lock (_lock)
        {
            foreach (var info in _hotkeys.Values)
            {
                if (info.ModifierKeys == modifierKeys &&
                    info.VirtualKey == virtualKey &&
                    info.IsRegisteredInOs)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 临时挂起所有热键（支持嵌套引用计数，用于录制新热键）
    /// </summary>
    public void SuspendAllHotkeys()
    {
        InvokeOnHotkeyThread(() =>
        {
            lock (_lock)
            {
                if (_disposed != 0)
                {
                    return;
                }

                _suspendCount++;
                if (_suspendCount != 1)
                {
                    _logger.LogDebug("热键挂起计数增至 {Count}", _suspendCount);
                    return;
                }

                foreach (var info in _hotkeys.Values)
                {
                    if (!info.IsRegisteredInOs)
                    {
                        continue;
                    }

                    _backend.Unregister(info.Id);
                    info.IsRegisteredInOs = false;
                    _logger.LogDebug("临时注销热键: {Hotkey} (ID: {Id})", info.Display, info.Id);
                }
            }
        });
    }

    /// <summary>
    /// 恢复所有热键注册（与 SuspendAllHotkeys 成对使用）
    /// </summary>
    public void ResumeAllHotkeys()
    {
        List<HotkeyRegistrationStateChangedEventArgs>? stateChanges = null;

        InvokeOnHotkeyThread(() =>
        {
            lock (_lock)
            {
                if (_disposed != 0)
                {
                    return;
                }

                if (_suspendCount <= 0)
                {
                    _logger.LogDebug("忽略多余的 ResumeAllHotkeys 调用（当前挂起计数为 0）");
                    return;
                }

                _suspendCount--;
                if (_suspendCount != 0)
                {
                    _logger.LogDebug("热键挂起计数减至 {Count}，暂不恢复注册", _suspendCount);
                    return;
                }

                foreach (var info in _hotkeys.Values)
                {
                    if (info.IsRegisteredInOs)
                    {
                        continue;
                    }

                    if (_backend.TryRegister(info.Id, info.ModifierKeys, info.VirtualKey, out var win32Error))
                    {
                        info.IsRegisteredInOs = true;
                        _logger.LogDebug("恢复热键注册: {Hotkey} (ID: {Id})", info.Display, info.Id);
                        stateChanges ??= [];
                        stateChanges.Add(new HotkeyRegistrationStateChangedEventArgs(
                            info.Id,
                            info.ModifierKeys,
                            info.VirtualKey,
                            succeeded: true));
                    }
                    else
                    {
                        var message = FormatWin32Error(info.Display, win32Error);
                        _logger.LogWarning("恢复热键注册失败: {Reason}", message);
                        stateChanges ??= [];
                        stateChanges.Add(new HotkeyRegistrationStateChangedEventArgs(
                            info.Id,
                            info.ModifierKeys,
                            info.VirtualKey,
                            succeeded: false,
                            win32Error: win32Error,
                            errorMessage: message));
                    }
                }
            }
        });

        if (stateChanges is null)
        {
            return;
        }

        foreach (var change in stateChanges)
        {
            RaiseRegistrationStateChanged(change);
        }
    }

    public string GetHotkeyDisplay(int modifierKeys, uint virtualKey)
    {
        var parts = new List<string>();

        if ((modifierKeys & 0x0002) != 0) parts.Add("Ctrl");
        if ((modifierKeys & 0x0001) != 0) parts.Add("Alt");
        if ((modifierKeys & 0x0004) != 0) parts.Add("Shift");
        if ((modifierKeys & 0x0008) != 0) parts.Add("Win");

        parts.Add(VirtualKeyToString(virtualKey));
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _backend.HotkeyPressed -= OnBackendHotkeyPressed;

        InvokeOnHotkeyThread(() =>
        {
            lock (_lock)
            {
                foreach (var info in _hotkeys.Values)
                {
                    if (info.IsRegisteredInOs)
                    {
                        _backend.Unregister(info.Id);
                        info.IsRegisteredInOs = false;
                    }
                }

                _hotkeys.Clear();
                _suspendCount = 0;
                _backend.Dispose();
            }
        });
    }

    private void OnBackendHotkeyPressed(object? sender, int hotkeyId)
    {
        HotkeyEventArgs? eventArgs = null;
        lock (_lock)
        {
            if (_disposed != 0 || _suspendCount > 0)
            {
                return;
            }

            if (_hotkeys.TryGetValue(hotkeyId, out var info) && info.IsRegisteredInOs)
            {
                eventArgs = new HotkeyEventArgs
                {
                    ModifierKeys = info.ModifierKeys,
                    VirtualKey = info.VirtualKey,
                    HotkeyId = hotkeyId
                };
            }
        }

        if (eventArgs is null)
        {
            return;
        }

        var handlers = HotkeyPressed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<HotkeyEventArgs>>())
        {
            try
            {
                handler(this, eventArgs);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "热键 {HotkeyId} 事件处理异常", eventArgs.HotkeyId);
            }
        }
    }

    private void RaiseRegistrationStateChanged(HotkeyRegistrationStateChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_marshalToUiThread && Avalonia.Application.Current != null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RaiseRegistrationStateChanged(args));
            return;
        }
        lock (_lock)
        {
            if (!_hotkeys.TryGetValue(args.HotkeyId, out var info) ||
                info.VirtualKey != args.VirtualKey || info.ModifierKeys != args.ModifierKeys ||
                info.IsRegisteredInOs != args.Succeeded) return;
        }
        var handlers = HotkeyRegistrationStateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList()
                     .Cast<EventHandler<HotkeyRegistrationStateChangedEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "热键 {HotkeyId} 注册状态通知处理异常", args.HotkeyId);
            }
        }
    }

    // 必须严格在获取 _lock 之前完成 UI 线程编组，确保单向锁序 (UI 线程 -> _lock) 避免互锁。
    private void InvokeOnHotkeyThread(Action action)
    {
        InvokeOnHotkeyThread(() =>
        {
            action();
            return true;
        }, fallbackOnShutdown: false);
    }

    private T InvokeOnHotkeyThread<T>(Func<T> action, T fallbackOnShutdown)
    {
        if (!_marshalToUiThread || Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }

        try
        {
            return Dispatcher.UIThread.Invoke(action);
        }
        catch (TaskCanceledException)
        {
            return fallbackOnShutdown;
        }
        catch (OperationCanceledException)
        {
            return fallbackOnShutdown;
        }
        catch (InvalidOperationException ex) when (Volatile.Read(ref _disposed) != 0)
        {
            _logger.LogDebug(ex, "热键服务正在关闭，跳过跨线程调度");
            return fallbackOnShutdown;
        }
    }

    private static string FormatWin32Error(string display, int win32Error)
    {
        return win32Error switch
        {
            ErrorHotkeyAlreadyRegistered => $"热键 {display} 已被系统或其他程序占用（错误码 {ErrorHotkeyAlreadyRegistered}）",
            ErrorInvalidParameter => $"热键 {display} 参数无效或不受系统支持（错误码 {ErrorInvalidParameter}）",
            ErrorInvalidWindowHandle => $"热键窗口句柄无效，无法注册 {display}（错误码 {ErrorInvalidWindowHandle}）",
            _ => $"注册热键 {display} 失败：{new Win32Exception(win32Error).Message}（错误码 {win32Error}）"
        };
    }

    private static string VirtualKeyToString(uint vk)
    {
        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrintScreen",
            0x2D => "Insert",
            0x2E => "Delete",
            0x30 => "0",
            0x31 => "1",
            0x32 => "2",
            0x33 => "3",
            0x34 => "4",
            0x35 => "5",
            0x36 => "6",
            0x37 => "7",
            0x38 => "8",
            0x39 => "9",
            0x41 => "A",
            0x42 => "B",
            0x43 => "C",
            0x44 => "D",
            0x45 => "E",
            0x46 => "F",
            0x47 => "G",
            0x48 => "H",
            0x49 => "I",
            0x4A => "J",
            0x4B => "K",
            0x4C => "L",
            0x4D => "M",
            0x4E => "N",
            0x4F => "O",
            0x50 => "P",
            0x51 => "Q",
            0x52 => "R",
            0x53 => "S",
            0x54 => "T",
            0x55 => "U",
            0x56 => "V",
            0x57 => "W",
            0x58 => "X",
            0x59 => "Y",
            0x5A => "Z",
            0x60 => "Num0",
            0x61 => "Num1",
            0x62 => "Num2",
            0x63 => "Num3",
            0x64 => "Num4",
            0x65 => "Num5",
            0x66 => "Num6",
            0x67 => "Num7",
            0x68 => "Num8",
            0x69 => "Num9",
            0x6A => "Num*",
            0x6B => "Num+",
            0x6C => "NumSeparator",
            0x6D => "Num-",
            0x6E => "Num.",
            0x6F => "Num/",
            0x70 => "F1",
            0x71 => "F2",
            0x72 => "F3",
            0x73 => "F4",
            0x74 => "F5",
            0x75 => "F6",
            0x76 => "F7",
            0x77 => "F8",
            0x78 => "F9",
            0x79 => "F10",
            0x7A => "F11",
            0x7B => "F12",
            0x7C => "F13",
            0x7D => "F14",
            0x7E => "F15",
            0x7F => "F16",
            0x80 => "F17",
            0x81 => "F18",
            0x82 => "F19",
            0x83 => "F20",
            0x84 => "F21",
            0x85 => "F22",
            0x86 => "F23",
            0x87 => "F24",
            0x91 => "ScrollLock",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => $"0x{vk:X2}"
        };
    }

    private sealed class HotkeyInfo
    {
        public int Id { get; set; }
        public int ModifierKeys { get; set; }
        public uint VirtualKey { get; set; }
        public string Display { get; set; } = "";
        public int RefCount { get; set; }
        public bool IsRegisteredInOs { get; set; }
    }
}
