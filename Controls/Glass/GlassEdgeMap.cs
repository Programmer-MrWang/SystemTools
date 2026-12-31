using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace SystemTools.Controls.Glass;

// Input and output are window-local, in physical pixels. The center of the output
// is always transparent. No glass control needs a copy of the monitor or visual tree.
internal sealed class GlassEdgeMap
{
    public const int MaxPixels = 100_000;
    private const int MaxSamples = 32_768;
    private readonly record struct Sample(int Target, int Source, byte X, byte Y, byte Alpha);
    private readonly Sample[] _samples;
    private readonly int _width;
    private readonly int _height;
    internal int[] Pixels { get; }
    internal int SampleCount { get; }

    public static bool Fits(int width, int height) =>
        width >= 4 && height >= 4 && (long)width * height <= MaxPixels;

    public GlassEdgeMap(int width, int height, double radius, double band, double amount)
    {
        if (!Fits(width, height)) throw new ArgumentOutOfRangeException(nameof(width));
        _width = width;
        _height = height;
        Pixels = new int[width * height];
        double halfW = width / 2d, halfH = height / 2d;
        double halfMin = Math.Min(halfW, halfH);
        radius = Math.Clamp(radius, 0, halfMin);
        // A narrow perimeter keeps the sample table bounded for wide toolbars.
        band = Math.Min(band, Math.Min(halfMin / 2, (double)MaxSamples / (2 * (width + height))));
        amount = Math.Min(amount, halfMin - 1);
        if (band < 1 || amount <= 0)
        {
            _samples = [];
            return;
        }

        // Allow for pixel rounding along a curved perimeter without a temporary List.
        int capacity = Math.Min(MaxSamples, (width + height) * 2 * ((int)Math.Ceiling(band) + 1));
        var samples = new Sample[Math.Min(capacity, width * height)];
        int count = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double dx = x + 0.5 - halfW, dy = y + 0.5 - halfH;
            double ax = Math.Abs(dx) - halfW + radius, ay = Math.Abs(dy) - halfH + radius;
            double ox = Math.Max(0, ax), oy = Math.Max(0, ay);
            double length = Math.Sqrt(ox * ox + oy * oy);
            double depth = radius - length - Math.Min(0, Math.Max(ax, ay));
            if (depth < 0 || depth >= band) continue;
            if (count == samples.Length)
            {
                _samples = [];
                return;
            }

            double nx = length > 0 ? ox / length : ax >= ay ? 1 : 0;
            double ny = length > 0 ? oy / length : ax >= ay ? 0 : 1;
            double t = 1 - depth / band;
            double displacement = amount * (1 - Math.Sqrt(1 - t * t));
            double sx = Math.Clamp(x - displacement * nx * Math.Sign(dx), 0, width - 1);
            double sy = Math.Clamp(y - displacement * ny * Math.Sign(dy), 0, height - 1);
            int ix = Math.Min((int)sx, width - 2), iy = Math.Min((int)sy, height - 2);
            double coverage = Math.Min(1, Math.Min(depth / 1.5, (band - depth) / Math.Min(4, band / 2)));
            samples[count++] = new Sample(y * width + x, iy * width + ix,
                (byte)((sx - ix) * 255), (byte)((sy - iy) * 255), (byte)(245 * coverage));
        }
        _samples = samples;
        SampleCount = count;
    }

    public unsafe bool Update(Bitmap input)
    {
        if (input.Width != _width || input.Height != _height) throw new ArgumentException(nameof(input));
        var data = input.LockBits(new Rectangle(0, 0, _width, _height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride != _width * 4) throw new NotSupportedException("Unexpected capture stride.");
            bool changed = false;
            var source = (byte*)data.Scan0;
            for (int i = 0; i < SampleCount; i++)
            {
                ref readonly var sample = ref _samples[i];
                var row = source + sample.Source * 4;
                int u = sample.X, v = sample.Y, a = sample.Alpha;
                int color = a << 24;
                for (int c = 0; c < 3; c++)
                {
                    int top = row[c] * (256 - u) + row[c + 4] * u;
                    int bottom = row[data.Stride + c] * (256 - u) + row[data.Stride + c + 4] * u;
                    int value = (top * (256 - v) + bottom * v + 32768) >> 16;
                    color |= ((value * a + 127) / 255) << (8 * c);
                }
                if (Pixels[sample.Target] == color) continue;
                Pixels[sample.Target] = color;
                changed = true;
            }
            return changed;
        }
        finally
        {
            input.UnlockBits(data);
        }
    }
}
