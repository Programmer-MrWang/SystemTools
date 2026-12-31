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
