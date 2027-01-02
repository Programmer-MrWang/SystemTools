using Avalonia.Data;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Styling;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;

namespace SystemTools.Themes;

/// <summary>
/// 版本无关的运行时 XAML 主题加载器。
/// ClassIsland 2.1.0.1 在 Release/Debug 中携带低于 11.3.17.0 的 Avalonia.Markup.Xaml.Loader（如 11.2.0.0 / 11.0.0.0），
/// 避免插件在编译期绑定到更高的 11.3.17.0 程序集版本而导致运行时 FileNotFoundException；
/// 同时在加载期间桥接默认 AssemblyLoadContext，解决旧版 XamlX SreTypeSystem 无法通过 Type.GetType
/// 解析位于隔离 PluginLoadContext 中的插件程序集类型（如 NotchMaterialControl）的问题。
/// </summary>
internal static class RuntimeThemeXamlLoader
{
    private const string LoaderAssemblyName = "Avalonia.Markup.Xaml.Loader";
    private const string LoaderTypeName = "Avalonia.Markup.Xaml.AvaloniaRuntimeXamlLoader";

    private static readonly object LoadSyncRoot = new();
    private static readonly Lazy<MethodInfo> LoadMethod = new(ResolveLoadMethod);

    public static Styles LoadStyles(Uri themeResourceUri, Assembly localAssembly, string themeDescription)
    {
        using var stream = AssetLoader.Open(themeResourceUri);
        using var reader = new StreamReader(stream);
        var xaml = reader.ReadToEnd();

        var pluginAssembly = typeof(RuntimeThemeXamlLoader).Assembly;
        var pluginAssemblyName = pluginAssembly.GetName().Name;
        var localAssemblyName = localAssembly.GetName().Name;

        // 确保 Avalonia.Markup 已加载到当前域，避免在精简宿主或冷启动路径下 SreTypeSystem 找不到 MultiBinding。
        EnsureAssemblyLoaded(typeof(MultiBinding).Assembly);

        object? loaded;
        lock (LoadSyncRoot)
        {
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver = (_, requestedName) =>
            {
                if (string.Equals(requestedName.Name, pluginAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return pluginAssembly;
                }

                if (string.Equals(requestedName.Name, localAssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return localAssembly;
                }

                return null;
            };

            AssemblyLoadContext.Default.Resolving += resolver;
            try
            {
                loaded = LoadMethod.Value.Invoke(null, [xaml, localAssembly, null, themeResourceUri, false]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            finally
            {
                AssemblyLoadContext.Default.Resolving -= resolver;
            }
        }

        if (loaded is not Styles styles)
        {
            throw new InvalidOperationException($"The embedded {themeDescription} theme is not a Styles resource.");
        }

        // Resolve the compiled host resource through Avalonia itself. XamlX's
        // runtime compiler cannot always locate the host's generated resource
        // type from the plugin's load context, even though its URI is valid.
        styles.Insert(0, new StyleInclude(themeResourceUri)
        {
            Source = new Uri("avares://ClassIsland/Controls/MainWindowLine.axaml")
        });
        return styles;
    }

    private static void EnsureAssemblyLoaded(Assembly assembly)
    {
        _ = assembly.FullName;
    }

    private static MethodInfo ResolveLoadMethod()
    {
        var loaderAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly =>
                string.Equals(assembly.GetName().Name, LoaderAssemblyName, StringComparison.Ordinal))
            ?? AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(LoaderAssemblyName));

        var loaderType = loaderAssembly.GetType(LoaderTypeName)
            ?? throw new TypeLoadException($"Type '{LoaderTypeName}' was not found in '{loaderAssembly.FullName}'.");

        return loaderType.GetMethod(
                "Load",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: [typeof(string), typeof(Assembly), typeof(object), typeof(Uri), typeof(bool)],
                modifiers: null)
            ?? throw new MissingMethodException(LoaderTypeName, "Load(string, Assembly, object, Uri, bool)");
    }
}
