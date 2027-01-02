using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Controls;
using ClassIsland.Core;
using Microsoft.Extensions.Logging;

namespace SystemTools.Services;

public sealed class MainWindowClickService(
    MainWindowAreaService mainWindowAreaService,
    ILogger<MainWindowClickService> logger) : IDisposable
{
    private const int WhMouseLl = 14;
    private const uint WmLButtonDown = 0x0201;
    private const uint LlmhfInjected = 0x00000001;

    private readonly object _syncRoot = new();
    private readonly HashSet<EventHandler> _handlers = [];
    private LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook;

    public void Subscribe(EventHandler handler)
    {
        lock (_syncRoot)
        {
            if (!_handlers.Add(handler) || _handlers.Count != 1)
            {
                return;
            }

            InstallHook();
        }
    }

    public void Unsubscribe(EventHandler handler)
    {
        lock (_syncRoot)
        {
            _handlers.Remove(handler);
            if (_handlers.Count == 0)
            {
                RemoveHook();
            }
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            _handlers.Clear();
            RemoveHook();
        }
    }

    private void InstallHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            return;
        }

        _mouseProc ??= OnLowLevelMouse;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            logger.LogError(new Win32Exception(Marshal.GetLastWin32Error()), "无法监听主界面点击");
        }
    }

    private void RemoveHook()
    {
        if (_mouseHook == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero && unchecked((uint)wParam.ToInt64()) == WmLButtonDown)
            {
                var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                if ((info.Flags & LlmhfInjected) == 0)
                {
                    var point = new PixelPoint(info.Point.X, info.Point.Y);
                    var hit = GetAncestor(WindowFromPoint(info.Point), 2); // GA_ROOT, before focus changes
                    Dispatcher.UIThread.Post(() => ProcessLeftButtonDown(point, hit));
                }
            }
        }
        catch (Exception ex) { logger.LogDebug(ex, "忽略无效的主窗口点击事件"); }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void ProcessLeftButtonDown(PixelPoint point, IntPtr hit)
    {
        if (!IsInMainWindowArea(point) || hit == IntPtr.Zero ||
            AppBase.Current.MainWindow?.TryGetPlatformHandle()?.Handle is not { } main ||
            !IsMainWindowAboveHit(main, hit, h => GetWindow(h, 3)))
        {
            return;
        }

        EventHandler[] handlers;
        lock (_syncRoot)
        {
            handlers = _handlers.ToArray();
        }

        foreach (var handler in handlers)
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "主界面点击处理器执行失败");
            }
        }
    }

    private bool IsInMainWindowArea(PixelPoint point)
    {
        return mainWindowAreaService.GetVisibleAreas().Any(area => area.Contains(point.X, point.Y));
    }

    // Outside edit mode the host is intentionally click-through. WindowFromPoint
    // can return a window beneath it. A covering window above it must be ignored.
    internal static bool IsMainWindowAboveHit(nint main, nint hit, Func<nint, nint> previous)
    {
        if (main == 0 || hit == 0) return false;
        var seen = new HashSet<nint>();
        for (var current = hit; current != 0 && seen.Add(current); current = previous(current))
            if (current == main) return true;
        return false;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
}
