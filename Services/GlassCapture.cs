/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SystemTools.ConfigHandlers;
using SystemTools.Controls.Glass;

namespace SystemTools.Services;

// One capture source per window. The compositor is free to animate controls without
// requesting a new desktop frame. Never enqueue a backlog of screen copies.
internal sealed class GlassCapture(MainWindowBackgroundCaptureService service, Action<bool> onLightChanged)
{
    private readonly record struct Options(double Radius, double Band, double Amount,
        double Blur, int Interval, bool Panel, bool? Light, bool ThemeOnly);
    private static readonly SemaphoreSlim CaptureSlot = new(1, 1);
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private Window? _window;
    private GlassSurface? _surface;
    private Options _options;
    private IDisposable? _exclusion;
    private IntPtr _handle;
    private Frame? _frame;
    private WriteableBitmap? _front, _back;
    private long _generation;
    private bool _busy, _moving;
    private bool? _light;
    private int _unchanged;
    private long _lastResize;
    private long _earliestCapture;
    private int _slowFrames;
    private bool _reduced;

    public void Configure(Window window, GlassSurface surface, LiquidGlassSettings settings,
        double radius, double scale = 1, bool panel = false, bool? light = null, bool themeOnly = false)
    {
        var options = new Options(radius, settings.RefractionHeight * scale,
            settings.RefractionAmount * scale, settings.BlurRadius * scale,
            (int)settings.BackdropRefreshIntervalMs, panel, light, themeOnly);
        if (window == _window && surface == _surface && options == _options) return;
        Stop();
        _options = options;
        _window = window;
        _surface = surface;
        window.Opened += OnOpened;
        window.PositionChanged += OnMoved;
        window.SizeChanged += OnResized;
        window.ScalingChanged += OnScalingChanged;
        window.PropertyChanged += OnWindowChanged;
        window.Closed += OnClosed;
        _timer.Tick += OnTick;
        if (window.IsVisible) Schedule(1);
    }

    private void Schedule(int ms)
    {
        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(ms);
        _timer.Start();
    }

    private void OnOpened(object? sender, EventArgs args) => Schedule(1);
    private void OnClosed(object? sender, EventArgs args) => Stop();

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty && e.Property != Window.WindowStateProperty) return;
        if (_window is { IsVisible: true, WindowState: not WindowState.Minimized }) Schedule(1);
        else Suspend();
    }

    private void OnMoved(object? sender, PixelPointEventArgs e)
    {
        _unchanged = 0;
        if (!_moving && !_busy && _window?.IsVisible == true)
            Schedule((int)Math.Max(1, _earliestCapture - Environment.TickCount64));
        _moving = true;
    }

    private void OnScalingChanged(object? sender, EventArgs e) => ResetGeometry();
    private void OnResized(object? sender, SizeChangedEventArgs e) => ResetGeometry();

    private void ResetGeometry()
    {
        _lastResize = Environment.TickCount64;
        if (!_busy && _window?.IsVisible == true) Schedule(45);
    }

    public void Stop()
    {
        if (_window is not { } window) return;
        window.Opened -= OnOpened;
        window.PositionChanged -= OnMoved;
        window.SizeChanged -= OnResized;
        window.ScalingChanged -= OnScalingChanged;
        window.PropertyChanged -= OnWindowChanged;
        window.Closed -= OnClosed;
        _timer.Tick -= OnTick;
        Suspend();
        _surface = null;
        _window = null;
        _light = null;
        _slowFrames = 0;
        _reduced = false;
    }

    private void Suspend()
    {
        _timer.Stop();
        _generation++;
        _surface?.SetBackdrop(null);
        _exclusion?.Dispose();
        _exclusion = null;
        _handle = IntPtr.Zero;
        _moving = false;
        _unchanged = 0;
        _earliestCapture = 0;
        if (!_busy) _frame?.Dispose();
        _frame = null;
        _front?.Dispose();
        _back?.Dispose();
        _front = _back = null;
    }

    private void Retry(int delay)
    {
        Suspend();
        _earliestCapture = Environment.TickCount64 + delay;
        if (_window?.IsVisible == true) Schedule(delay);
    }

    private async void OnTick(object? sender, EventArgs args)
    {
        _timer.Stop();
        if (_busy) { Schedule(50); return; }
        if (_window is not { IsVisible: true, WindowState: not WindowState.Minimized } window ||
            _surface is not { } surface) { Suspend(); return; }

        long generation = _generation;
        try
        {
            long remaining = _earliestCapture - Environment.TickCount64;
            if (remaining > 0)
            {
                Schedule((int)remaining);
                return;
            }
            if (WindowsSystemMemoryCleaner.TryGetMemoryLoadPercent(out int load) && load >= 95)
            {
                Retry(5000);
                return;
            }

            var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero) { Retry(500); return; }
            if (_exclusion == null || _handle != handle)
            {
                _exclusion?.Dispose();
                _handle = handle;
                _exclusion = service.BeginExcludedWindowCapture(handle);
                if (_exclusion == null) { Retry(5000); return; }
                _earliestCapture = Environment.TickCount64 + 60;
                Schedule(60); // Wait for DWM to remove our own foreground content.
                return;
            }
            if (!MainWindowBackgroundCaptureService.IsExcludedFromCapture(handle))
            {
                Retry(2000);
                return;
            }
            if (_frame != null && Environment.TickCount64 - _lastResize < 45)
            {
                Schedule(45);
                return;
            }

            var size = _options.ThemeOnly ? window.ClientSize : surface.Bounds.Size;
            if (size.Width < 4 || size.Height < 4) { Retry(250); return; }
            var origin = _options.ThemeOnly ? window.Position : surface.PointToScreen(default);
            var area = new PixelRect(origin, PixelSize.FromSize(size, window.RenderScaling));
            var virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (!virtualScreen.Contains(area.X, area.Y) || !virtualScreen.Contains(area.Right - 1, area.Bottom - 1))
            {
                Retry(500);
                return;
            }

            var profile = _options.ThemeOnly
                ? new GlassProfile(new PixelSize(24, 16), 0, 0, 0, 0, false, null)
                : GlassProfile.Create(area.Size, window.RenderScaling, _options.Radius, _options.Band,
                    _options.Amount, _options.Blur, _options.Panel, _options.Light, _reduced);
            if (_frame?.Profile != profile)
            {
                _frame?.Dispose();
                _frame = new Frame(profile, _options.ThemeOnly, _light);
            }
            var frame = _frame;
            if (!CaptureSlot.Wait(0)) { Schedule(20); return; }
            _busy = true;
            _moving = false;
            var start = Stopwatch.GetTimestamp();
            bool changed;
            try
            {
                changed = await Task.Run(() => frame.Sample(area));
            }
            finally
            {
                CaptureSlot.Release();
                _busy = false;
                if (generation != _generation) frame.Dispose();
            }
            if (generation != _generation) return;
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsed > 180) { _reduced = true; Retry(3000); return; }
            if (changed && !_options.ThemeOnly)
            {
                _slowFrames = elapsed >= 18 ? _slowFrames + 1 : 0;
                // Stay at the lower resolution for this session. Do not churn buffers
                // by alternating quality on successive slow and fast frames.
                if (_slowFrames >= 3) _reduced = true;
            }

            if (changed && frame.Optics is { } optics) Present(surface, optics.Pixels, profile.Size);
            if (_light != frame.Light)
            {
                _light = frame.Light;
                onLightChanged(frame.Light);
            }
            if (generation != _generation) return;
            _unchanged = changed || _moving ? 0 : Math.Min(8, _unchanged + 1);
            int active = _options.ThemeOnly ? 1000 : _options.Panel ? 42 : 24;
            int gap = Math.Max(8, (int)Math.Ceiling(elapsed * 2));
            _earliestCapture = Environment.TickCount64 + Math.Max(gap, active - (int)elapsed);
            int cadence = _options.ThemeOnly ? 1000 : _moving ? active :
                _unchanged >= 5 ? 220 : Math.Max(_options.Interval, _options.Panel ? 75 : 24);
            Schedule(Math.Max(gap, cadence - (int)elapsed));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Glass capture unavailable: {ex.Message}");
            if (generation == _generation) Retry(5000);
        }
    }

    private void Present(GlassSurface surface, int[] pixels, PixelSize size)
    {
        if (_back?.PixelSize != size)
        {
            _back?.Dispose();
            _back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        CopyFrame(_back, pixels);
        (_front, _back) = (_back, _front);
        surface.SetBackdrop(_front);
    }

    internal static void CopyFrame(WriteableBitmap destination, int[] pixels)
    {
        var size = destination.PixelSize;
        if (size.Width * size.Height != pixels.Length) throw new ArgumentException(nameof(pixels));
        using (var target = destination.Lock())
        {
            if (target.RowBytes == size.Width * 4)
                Marshal.Copy(pixels, 0, target.Address, pixels.Length);
            else
                for (int y = 0; y < size.Height; y++)
                    Marshal.Copy(pixels, y * size.Width, target.Address + y * target.RowBytes, size.Width);
        }
    }

    private sealed class Frame(GlassProfile profile, bool themeOnly, bool? previousLight) : IDisposable
    {
        public GlassProfile Profile { get; } = profile;
        private GlassDesktopSource? _source;
        public GlassOptics? Optics { get; private set; }
        public bool Light { get; private set; } = previousLight ?? true;

        public bool Sample(PixelRect area)
        {
            _source ??= new GlassDesktopSource(Profile.Size);
            var pixels = _source.Capture(area);
            if (themeOnly)
            {
                Light = GlassOptics.ChooseForeground(pixels, Profile.Size.Width, Profile.Size.Height, Light);
                return false;
            }
            Optics ??= new GlassOptics(Profile, previousLight);
            bool changed = Optics.Update(pixels);
            Light = Optics.Light;
            return changed;
        }

        public void Dispose() => _source?.Dispose();
    }
}
*/
