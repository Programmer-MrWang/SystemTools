using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace SystemTools.Services;

// 只有显式选择“自适应背景”时才采样。用一个小色样判断明暗，不将桌面画面绘制到悬浮窗。
internal sealed class FloatingWindowThemeSampler(
    MainWindowBackgroundCaptureService captureService, Action<bool> onThemeChanged)
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private Window? _window;
    private IDisposable? _lease;
    private IntPtr _handle;
    private bool _busy;
    private bool? _light;
    private long _generation;

    public void Start(Window window)
    {
        if (_window == window) return;
        Stop();
        _window = window;
        window.Closed += OnClosed;
        window.PropertyChanged += OnWindowChanged;
        _timer.Tick += OnTick;
        if (window.IsVisible) Schedule(1);
    }

    private void Schedule(int delay)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(delay);
        _timer.Start();
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty && e.Property != Window.WindowStateProperty) return;
        if (_window is { IsVisible: true, WindowState: not WindowState.Minimized }) Schedule(1);
        else Suspend();
    }

    private void OnClosed(object? sender, EventArgs e) => Stop();

    public void Stop()
    {
        if (_window == null) return;
        _window.Closed -= OnClosed;
        _window.PropertyChanged -= OnWindowChanged;
        _window = null;
        _timer.Tick -= OnTick;
        _light = null;
        Suspend();
    }

    private void Suspend()
    {
        _generation++;
        _timer.Stop();
        _lease?.Dispose();
        _lease = null;
        _handle = IntPtr.Zero;
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_busy) return;
        _timer.Stop();
        if (_window is not { IsVisible: true, WindowState: not WindowState.Minimized } window)
        {
            Suspend();
            return;
        }

        var generation = _generation;
        try
        {
            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (_lease == null || handle != _handle)
            {
                _lease?.Dispose();
                _handle = handle;
                _lease = captureService.BeginExcludedWindowCapture(handle);
                // 等待系统合成器应用窗口排除设置后再取色。
                Schedule(_lease == null ? 5000 : 80);
                return;
            }
            if (!MainWindowBackgroundCaptureService.IsExcludedFromCapture(handle))
            {
                Suspend();
                Schedule(5000);
                return;
            }

            var area = new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, window.RenderScaling));
            _busy = true;
            var luminance = await Task.Run(() => SampleLuminance(area));
            if (generation != _generation) return;
            if (luminance.HasValue)
            {
                bool light = luminance.Value >= (_light switch { true => 116, false => 148, null => 132 });
                if (_light != light)
                {
                    _light = light;
                    onThemeChanged(light);
                }
            }
            if (generation == _generation) Schedule(1000);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Adaptive window theme: {ex.Message}");
            if (generation != _generation) return;
            Suspend();
            Schedule(5000);
        }
        finally
        {
            _busy = false;
        }
    }

    private static double? SampleLuminance(PixelRect area)
    {
        var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
        if (area.Width < 1 || area.Height < 1 || !screen.Contains(area.X, area.Y) ||
            !screen.Contains(area.Right - 1, area.Bottom - 1)) return null;

        using var sample = new Bitmap(24, 16);
        using (var source = Graphics.FromHwnd(IntPtr.Zero))
        using (var target = Graphics.FromImage(sample))
        {
            var src = source.GetHdc();
            try
            {
                var dst = target.GetHdc();
                try
                {
                    const int halftone = 4;
                    const uint srcCopy = 0x00CC0020;
                    if (SetStretchBltMode(dst, halftone) == 0 || !SetBrushOrgEx(dst, 0, 0, IntPtr.Zero) ||
                        !StretchBlt(dst, 0, 0, 24, 16, src, area.X, area.Y, area.Width, area.Height, srcCopy))
                        return null;
                }
                finally { target.ReleaseHdc(dst); }
            }
            finally { source.ReleaseHdc(src); }
        }

        int sum = 0;
        for (int y = 1; y < sample.Height; y += 2)
        for (int x = 1; x < sample.Width; x += 2)
        {
            var c = sample.GetPixel(x, y);
            sum += (54 * c.R + 183 * c.G + 19 * c.B) >> 8;
        }
        return sum / 96.0;
    }

    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(
        IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, int sw, int sh, uint operation);
}
