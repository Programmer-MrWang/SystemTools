using ClassIsland.Platforms.Abstraction;
using ClassIsland.Shared;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SystemTools.ConfigHandlers;
using SystemTools.Shared;

namespace SystemTools.Services;

public static class VersionCheckService
{
    private const string VersionFileName = "version.json";

    public static void CheckAndNotify()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(GlobalConstants.PluginConfigFolder)) return;
            var current = GlobalConstants.Information.PluginVersion;
            var change = UpdateVersion(GlobalConstants.PluginConfigFolder, GlobalConstants.Information.PluginFolder, current);
            if (change != VersionChange.None)
                _ = ShowUpdateNotificationAsync(current, change == VersionChange.FirstInstall);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 无法更新版本记录：{ex.GetType().Name}");
        }
    }

    internal enum VersionChange { None, FirstInstall, Updated }

    internal static VersionChange UpdateVersion(string config, string plugin, string current)
    {
        var path = Path.Combine(config, VersionFileName);
        var legacy = Path.Combine(plugin, VersionFileName);
        var source = File.Exists(path) ? path : legacy;
        string? previous = null;
        if (File.Exists(source))
        {
            try { previous = AtomicConfigFile.ReadJsonWithRetry<VersionInfo>(source).Version; }
            catch (JsonException) { /* Replace invalid metadata, never a valid user configuration. */ }
        }
        if (previous == current && source == path) return VersionChange.None;

        AtomicConfigFile.WriteJsonAtomically(path, new VersionInfo { Version = current, LastCheckDate = DateTime.Now }, true);
        if (previous == current) return VersionChange.None;
        return string.IsNullOrWhiteSpace(previous) ? VersionChange.FirstInstall : VersionChange.Updated;
    }

    private static async Task ShowUpdateNotificationAsync(string version, bool isFirstInstall)
    {
        var title = "SystemTools";
        var message = isFirstInstall
            ? $"插件 SystemTools 已安装，版本 {version}，点击查看使用方法和帮助。"
            : $"插件 SystemTools 已更新至版本 {version}，点击查看更新日志。";

        try
        {
            var stopping = IAppHost.TryGetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()
                ?.ApplicationStopping ?? default;
            await Task.Delay(TimeSpan.FromSeconds(3), stopping);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                PlatformServices.DesktopToastService.ShowToastAsync(title, message, NavigateToChangelog));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 无法显示版本通知：{ex.GetType().Name}");
        }
    }

    private static void NavigateToChangelog()
    {
        try
        {
            GlobalConstants.ShowChangelogOnOpen = true;

            var uri = new Uri("classisland://app/settings/systemtools.settings.about");
            IAppHost.TryGetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>()
                ?.NavigateWrapped(uri);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 导航失败: {ex.Message}");
        }
    }

    private class VersionInfo
    {
        public string Version { get; set; } = string.Empty;
        public DateTime LastCheckDate { get; set; }
    }
}