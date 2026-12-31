using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using SkiaSharp;
using SystemTools.ConfigHandlers;
using SystemTools.Controls.Glass;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Console.WriteLine($"Avalonia {typeof(Rect).Assembly.GetName().Version}, SkiaSharp {typeof(SKCanvas).Assembly.GetName().Version}");
var config = JsonSerializer.Deserialize<MainConfigData>(
    """{"floatingWindowAppearanceStyle":1,"floatingWindowLiquidGlass":{"blurRadius":45,"backdropRefreshIntervalMs":5},"aiConversationFloatingWindowStyle":1}""")!;
Check(config.FloatingWindowAppearanceStyle == GlassStyle.Lightweight &&
      config.AiConversationFloatingWindowStyle == GlassStyle.Lightweight, "Legacy glass must not enable capture");
Check(config.FloatingWindowLiquidGlass.BackdropRefreshIntervalMs >= 50, "Unbounded refresh rate");
config.FloatingWindowAppearanceStyle = GlassStyle.Edge;
config.AiConversationFloatingWindowStyle = GlassStyle.Edge;
Check(config.FloatingWindowAppearanceStyle == GlassStyle.Edge && config.AiConversationFloatingWindowStyle == 0,
    "Edge sampling must be limited to the toolbar");
Check(new MainConfigData().FloatingWindowAppearanceStyle == GlassStyle.Lightweight, "Unsafe toolbar default");
Console.WriteLine("[PASS] Settings migration and capture defaults");

var assembly = typeof(GlassSurface).Assembly;
Check(assembly.GetManifestResourceNames().Count(name => name.StartsWith("SystemTools.Glass.")) == 5, "Missing material images");
Check(assembly.GetType("LiquidGlassAvaloniaUI.LiquidGlassSurface") == null, "Legacy renderer is still packaged");
using var output = new SKBitmap(740, 250);
using var canvas = new SKCanvas(output);
foreach (GlassMaterial material in Enum.GetValues<GlassMaterial>())
{
    foreach (int radius in new[] { 0, 18, 999 })
    {
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Translate(30, 30);
        canvas.Scale(2);
        using var draw = new GlassMaterialDraw(material, new Rect(0, 0, 320, 72), radius, true);
        draw.Draw(canvas);
        canvas.Restore();
        Check(output.GetPixel(350, 100).Alpha > 30, $"Missing material {material}");
        Check(output.GetPixel(0, 0).Alpha == 0, $"Out-of-bounds material {material}");
    }
}
canvas.Clear(SKColors.Transparent);
using var normal = new GlassMaterialDraw(GlassMaterial.ButtonDark, new Rect(0, 0, 128, 48), 999, false);
normal.Draw(canvas);
byte idle = output.GetPixel(64, 24).Red;
canvas.Clear(SKColors.Transparent);
using var pressed = new GlassMaterialDraw(GlassMaterial.ButtonDark, new Rect(0, 0, 128, 48), 999, false, new Point(64, 24), 1);
pressed.Draw(canvas);
Check(output.GetPixel(64, 24).Red > idle, "Pointer highlight missing");
Console.WriteLine("[PASS] Embedded nine-patches, clipping, colors, pointer highlight");

Check(GlassEdgeMap.Fits(400, 250) && !GlassEdgeMap.Fits(401, 250) &&
      !GlassEdgeMap.Fits(int.MaxValue, int.MaxValue) && !GlassEdgeMap.Fits(0, 120), "Invalid size budget");
foreach ((int w, int h) in new[] { (640, 144), (320, 72), (4, 4), (215, 95), (99, 501) })
{
    using var input = new Bitmap(w, h);
    using var g = Graphics.FromImage(input);
    g.Clear(System.Drawing.Color.Orange);
    g.Flush();
    var map = new GlassEdgeMap(w, h, 60, 16, 33);
    Check(map.SampleCount > 0 && map.SampleCount <= 32768, "Table budget exceeded");
    Check(map.Update(input), "No first frame");
    Check(!map.Update(input), "Static background should skip publishing");
    Check(map.Pixels[h / 2 * w + w / 2] == 0, "Center must be transparent");
    Check(map.Pixels.Any(c => (uint)c >> 24 > 0), "Empty edge");
    g.Clear(System.Drawing.Color.Blue);
    g.Flush();
    Check(map.Update(input), "Updated background missed");
    foreach (int c in map.Pixels)
        Check((c & 255) == (int)((uint)c >> 24) && (c & 0x00ffff00) == 0, "Expected premultiplied BGRA");
}
Console.WriteLine("[PASS] Edge mapping, physical pixel budget, unchanged frames and transparent center");

AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
var panel = new GlassSurface { Width = 320, Height = 72 };
panel.SetMaterial(GlassMaterial.FrameLight, 30, true);
var decorator = new GlassButton
{
    Width = 120,
    Height = 48,
    Child = new Avalonia.Controls.Border { Width = 102, Height = 38 }
};
decorator.SetMaterial(GlassMaterial.ButtonDark, 999);
panel.Child = decorator;
panel.Measure(new Size(320, 72));
panel.Arrange(new Rect(0, 0, 320, 72));
using (var target = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(640, 144), new Vector(192, 192)))
{
    target.Render(panel);
    using var stream = new System.IO.MemoryStream();
    target.Save(stream);
    stream.Position = 0;
    using var rendered = SKBitmap.Decode(stream);
    Check(rendered.GetPixel(320, 72).Alpha > 100, "Avalonia did not compose the glass button");
    Check(rendered.GetPixel(0, 0).Alpha < 40, "Unexpected opaque corner");
}
Console.WriteLine("[PASS] Avalonia control rendering at 200% DPI");
