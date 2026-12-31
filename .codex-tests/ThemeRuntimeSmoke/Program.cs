using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Controls;
using ClassIsland.Core.Models.Ruleset;
using ClassIsland.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SkiaSharp;
using System.Runtime.Loader;
using SystemTools.Themes.CardTypeComponent;
using SystemTools.Themes.ClassWidgets;
using SystemTools.Themes.NotchStyle;

var appDirectory = @"E:\ClassIsland-2.1.0.1\ClassIsland.Desktop\bin\Debug\net8.0-windows10.0.19041.0";
var systemToolsDebugDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bin", "Debug", "net8.0-windows10.0.19041.0"));
var loaderPath = args.Length >= 2 && args[0] == "--loader"
    ? args[1]
    : Path.Combine(appDirectory, "Avalonia.Markup.Xaml.Loader.dll");

AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var candidate = Path.Combine(appDirectory, $"{name.Name}.dll");
    return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
};

_ = typeof(MultiBinding).Assembly.FullName;
var loadedXamlLoader = AssemblyLoadContext.Default.LoadFromAssemblyPath(loaderPath);
Console.WriteLine($"[INFO] Using Xaml Loader: {loadedXamlLoader.FullName} ({loaderPath})");
AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(appDirectory, "ClassIsland.dll"));

AppBuilder.Configure<SmokeApp>()
    .UsePlatformDetect()
    .SetupWithoutStarting();

var services = new ServiceCollection();
services.AddSingleton<IRulesetService, StubRulesetService>();
IAppHost.Host = new StubHost(services.BuildServiceProvider());

foreach (var themeUri in new[]
         {
             "avares://SystemTools/Themes/CardTypeComponent/Styles.axaml",
             "avares://SystemTools/Themes/ClassWidgets/Styles.axaml",
             "avares://SystemTools/Themes/NotchStyle/Styles.axaml"
         })
{
    var loaded = (Styles)AvaloniaXamlLoader.Load(new Uri(themeUri));
    if (loaded.Count == 0)
    {
        throw new InvalidOperationException($"Theme loaded with 0 styles: {themeUri}");
    }
    Console.WriteLine($"[PASS] Loaded theme resource (default ALC): {themeUri} ({loaded.GetType().Name}, count={loaded.Count})");
}

// 模拟 ClassIsland PluginLoadContext：在独立子 ALC 中加载 SystemTools 并实例化三个主题样式类。
var isolatedPluginContext = new IsolatedPluginLoadContext(systemToolsDebugDir);
var isolatedSystemTools = isolatedPluginContext.LoadFromAssemblyPath(Path.Combine(systemToolsDebugDir, "SystemTools.dll"));
foreach (var styleTypeName in new[]
         {
             "SystemTools.Themes.CardTypeComponent.CardTypeComponentStyles",
             "SystemTools.Themes.ClassWidgets.ClassWidgetsStyles",
             "SystemTools.Themes.NotchStyle.NotchStyleStyles"
         })
{
    var styleType = isolatedSystemTools.GetType(styleTypeName)
        ?? throw new TypeLoadException($"Missing theme style type: {styleTypeName}");
    var styleInstance = (Styles)(Activator.CreateInstance(styleType)
        ?? throw new InvalidOperationException($"Failed to instantiate {styleTypeName}"));
    if (styleInstance.Count == 0)
    {
        throw new InvalidOperationException($"Isolated theme loaded with 0 styles: {styleTypeName}");
    }
    Console.WriteLine($"[PASS] Loaded theme style (isolated PluginLoadContext): {styleTypeName} (count={styleInstance.Count})");
}

var presenter = new ComponentPresenter
{
    IsRootComponent = true,
    IsOnMainWindow = true
};
var card = new ClassWidgetsCard();
var contentHost = new Border { Child = card };
presenter.Content = contentHost;
var root = new Window { Content = presenter, Width = 1000, Height = 200 };
root.Show();
root.Measure(new Size(1000, 200));
root.Arrange(new Rect(root.DesiredSize));

Console.WriteLine($"Cold-start content initially null: {card.HostedContent == null}");
var hosted = new TextBlock { Text = "hosted-test-content" };
presenter.PresentingContent = hosted;
Console.WriteLine($"Delayed hosted content observed: {ReferenceEquals(card.HostedContent, hosted)}");
Console.WriteLine($"Hosted content type: {card.HostedContent?.GetType().FullName ?? "<null>"}");

VerifyLiquidGlassShaders();

static void VerifyLiquidGlassShaders()
{
    static SKRuntimeEffect LoadEffect(string name)
    {
        var uri = new Uri($"avares://SystemTools/ThirdParty/LiquidGlassAvaloniaUI/Assets/Shaders/{name}");
        using var stream = AssetLoader.Open(uri);
        using var reader = new StreamReader(stream);
        var code = reader.ReadToEnd();
        var effect = SKRuntimeEffect.Create(code, out var errorText);
        if (effect == null)
        {
            throw new InvalidOperationException($"Failed to compile SkSL shader {name}: {errorText}");
        }
        Console.WriteLine($"[PASS] Compiled SkSL shader: {name}");
        return effect;
    }

    using var effFilter = LoadEffect("LiquidGlassBackdropFilter.sksl");
    using var effTransform = LoadEffect("LiquidGlassBackdropTransform.sksl");
    using var effLens = LoadEffect("LiquidGlassShader.sksl");
    using var effMask = LoadEffect("LiquidGlassProgressiveMask.sksl");
    using var effGamma = LoadEffect("LiquidGlassGamma.sksl");
    using var effHighlight = LoadEffect("LiquidGlassHighlight.sksl");
    using var effInteractive = LoadEffect("LiquidGlassInteractiveHighlight.sksl");

    var info = new SKImageInfo(200, 100, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var bgSurface = SKSurface.Create(info) ?? throw new InvalidOperationException("Failed to create bg SKSurface");
    using (var bgPaint = new SKPaint())
    {
        bgPaint.Shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(200, 100),
            [new SKColor(40, 120, 220, 255), new SKColor(60, 200, 120, 255)],
            SKShaderTileMode.Clamp);
        bgSurface.Canvas.DrawRect(SKRect.Create(0, 0, 200, 100), bgPaint);
    }
    using var bgImage = bgSurface.Snapshot();
    using var backdropShader = SKShader.CreateImage(bgImage, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);

    // 注意：SkiaSharp 2.88.9（Skia m88）在纯 CPU 光栅表面上执行 SKRuntimeEffect 会触发原生 SkVM 中止，
    // 但在 GPU 表面（ANGLE/OpenGL）正常编译执行；此处验证 7 个 SkSL 着色器均能成功编译并完整绑定 uniforms/children 生成非空 SKShader。

    // 1. BackdropFilter
    var uFilter = new SKRuntimeEffectUniforms(effFilter)
    {
        ["blurRadius"] = 8.0f,
        ["vibrancy"] = 1.2f,
        ["brightness"] = 0.05f,
        ["contrast"] = 1.05f,
        ["exposureEv"] = 0.1f,
        ["opacity"] = 0.95f
    };
    var cFilter = new SKRuntimeEffectChildren(effFilter) { ["content"] = backdropShader };
    using var sFilter = effFilter.ToShader(false, uFilter, cFilter) ?? throw new InvalidOperationException("BackdropFilter ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: BackdropFilter");

    // 2. BackdropTransform
    var uTransform = new SKRuntimeEffectUniforms(effTransform)
    {
        ["size"] = new[] { 200f, 100f },
        ["zoom"] = 1.05f,
        ["offset"] = new[] { 2f, -1f }
    };
    var cTransform = new SKRuntimeEffectChildren(effTransform) { ["content"] = sFilter };
    using var sTransform = effTransform.ToShader(false, uTransform, cTransform) ?? throw new InvalidOperationException("BackdropTransform ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: BackdropTransform");

    // 3. Lens (chained on BackdropTransform -> BackdropFilter -> backdrop)
    var uLens = new SKRuntimeEffectUniforms(effLens)
    {
        ["size"] = new[] { 200f, 100f },
        ["cornerRadii"] = new[] { 16f, 16f, 16f, 16f },
        ["refractionHeight"] = 20f,
        ["refractionAmount"] = -18f,
        ["depthEffect"] = 1f,
        ["chromaticAberration"] = 1f
    };
    var cLens = new SKRuntimeEffectChildren(effLens) { ["content"] = sTransform };
    using var sLens = effLens.ToShader(false, uLens, cLens) ?? throw new InvalidOperationException("Lens ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: LensShader (chained)");

    // 4. ProgressiveMask
    var uMask = new SKRuntimeEffectUniforms(effMask)
    {
        ["size"] = new[] { 200f, 100f },
        ["start"] = 0.1f,
        ["end"] = 0.9f,
        ["tint"] = new[] { 1f, 1f, 1f, 0.2f },
        ["tintIntensity"] = 0.2f
    };
    var cMask = new SKRuntimeEffectChildren(effMask) { ["content"] = sLens };
    using var sMask = effMask.ToShader(false, uMask, cMask) ?? throw new InvalidOperationException("ProgressiveMask ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: ProgressiveMask (chained)");

    // 5. Gamma
    var uGamma = new SKRuntimeEffectUniforms(effGamma) { ["power"] = 1.1f };
    var cGamma = new SKRuntimeEffectChildren(effGamma) { ["content"] = sMask };
    using var sGamma = effGamma.ToShader(false, uGamma, cGamma) ?? throw new InvalidOperationException("Gamma ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: Gamma (chained)");

    // 6. Highlight
    var uHighlight = new SKRuntimeEffectUniforms(effHighlight)
    {
        ["size"] = new[] { 200f, 100f },
        ["cornerRadii"] = new[] { 16f, 16f, 16f, 16f },
        ["color"] = new[] { 1f, 1f, 1f, 0.5f },
        ["angle"] = 0.785f,
        ["falloff"] = 2.0f
    };
    var cHighlight = new SKRuntimeEffectChildren(effHighlight);
    using var sHighlight = effHighlight.ToShader(false, uHighlight, cHighlight) ?? throw new InvalidOperationException("Highlight ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: Highlight");

    // 7. InteractiveHighlight
    var uInteractive = new SKRuntimeEffectUniforms(effInteractive)
    {
        ["size"] = new[] { 200f, 100f },
        ["color"] = new[] { 1f, 1f, 1f, 0.15f },
        ["radius"] = 150f,
        ["position"] = new[] { 100f, 50f }
    };
    var cInteractive = new SKRuntimeEffectChildren(effInteractive);
    using var sInteractive = effInteractive.ToShader(false, uInteractive, cInteractive) ?? throw new InvalidOperationException("InteractiveHighlight ToShader returned null");
    Console.WriteLine("[PASS] Built SKShader: InteractiveHighlight");
}

internal sealed class SmokeApp : Application;

internal sealed class StubHost(IServiceProvider services) : IHost
{
    public IServiceProvider Services { get; } = services;
    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void Dispose() { }
}

internal sealed class StubRulesetService : IRulesetService
{
    public event EventHandler? ForegroundWindowChanged;
    public event EventHandler? StatusUpdated;
    public bool IsRulesetSatisfied(Ruleset ruleset) => false;
    public void RegisterRuleHandler(string id, RuleRegistryInfo.HandleDelegate handler) { }
    public void NotifyStatusChanged() => StatusUpdated?.Invoke(this, EventArgs.Empty);
}

internal sealed class IsolatedPluginLoadContext(string pluginDir)
    : AssemblyLoadContext("Smoke.PluginLoadContext[SystemTools]", isCollectible: false)
{
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var candidate = Path.Combine(pluginDir, $"{assemblyName.Name}.dll");
        return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
    }
}
