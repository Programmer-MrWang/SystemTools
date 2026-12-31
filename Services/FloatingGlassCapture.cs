using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SystemTools.Controls.Glass;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using Rectangle = System.Drawing.Rectangle;

namespace SystemTools.Services;

// Only the optional edge effect and the explicit adaptive theme need desktop pixels.
// All state is owned by the UI thread except the private bitmap and edge table while sampling.
internal sealed class FloatingGlassCapture(MainWindowBackgroundCaptureService captureService, Action<double> setLuminance)
{
    internal readonly record struct Request(IntPtr Handle, Rectangle Area, double Radius,
        double Band, double Amount, int Interval, bool Adaptive);

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private IDisposable? _exclusion;
    private Request? _request;
    private Border? _layer;
    private Frame? _frame;
    private WriteableBitmap? _front;
    private WriteableBitmap? _back;
    private long _generation;
    private long _lastThemeTick;
    private bool _pending;
    private int _unchanged;

    public void Configure(Border layer, Request request)
    {
        if (_request == request && ReferenceEquals(_layer, layer)) return;
        Stop();
        _request = request;
        _layer = layer;
        _timer.Tick += OnTick;
        // Coalesce moves, size changes and settings edits before touching the desktop.
        Schedule(80);
    }

    private void Schedule(int ms)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(ms);
        _timer.Start();
    }

    public void Stop()
    {
        if (_request == null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _generation++;
        _request = null;
        _unchanged = 0;
        _lastThemeTick = 0;
        if (_layer != null) _layer.Background = null;
        _layer = null;
        _front?.Dispose();
        _back?.Dispose();
        _front = _back = null;
        _exclusion?.Dispose();
        _exclusion = null;
        if (!_pending) _frame?.Dispose();
        _frame = null;
    }

    private async void OnTick(object? sender, EventArgs args)
    {
        if (_request is not { } request || _pending) return;
        _timer.Stop();
        long generation = _generation;
        try
        {
            if (_layer is not { IsEffectivelyVisible: true } ||
                (WindowsSystemMemoryCleaner.TryGetMemoryLoadPercent(out int load) && load >= 95))
            {
                Stop();
                return;
            }
            if (_exclusion == null)
            {
                _exclusion = captureService.BeginExcludedWindowCapture(request.Handle);
                if (_exclusion == null)
                {
                    Stop();
                    return;
                }
                // Allow the compositor to remove our own window before the first copy.
                Schedule(60);
                return;
            }

            // Other plugins may change the affinity while this lease is alive.
            if (!MainWindowBackgroundCaptureService.IsExcludedFromCapture(request.Handle))
            {
                Stop();
                return;
            }

            long now = Environment.TickCount64;
            bool measure = request.Adaptive && (_lastThemeTick == 0 || now - _lastThemeTick >= 750);
            var frame = _frame ??= new Frame(request);
            _pending = true;
            var start = Stopwatch.GetTimestamp();
            (bool Changed, double? Luminance) result;
            try
            {
                result = await Task.Run(() => frame.Sample(measure));
            }
            finally
            {
                _pending = false;
                if (generation != _generation) frame.Dispose();
            }

            if (generation != _generation) return;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > 160)
            {
                Stop();
                return;
            }
            if (frame.Map is { SampleCount: 0 } && !request.Adaptive)
            {
                Stop();
                return;
            }
            if (result.Changed)
            {
                Present(frame.Map!, request.Area);
                _unchanged = 0;
            }
            else if (_unchanged < 5) _unchanged++;

            if (result.Luminance is { } luminance)
            {
                _lastThemeTick = now;
                setLuminance(luminance);
            }
            if (generation == _generation)
            {
                int delay = frame.Map is not { SampleCount: > 0 } ? 1000 :
                    _unchanged >= 5 ? 200 : request.Interval;
                Schedule(delay);
            }
        }
        catch (Exception ex)
        {
            // A lost desktop or an unsupported capture mode must not disable the buttons.
            Debug.WriteLine($"Glass capture suspended: {ex.Message}");
            if (generation == _generation) Stop();
        }
    }

    private void Present(GlassEdgeMap map, Rectangle area)
    {
        _back ??= new WriteableBitmap(new PixelSize(area.Width, area.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var target = _back.Lock())
        {
            if (target.RowBytes == area.Width * 4)
                Marshal.Copy(map.Pixels, 0, target.Address, map.Pixels.Length);
            else
                for (int y = 0; y < area.Height; y++)
                    Marshal.Copy(map.Pixels, y * area.Width, target.Address + y * target.RowBytes, area.Width);
        }
        (_front, _back) = (_back, _front);
        _layer!.Background = new ImageBrush { Source = _front, Stretch = Stretch.Fill };
    }

    private sealed class Frame(Request request) : IDisposable
    {
        private Bitmap? _bitmap;
        public GlassEdgeMap? Map { get; private set; }

        public (bool Changed, double? Luminance) Sample(bool measure)
        {
            var area = request.Area;
            if (!GlassEdgeMap.Fits(area.Width, area.Height)) throw new ArgumentOutOfRangeException(nameof(area));
            _bitmap ??= new Bitmap(area.Width, area.Height);
            using (var graphics = Graphics.FromImage(_bitmap))
                graphics.CopyFromScreen(area.Left, area.Top, 0, 0, area.Size);

            if (request.Band > 0)
                Map ??= new GlassEdgeMap(area.Width, area.Height, request.Radius, request.Band, request.Amount);
            double? value = null;
            if (measure)
            {
                double sum = 0;
                for (int y = 1; y < 10; y += 2)
                for (int x = 1; x < 24; x += 2)
                {
                    var c = _bitmap.GetPixel(x * area.Width / 24, y * area.Height / 10);
                    sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                }
                value = sum / 60;
            }
            return (Map?.Update(_bitmap) == true, value);
        }

        public void Dispose() => _bitmap?.Dispose();
    }
}
