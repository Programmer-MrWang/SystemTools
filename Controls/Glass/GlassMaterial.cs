using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace SystemTools.Controls.Glass;

internal enum GlassMaterial
{
    FrameLight, FrameDark, PanelLight, PanelDark, ButtonLight, ButtonDark, Accent
}

// Small immutable nine-patches carry the bevel, inner reflection and shadow. Their
// center stays translucent so the desktop compositor can update the view behind it.
internal sealed class GlassMaterialDraw : ICustomDrawOperation
{
    private static readonly Lazy<SKImage> FrameLight = Load("base-light");
    private static readonly Lazy<SKImage> FrameDark = Load("base-dark");
    private static readonly Lazy<SKImage> ButtonLight = Load("key-light");
    private static readonly Lazy<SKImage> ButtonDark = Load("key-dark");
    private static readonly Lazy<SKImage> Accent = Load("key-on");

    private readonly GlassMaterial _material;
    private readonly Rect _rect;
    private readonly float _radius;
    private readonly bool _shadow;
    private readonly Point _position;
    private readonly double _progress;
    public Rect Bounds { get; }

    public GlassMaterialDraw(GlassMaterial material, Rect rect, double radius, bool shadow, Point position = default, double progress = 0)
    {
        _material = material;
        _position = position;
        _progress = progress;
        _rect = rect;
        _radius = (float)Math.Clamp(radius, 0, Math.Min(rect.Width, rect.Height) / 2);
        _shadow = shadow;
        Bounds = shadow ? rect.Inflate(_radius * 16 / 60) : rect;
    }

    private static Lazy<SKImage> Load(string name) => new(() =>
    {
        using var stream = typeof(GlassMaterialDraw).Assembly
            .GetManifestResourceStream($"SystemTools.Glass.{name}.png");
        using var bitmap = SKBitmap.Decode(stream);
        bitmap.SetImmutable();
        return SKImage.FromBitmap(bitmap);
    });

    public void Render(ImmediateDrawingContext context)
    {
        var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature is null) return;
        using var lease = feature.Lease();
        Draw(lease.SkCanvas);
    }

    internal void Draw(SKCanvas canvas)
    {
        var image = _material switch
        {
            GlassMaterial.FrameLight or GlassMaterial.PanelLight => FrameLight.Value,
            GlassMaterial.FrameDark or GlassMaterial.PanelDark => FrameDark.Value,
            GlassMaterial.ButtonLight => ButtonLight.Value,
            GlassMaterial.ButtonDark => ButtonDark.Value,
            GlassMaterial.Accent => Accent.Value,
            _ => throw new InvalidOperationException()
        };

        float width = (float)_rect.Width, height = (float)_rect.Height;
        var rect = SKRect.Create(width, height);
        using var restore = new SKAutoCanvasRestore(canvas);
        bool frame = image.Width == 160;
        int inset = frame ? 78 : 56;
        int pad = frame ? 16 : 8;
        // Match the asset radius to DIPs before the canvas applies the monitor DPI.
        float scale = Math.Max(0.01f, _radius / (inset - pad));
        if (!_shadow || _radius < 1)
        {
            using var clip = new SKRoundRect(rect, _radius);
            canvas.ClipRoundRect(clip, SKClipOperation.Intersect, true);
        }

        if (_material is GlassMaterial.PanelDark or GlassMaterial.PanelLight)
        {
            using var fill = new SKPaint
            {
                IsAntialias = true,
                Color = _material == GlassMaterial.PanelDark
                    ? new SKColor(22, 29, 43, 213)
                    : new SKColor(247, 250, 255, 213)
            };
            canvas.DrawRoundRect(rect, _radius, _radius, fill);
        }

        canvas.Scale(scale);
        canvas.DrawImageNinePatch(image,
            new SKRectI(inset, inset, image.Width - inset, image.Height - inset),
            new SKRect(-pad, -pad, width / scale + pad, height / scale + pad), null);

        if (_progress > 0)
        {
            canvas.Scale(1 / scale);
            using var clip = new SKRoundRect(rect, _radius);
            canvas.ClipRoundRect(clip, SKClipOperation.Intersect, true);
            var center = new SKPoint((float)_position.X, (float)_position.Y);
            using var shader = SKShader.CreateRadialGradient(center, Math.Max(1, height * 1.35f),
                new[] { new SKColor(255, 255, 255, (byte)(88 * _progress)), new SKColor(255, 255, 255, 0) },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shader };
            canvas.DrawRect(rect, paint);
        }
    }

    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) =>
        other is GlassMaterialDraw draw && draw._material == _material && draw._rect == _rect &&
        draw._radius == _radius && draw._shadow == _shadow && draw._progress == _progress && draw._position == _position;
    public void Dispose() { } // Images are shared across all windows in this plugin load context.
}
