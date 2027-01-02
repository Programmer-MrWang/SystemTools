using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Services;
using SystemTools.Settings;
using ClassIsland.Shared;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.BlackScreenHtml", "黑屏html", "\uE643", false)]
public class BlackScreenHtmlAction(ILogger<BlackScreenHtmlAction> logger) : ActionBase<ShortcutKeyNotificationSettings>
{
    private readonly ILogger<BlackScreenHtmlAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("BlackScreenHtmlAction OnInvoke 开始");

        try
        {
            string? pluginDir = Path.GetDirectoryName(GetType().Assembly.Location);
            if (string.IsNullOrEmpty(pluginDir))
            {
                _logger.LogError("无法获取程序集位置");
                throw new FileNotFoundException($"无法获取程序集位置");
            }

            var htmlPath = Path.Combine(pluginDir, "black.html");
            if (!File.Exists(htmlPath))
            {
                _logger.LogError("找不到 black.html 文件: {HtmlPath}", htmlPath);
                throw new FileNotFoundException($"找不到 black.html 文件: {htmlPath}");
            }

            _logger.LogInformation("正在打开 black.html: {HtmlPath}", htmlPath);

            using var browser = Process.Start(new ProcessStartInfo(htmlPath)
            {
                UseShellExecute = true,
                WorkingDirectory = pluginDir
            });
            await Task.Delay(1000, InterruptCancellationToken);
            await ShortcutKeys.PressAsync([0x7A], InterruptCancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "执行黑屏html失败");
            throw;
        }
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已执行黑屏操作");


        await base.OnInvoke();
        _logger.LogDebug("BlackScreenHtmlAction OnInvoke 完成");
    }
}
