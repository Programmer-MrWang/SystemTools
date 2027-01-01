/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using SystemTools.ConfigHandlers;
using SystemTools.Controls.Glass;
using SystemTools.Services;
using Drawing = System.Drawing;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Console.WriteLine($"Avalonia {typeof(Rect).Assembly.GetName().Version}, SkiaSharp {typeof(SKCanvas).Assembly.GetName().Version}");
var config = JsonSerializer.Deserialize<MainConfigData>(
    """{"floatingWindowAppearanceStyle":2,"floatingWindowLiquidGlass":{"blurRadius":45,"backdropRefreshIntervalMs":5},"aiConversationFloatingWindowStyle":1}""")!;
Check(config.FloatingWindowAppearanceStyle == GlassStyle.Optical &&
      config.AiConversationFloatingWindowStyle == GlassStyle.Optical, "Old glass settings must migrate");
Check(config.FloatingWindowLiquidGlass.BlurRadius == 24 &&
      config.FloatingWindowLiquidGlass.BackdropRefreshIntervalMs >= 24, "Unbounded settings");
config.AiConversationFloatingWindowStyle = 2;
config.FloatingWindowAppearanceStyle = -1;
Check(config.FloatingWindowAppearanceStyle == GlassStyle.Classic &&
      config.AiConversationFloatingWindowStyle == GlassStyle.Classic, "Invalid style");
Check(!typeof(GlassSurface).Assembly.GetManifestResourceNames().Any(n => n.StartsWith("SystemTools.Glass.")),
    "Nine-patch assets still present");
Console.WriteLine("[PASS] Settings migration and no baked material");

var profile = GlassProfile.Create(new PixelSize(640, 144), 2, 32, 16, 30, 3.5, false, null);
var panel = GlassProfile.Create(new PixelSize(1640, 1360), 2, 28, 16, 30, 10, true, null);
foreach (var physical in new[] { new PixelSize(3840, 2160), new PixelSize(160, 158), new PixelSize(414, 405),
                                new PixelSize(820, 680), new PixelSize(4096, 100), new PixelSize(8, 8) })
{
    var p = GlassProfile.Create(physical, 1.5, 28, 16, 30, 10, true, null);
    Check(p.Size.Width * p.Size.Height <= GlassProfile.PixelBudget, "Oversized optical frame");
    var reduced = GlassProfile.Create(physical, 1.5, 28, 16, 30, 10, true, null, reduced: true);
    Check(reduced.Size.Width <= p.Size.Width && reduced.Size.Height <= p.Size.Height, "Slow-frame budget");
    var probe = new GlassOptics(p);
    var source = new int[p.Size.Width * p.Size.Height];
    Check(probe.Update(source) && !probe.Light && !probe.Update(source), "Idle frame not suppressed");
    Array.Fill(source, 0xffffff);
    Check(probe.Update(source) && probe.Light, "Light foreground adaptation");
    Array.Fill(source, 0x808080);
    Check(probe.Update(source) && probe.Light, "Foreground hysteresis lost");
}
Console.WriteLine("[PASS] 4K sampling budget, static frame suppression and foreground adaptation");

using var pattern = new Drawing.Bitmap(680, 184);
using var g = Drawing.Graphics.FromImage(pattern);
using var input = new GlassDesktopSource(profile.Size);
int[] stripes;
IntPtr dc = g.GetHdc();
try
{
    // The temporary GDI+ HDC is a separate buffer. Paint directly into that DC.
    using (var target = Drawing.Graphics.FromHdc(dc))
    {
        target.Clear(Drawing.Color.Magenta);
        for (int x = 0; x < 640; x += 20)
            target.FillRectangle(x % 40 == 0 ? Drawing.Brushes.Orange : Drawing.Brushes.DodgerBlue, x + 20, 20, 20, 144);
    }
    stripes = input.CopyFrom(dc, new PixelRect(20, 20, 640, 144)).ToArray();
}
finally { g.ReleaseHdc(dc); }
Check((stripes[2] & 0xffffff) == 0xffa500 && (stripes[20] & 0xffffff) == 0x1e90ff,
    $"Wrong source offset, scaling or channel order: {stripes[2]:X8}, {stripes[20]:X8}");
var optical = new GlassOptics(profile);
var flat = new GlassOptics(profile with { Distance = 0 });
var sharp = new GlassOptics(profile with { Blur = 0, Distance = 0 });
optical.Update(stripes);
flat.Update(stripes);
sharp.Update(stripes);
int mid = profile.Size.Height / 2 * profile.Size.Width;
Check(optical.RayCount > 0 && flat.RayCount == 0, "Missing refraction table");
Check(!optical.Pixels.AsSpan(mid, 20).SequenceEqual(flat.Pixels.AsSpan(mid, 20)), "Lens failed to bend stripes");
Check(optical.Pixels.AsSpan(mid + 72, 180).SequenceEqual(flat.Pixels.AsSpan(mid + 72, 180)), "Flat center distorted");
Check(!sharp.Pixels.AsSpan(mid + 72, 180).SequenceEqual(flat.Pixels.AsSpan(mid + 72, 180)), "Blur ineffective");
Check(optical.Pixels.All(p => (p >>> 24) == 255), "Unfiltered desktop text can bleed through");
Console.WriteLine("[PASS] GDI memory DC, refraction versus blur, flat interior, opaque composited frame");

AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
using var bitmap = new WriteableBitmap(profile.Size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
GlassCapture.CopyFrame(bitmap, optical.Pixels);
var surface = new GlassSurface { Width = 320, Height = 72 };
surface.SetMaterial(optical.Light, 32);
surface.SetBackdrop(bitmap);
var grid = new Grid { Width = 320, Height = 72, Children = { surface } };
grid.Measure(new Size(320, 72));
grid.Arrange(new Rect(0, 0, 320, 72));

SKBitmap Render()
{
    using var target = new RenderTargetBitmap(new PixelSize(640, 144), new Vector(192, 192));
    target.Render(grid);
    using var stream = new MemoryStream();
    target.Save(stream);
    stream.Position = 0;
    return SKBitmap.Decode(stream);
}

using var actual = Render();
Check(actual.GetPixel(320, 72).Alpha == 255 && actual.GetPixel(0, 0).Alpha == 0, "Invalid clip at 200% DPI");
var button = new GlassButton
{
    Width = 120, Height = 48, Source = surface, ShadowEnabled = false, HighlightEnabled = false
};
grid.Children.Add(button);
grid.Measure(new Size(320, 72));
grid.Arrange(new Rect(0, 0, 320, 72));
using var idle = Render();
Check(idle.GetPixel(264, 72) == actual.GetPixel(264, 72), "Idle button should not repaint the lens");
var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
var progress = typeof(GlassButton).GetField("_progress", flags)!;
typeof(GlassButton).GetField("_position", flags)!.SetValue(button, new Point(60, 24));
progress.SetValue(button, 1d);
using var pressed = Render();
Check(Enumerable.Range(220, 200).Any(x =>
    Math.Abs(pressed.GetPixel(x, 72).Blue - idle.GetPixel(x, 72).Blue) > 50), "Press lens did not magnify stripes");
progress.SetValue(button, 0d);
using var released = Render();
Check(released.GetPixel(264, 72) == idle.GetPixel(264, 72), "Button did not return to clear state");
Console.WriteLine("[PASS] Shared press lens and clear release");

surface.SetBackdrop(null);
using var fallback = Render();
Check(fallback.GetPixel(320, 72).Alpha > 180 && fallback.GetPixel(320, 72).Blue == fallback.GetPixel(280, 72).Blue,
    "Stale pixels after capture loss");
Console.WriteLine("[PASS] Avalonia 200% DPI, rounded contour and neutral capture fallback");

foreach (var settings in new[] { profile, panel })
{
    int[] pixels = new int[settings.Size.Width * settings.Size.Height];
    var random = new Random(15);
    for (int i = 0; i < pixels.Length; i++) pixels[i] = random.Next(0xffffff);
    var frame = new GlassOptics(settings);
    var ms = new double[41];
    for (int i = -10; i < ms.Length; i++)
    {
        pixels[0]++;
        long start = Stopwatch.GetTimestamp();
        frame.Update(pixels);
        if (i >= 0) ms[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    Array.Sort(ms);
    Console.WriteLine($"[CPU only] {settings.Size} median {ms[20]:F2} ms, p95 {ms[38]:F2} ms");
}
*/
