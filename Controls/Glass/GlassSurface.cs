/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SystemTools.Views;

namespace SystemTools.Controls.Glass;

// The desktop is sampled once. Geometry, edge reflections and foreground stay
// at the window's native resolution, independently of the sampling budget.
public sealed class GlassSurface : Control
{
    private static readonly IBrush LightFallback = Brush.Parse("#EBF5F5F4");
    private static readonly IBrush DarkFallback = Brush.Parse("#EA232323");
    private static readonly BoxShadows Shadow = new(new BoxShadow
    {
        Color = Color.FromArgb(38, 0, 0, 0), Blur = 14, OffsetY = 3
    });

    private static readonly IPen Rim = new Pen(new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(245, 255, 255, 255), 0.03),
            new GradientStop(Color.FromArgb(100, 255, 255, 255), 0.26),
            new GradientStop(Color.FromArgb(33, 255, 255, 255), 0.41),
            new GradientStop(Color.FromArgb(31, 10, 10, 10), 0.54),
            new GradientStop(Color.FromArgb(50, 255, 255, 255), 0.73),
            new GradientStop(Color.FromArgb(211, 255, 255, 255), 0.96)
        }
    }, .95);

    private double _radius;
    private bool _shadow;
    private bool _light;
    private Size _shapeSize;
    private StreamGeometry? _contour;
    internal bool Light => _light;
    internal Bitmap? Backdrop { get; private set; }
    internal event Action? BackdropChanged;

    internal void SetMaterial(bool light, double radius, bool shadow = false)
    {
        if (_light == light && _radius == radius && _shadow == shadow) return;
        if (_radius != radius) _contour = null;
        _light = light;
        _radius = radius;
        _shadow = shadow;
        InvalidateVisual();
    }

    internal void SetBackdrop(Bitmap? image)
    {
        Backdrop = image;
        InvalidateVisual();
        BackdropChanged?.Invoke();
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        double radius = Math.Min(_radius, Math.Min(rect.Width, rect.Height) / 2);
        if (_contour == null || _shapeSize != rect.Size)
        {
            _shapeSize = rect.Size;
            _contour = CreateContour(rect, radius);
        }
        if (_shadow)
            context.DrawRectangle(Brushes.Transparent, null, rect, radius, radius, Shadow);

        if (Backdrop is { } image)
        {
            using (context.PushGeometryClip(_contour))
                context.DrawImage(image, rect);
            context.DrawGeometry(null, Rim, _contour);
        }
        else
        {
            // Neutral opaque-enough surface while capture is unavailable or warming up.
            context.DrawGeometry(_light ? LightFallback : DarkFallback, null, _contour);
        }
    }

    private static StreamGeometry CreateContour(Rect rect, double radius)
    {
        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        double w = rect.Width, h = rect.Height;
        path.BeginFigure(new Point(radius, 0), true);
        // Match the superellipse used for the boundary normals in GlassOptics.
        void Corner(double cx, double cy, double angle)
        {
            for (int i = 0; i <= 24; i++)
            {
                double a = angle + i * Math.PI / 48;
                double x = Math.Cos(a), y = Math.Sin(a);
                path.LineTo(new Point(cx + radius * Math.CopySign(Math.Pow(Math.Abs(x), .8), x),
                    cy + radius * Math.CopySign(Math.Pow(Math.Abs(y), .8), y)));
            }
        }
        Corner(w - radius, radius, -Math.PI / 2);
        Corner(w - radius, h - radius, 0);
        Corner(radius, h - radius, Math.PI / 2);
        Corner(radius, radius, Math.PI);
        path.EndFigure(true);
        return geometry;
    }
}

public sealed class GlassButton : Decorator
{
    internal GlassSurface? Source { get; set; }
    internal bool Selected { get; set; }
    internal bool ShadowEnabled { get; set; } = true;
    private static readonly IBrush PressLight = Brush.Parse("#22FFFFFF");
    private static readonly IBrush PressDark = Brush.Parse("#25000000");
    private static readonly IBrush SelectedLight = Brush.Parse("#65FFFFFF");
    private static readonly IBrush SelectedDark = Brush.Parse("#56000000");
    private static readonly BoxShadows PressShadow = new(new BoxShadow
    {
        Color = Color.FromArgb(32, 0, 0, 0), Blur = 6, OffsetY = 2
    });

    private TopLevel? _host;
    private int? _pointer;
    private Point _origin;
    private Point _position;
    private double _progress;
    private double _velocity;
    private bool _framePending;
    private long _lastTick;
    private bool _reduceMotion;

    internal double ScaleDip { get; set; } = 3.5;
    internal bool HighlightEnabled { get; set; } = true;

    public GlassButton()
    {
        RenderTransformOrigin = RelativePoint.Center;
        AddHandler(PointerPressedEvent, OnPress, RoutingStrategies.Tunnel, true);
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width < 2 || rect.Height < 2) return;
        double r = Math.Min(rect.Width, rect.Height) * .5;
        double p = Math.Clamp(_progress, 0, 1);
        if (Selected)
            context.DrawRectangle(Source?.Light == true ? SelectedLight : SelectedDark, null, rect, r, r);
        if (p <= 0) return;

        using var opacity = context.PushOpacity(p);
        if (ShadowEnabled) context.DrawRectangle(Brushes.Transparent, null, rect, r, r, PressShadow);
        using var clip = context.PushClip(new RoundedRect(rect, r));
        if (!_reduceMotion && Source is { Backdrop: { } image } surface &&
            this.TranslatePoint(default, surface) is { } origin &&
            surface.Bounds.Width > 0 && surface.Bounds.Height > 0)
        {
            // Draw a magnified subsection of the same frame, anchored to the finger.
            double zoom = 1 + .16 * p;
            double sx = image.Size.Width / surface.Bounds.Width;
            double sy = image.Size.Height / surface.Bounds.Height;
            var sample = new Rect((origin.X + _position.X * (1 - 1 / zoom)) * sx,
                (origin.Y + _position.Y * (1 - 1 / zoom)) * sy,
                rect.Width * sx / zoom, rect.Height * sy / zoom);
            context.DrawImage(image, sample, rect);
        }
        var glow = new RadialGradientBrush
        {
            Center = new RelativePoint(_position, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(_position, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(HighlightEnabled ? (byte)62 : (byte)16, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(5, 255, 255, 255), 1)
            }
        };
        context.DrawRectangle(Source?.Light == true ? PressLight : PressDark, null, rect);
        context.DrawRectangle(glow, null, rect, r, r);
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            TopLevel.GetTopLevel(this) is not { } host) return;

        _reduceMotion = SystemMotionPreferences.ShouldReduceMotion();
        if (Source != null)
        {
            Source.BackdropChanged -= InvalidateVisual;
            Source.BackdropChanged += InvalidateVisual;
        }
        _origin = _position = e.GetPosition(this);
        _pointer = e.Pointer.Id;
        _host = host;
        // Leave capture and click ownership with the actual Button.
        host.AddHandler(PointerMovedEvent, OnMove, RoutingStrategies.Tunnel, true);
        host.AddHandler(PointerReleasedEvent, OnRelease, RoutingStrategies.Tunnel, true);
        host.AddHandler(PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Tunnel, true);
        _progress = Math.Max(_progress, 0.24);
        Schedule();
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Id != _pointer) return;
        _position = e.GetPosition(this);
        Schedule();
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Id == _pointer) EndPress();
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer.Id == _pointer) EndPress();
    }

    private void Unhook()
    {
        _host?.RemoveHandler(PointerMovedEvent, OnMove);
        _host?.RemoveHandler(PointerReleasedEvent, OnRelease);
        _host?.RemoveHandler(PointerCaptureLostEvent, OnCaptureLost);
        _host = null;
        _pointer = null;
    }

    private void EndPress()
    {
        Unhook();
        Schedule();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unhook();
        Reset();
        base.OnDetachedFromVisualTree(e);
    }

    private void Reset()
    {
        if (Source != null) Source.BackdropChanged -= InvalidateVisual;
        _framePending = false;
        _progress = _velocity = 0;
        RenderTransform = null;
    }

    private void Schedule()
    {
        if (_reduceMotion)
        {
            if (_pointer == null && Source != null) Source.BackdropChanged -= InvalidateVisual;
            _progress = _pointer == null ? 0 : 1;
            RenderTransform = null;
            InvalidateVisual();
            return;
        }
        if (_framePending || TopLevel.GetTopLevel(this) is not { } host) return;
        _framePending = true;
        _lastTick = Stopwatch.GetTimestamp();
        host.RequestAnimationFrame(Tick);
    }

    private void Tick(TimeSpan timestamp)
    {
        if (!_framePending) return;
        if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } host)
        {
            Unhook();
            Reset();
            return;
        }

        // Bound integration steps even when a slide transition delayed the frame.
        var now = Stopwatch.GetTimestamp();
        double remaining = Math.Min(0.1, Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds);
        _lastTick = now;
        double target = _pointer == null ? 0 : 1;
        while (remaining > 0)
        {
            double step = Math.Min(remaining, 1.0 / 120);
            _velocity += ((target - _progress) * 1150 - 46 * _velocity) * step;
            _progress += _velocity * step;
            remaining -= step;
        }

        if (Math.Abs(_progress - target) < 0.004 && Math.Abs(_velocity) < 0.12)
        {
            if (target == 0 && Source != null) Source.BackdropChanged -= InvalidateVisual;
            _progress = target;
            _velocity = 0;
            _framePending = false;
        }

        var offset = _position - _origin;
        double scale = 1 - .54 * ScaleDip * _progress / Math.Max(1, Bounds.Height);
        RenderTransform = _progress == 0 || ScaleDip <= 0 ? null : new MatrixTransform(
            Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(
                3 * Math.Tanh(offset.X / 50) * _progress, 3 * Math.Tanh(offset.Y / 50) * _progress));
        InvalidateVisual();
        if (_framePending) host.RequestAnimationFrame(Tick);
    }
}
*/
