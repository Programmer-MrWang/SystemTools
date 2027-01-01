/* 液态玻璃已停用，保留实现供后续维护。
using System;
using Avalonia;

namespace SystemTools.Controls.Glass;

// All distances below are in sample pixels. Keep text, hit testing and the specular
// contour at native DPI even when the optical background is much smaller.
internal readonly record struct GlassProfile(PixelSize Size, double Radius, double Band,
    double Distance, double Blur, bool Panel, bool? Light)
{
    public const int PixelBudget = 150_000;

    public static GlassProfile Create(PixelSize source, double dpi, double radius, double band,
        double distance, double blur, bool panel, bool? light, bool reduced = false)
    {
        if (source.Width < 4 || source.Height < 4 || !double.IsFinite(dpi) || dpi <= 0)
            throw new ArgumentOutOfRangeException(nameof(source));

        double scale = Math.Min(1, Math.Min((panel ? 0.65 : 1.5) / dpi,
            Math.Sqrt(PixelBudget / ((double)source.Width * source.Height))));
        if (reduced) scale *= 0.67;
        var size = new PixelSize(Math.Max(2, (int)(source.Width * scale)),
            Math.Max(2, (int)(source.Height * scale)));
        double unit = dpi * scale;
        double limit = Math.Min(size.Width, size.Height) * 0.5;
        return new GlassProfile(size, Math.Min(radius * unit, limit), Math.Min(band * unit, limit),
            Math.Min(distance * unit, limit - 1), blur * unit, panel, light);
    }
}

internal sealed class GlassOptics
{
    private readonly record struct Ray(int Index, float X, float Y, byte Sharpness, byte Reflection);
    private readonly GlassProfile _profile;
    private readonly int[] _source;
    private readonly int[] _scratch;
    private readonly int[] _soft;
    private readonly Ray[] _rays;
    private readonly int _rayCount;
    private readonly int[] _veil = new int[256];
    private bool _ready;
    public int[] Pixels { get; }
    public bool Light { get; private set; }
    internal int RayCount => _rayCount;

    public GlassOptics(GlassProfile profile, bool? previousLight = null)
    {
        _profile = profile;
        int w = profile.Size.Width, h = profile.Size.Height;
        int length = checked(w * h);
        if (w < 2 || h < 2 || length > GlassProfile.PixelBudget)
            throw new ArgumentOutOfRangeException(nameof(profile));

        _source = new int[length];
        _scratch = new int[length];
        _soft = new int[length];
        Pixels = new int[length];
        Light = profile.Light ?? previousLight ?? true;

        // Snell refraction at a curved meniscus. Only the perimeter has a non-zero
        // slope. Precompute rays once per geometry, never per animation frame.
        double r = profile.Radius, band = profile.Band;
        if (band <= 0 || profile.Distance <= 0)
        {
            _rays = [];
            return;
        }
        int border = (int)Math.Ceiling(band + 2);
        _rays = new Ray[Math.Min(length, 2 * (w + h) * border)];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double dx = x + .5 - w * .5, dy = y + .5 - h * .5;
            double ax = Math.Abs(dx) + r - w * .5, ay = Math.Abs(dy) + r - h * .5;
            double nx, ny, depth;
            if (ax > 0 && ay > 0)
            {
                // Superellipse with a continuous transition into the straight edges.
                double len = Math.Pow(Math.Pow(ax, 2.5) + Math.Pow(ay, 2.5), .4);
                depth = r - len;
                if (depth < 0 || depth >= band) continue;
                nx = ax * Math.Sqrt(ax);
                ny = ay * Math.Sqrt(ay);
                double inv = 1 / Math.Sqrt(nx * nx + ny * ny);
                nx *= inv;
                ny *= inv;
            }
            else
            {
                depth = r - Math.Max(ax, ay);
                if (depth >= band) continue;
                nx = ax >= ay ? 1 : 0;
                ny = 1 - nx;
            }

            double slope = 1 - depth / band;
            double sine = Math.Min(.9998, slope * slope);
            double offset = profile.Distance * Math.Tan(Math.Asin(sine) - Math.Asin(sine / 1.43));
            // Reserve a sharp, narrow band for the optical edge even on frosted panels.
            double t = Math.Clamp((slope - .15) / .72, 0, 1);
            nx *= Math.Sign(dx);
            ny *= Math.Sign(dy);
            double normalLight = -.57 * nx - .82 * ny;
            double specular = Math.Pow(Math.Abs(normalLight), 5) * Math.Pow(slope, 8);
            _rays[_rayCount++] = new Ray(y * w + x, (float)(offset * nx), (float)(offset * ny),
                (byte)(224 * t * t * (3 - 2 * t)), (byte)(specular * (normalLight > 0 ? 52 : 33)));
        }
    }

    public bool Update(ReadOnlySpan<int> source)
    {
        if (source.Length != _source.Length) throw new ArgumentException(nameof(source));
        if (_ready && source.SequenceEqual(_source)) return false;
        source.CopyTo(_source);

        int w = _profile.Size.Width, h = _profile.Size.Height;
        int radius = Math.Clamp((int)Math.Round(_profile.Blur - .45), 0, 16);
        if (radius == 0)
            source.CopyTo(_soft);
        else
        {
            // Three sliding box passes approximate a Gaussian at constant work per
            // pixel. Transposition keeps the input rows contiguous in both directions.
            for (int pass = 0; pass < 3; pass++)
            {
                Box(pass == 0 ? _source : _soft, _scratch, w, h, radius);
                Box(_scratch, _soft, h, w, radius);
            }
        }

        bool light = _profile.Light ?? ChooseForeground(_soft, w, h, _ready ? Light : null);
        if (!_ready || Light != light)
        {
            Light = light;
            for (int l = 0; l < 256; l++)
            {
                // Neutral contrast protection only where detail would obscure text.
                double risk = Math.Clamp((light ? 166 - l : l - 86) / 122.0, 0, 1);
                _veil[l] = (int)(256 * ((_profile.Panel ? .26 : .065) +
                    (_profile.Panel ? .38 : .45) * risk * risk * (3 - 2 * risk)));
            }
        }
        _ready = true;
        for (int i = 0; i < Pixels.Length; i++)
        {
            int c = _soft[i];
            Pixels[i] = Tone(c, _veil[Luma(c)]);
        }

        for (int k = 0; k < _rayCount; k++)
        {
            ref readonly var ray = ref _rays[k];
            int x = ray.Index % w, y = ray.Index / w;
            int rgb = 0;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                float split = 1 + (shift - 8) * .0022f;
                float u = Math.Clamp(x - ray.X * split, 0, w - 1);
                float v = Math.Clamp(y - ray.Y * split, 0, h - 1);
                int ix = Math.Min((int)u, w - 2), iy = Math.Min((int)v, h - 2);
                int sx = (int)((u - ix) * 256), sy = (int)((v - iy) * 256);
                int index = iy * w + ix;
                int soft = Sample(_soft, index, w, sx, sy, shift);
                int clear = Sample(_source, index, w, sx, sy, shift);
                rgb |= ((soft * (256 - ray.Sharpness) + clear * ray.Sharpness + 128) >> 8) << shift;
            }
            int luminance = Luma(rgb);
            int color = Tone(rgb, _veil[luminance] * (256 - ray.Sharpness) >> 8);
            // Highlight follows the refracted scene instead of a prepainted white rim.
            int shine = ray.Reflection * (128 + luminance) >> 8;
            Pixels[ray.Index] = shine == 0 ? color : Tone(color, shine, 255);
        }
        return true;
    }

    private static int Sample(int[] data, int index, int stride, int x, int y, int shift)
    {
        int a = ((data[index] >> shift) & 255) * (256 - x) + ((data[index + 1] >> shift) & 255) * x;
        index += stride;
        int b = ((data[index] >> shift) & 255) * (256 - x) + ((data[index + 1] >> shift) & 255) * x;
        return (a * (256 - y) + b * y + 32768) >> 16;
    }

    private static int Luma(int c) =>
        (((c >> 16) & 255) * 54 + ((c >> 8) & 255) * 183 + (c & 255) * 19) >> 8;

    private int Tone(int color, int veil) => Tone(color, veil, Light ? 251 : 11);

    private static int Tone(int color, int veil, int tint)
    {
        int target = tint * veil;
        int mul = 256 - veil;
        return unchecked((int)0xff000000) |
               (((color & 255) * mul + target) >> 8) |
               (((color >> 8 & 255) * mul + target) & 0xff00) |
               ((((color >> 16 & 255) * mul + target) & 0xff00) << 8);
    }

    internal static bool ChooseForeground(ReadOnlySpan<int> pixels, int w, int h, bool? previous)
    {
        int sum = 0;
        for (int y = 1; y < 16; y += 2)
        for (int x = 1; x < 24; x += 2)
            sum += Luma(pixels[y * h / 16 * w + x * w / 24]);
        // A light background needs dark text. Hysteresis avoids flicker on video.
        return sum >= 96 * (previous switch { true => 116, false => 148, null => 132 });
    }

    private static void Box(int[] src, int[] dst, int w, int h, int radius)
    {
        int count = 2 * radius + 1;
        int factor = (65536 + count / 2) / count;
        for (int y = 0; y < h; y++)
        {
            int start = y * w;
            int red = 0, green = 0, blue = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int c = src[start + Math.Clamp(k, 0, w - 1)];
                blue += c & 255;
                green += c >> 8 & 255;
                red += c >> 16 & 255;
            }
            for (int x = 0; x < w; x++)
            {
                dst[x * h + y] = ((blue * factor + 32768) >> 16) |
                    (((green * factor + 32768) >> 16) << 8) | (((red * factor + 32768) >> 16) << 16);
                int before = src[start + Math.Max(0, x - radius)];
                int after = src[start + Math.Min(w - 1, x + radius + 1)];
                blue += (after & 255) - (before & 255);
                green += (after >> 8 & 255) - (before >> 8 & 255);
                red += (after >> 16 & 255) - (before >> 16 & 255);
            }
        }
    }
}
*/
