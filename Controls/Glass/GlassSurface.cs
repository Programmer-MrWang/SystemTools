using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using SystemTools.Views;

namespace SystemTools.Controls.Glass;

// A transparent, non-capturing material. Only buttons participate in pointer animation.
public class GlassSurface : Decorator
{
    private GlassMaterial _material;
    private double _radius = 20;
    private bool _shadow;

    internal void SetMaterial(GlassMaterial material, double radius, bool shadow = false)
    {
        if (_material == material && _radius == radius && _shadow == shadow) return;
        _material = material;
        _radius = radius;
        _shadow = shadow;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context) => DrawMaterial(context, default, 0);

    protected void DrawMaterial(DrawingContext context, Point position, double progress)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        context.Custom(new GlassMaterialDraw(_material, new Rect(Bounds.Size), _radius, _shadow, position, progress));
    }
}

public sealed class GlassButton : GlassSurface
{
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

    public override void Render(DrawingContext context) =>
        DrawMaterial(context, _position, HighlightEnabled ? Math.Clamp(_progress, 0, 1) : 0);

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            TopLevel.GetTopLevel(this) is not { } host) return;

        _reduceMotion = SystemMotionPreferences.ShouldReduceMotion();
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
        _framePending = false;
        _progress = _velocity = 0;
        RenderTransform = null;
    }

    private void Schedule()
    {
        if (_reduceMotion)
        {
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
            _progress = target;
            _velocity = 0;
            _framePending = false;
        }

        var offset = _position - _origin;
        double scale = 1 + ScaleDip * _progress / Math.Max(1, Bounds.Height);
        RenderTransform = _progress == 0 || ScaleDip <= 0 ? null : new MatrixTransform(
            Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(
                3 * Math.Tanh(offset.X / 50) * _progress, 3 * Math.Tanh(offset.Y / 50) * _progress));
        InvalidateVisual();
        if (_framePending) host.RequestAnimationFrame(Tick);
    }
}
