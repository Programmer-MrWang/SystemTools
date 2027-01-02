using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SystemTools.Settings;
using SystemTools.Services;
using System.Threading;
using Windows.Win32;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.TypeContent", "键入内容", "\uE4BE", false)]
public class TypeContentAction(ILogger<TypeContentAction> logger) : ActionBase<TypeContentSettings>
{
    private readonly ILogger<TypeContentAction> _logger = logger;

    protected override async Task OnInvoke()
    {
        _logger.LogDebug("OnInvoke 开始");

        if (string.IsNullOrWhiteSpace(Settings.Content))
        {
            _logger.LogWarning("内容为空或空白");
            return;
        }

        var token = InterruptCancellationToken;
        var content = Settings.Content;
        uint sequence = 0;
        await RetryClipboardAsync(async () =>
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                var data = new System.Windows.Forms.DataObject();
                data.SetText(content, System.Windows.Forms.TextDataFormat.UnicodeText);
                System.Windows.Forms.Clipboard.SetDataObject(data, true, 0, 0);
                sequence = PInvoke.GetClipboardSequenceNumber();
                if (sequence == 0 || System.Windows.Forms.Clipboard.GetText() != content ||
                    PInvoke.GetClipboardSequenceNumber() != sequence)
                    throw new ExternalException("剪贴板内容校验失败。");
            }, Avalonia.Threading.DispatcherPriority.Normal, token);
        }, token);
        await Task.Delay(100, token);
        await ShortcutKeys.PressAsync([0x11, 0x56], token, (key, down) =>
        {
            if (down && PInvoke.GetClipboardSequenceNumber() != sequence)
                throw new InvalidOperationException("剪贴板已被其他程序修改，已取消粘贴。");
            PInvoke.keybd_event(key, 0, down ? 0 : Windows.Win32.UI.Input.KeyboardAndMouse.KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP,
                UIntPtr.Zero);
        });
        if (Settings?.NotifyOnExecute == true)
            SystemToolsNotificationProvider.TryShowTwoIconsMaskNotification("已自动键入内容");


        await base.OnInvoke();
        _logger.LogDebug("OnInvoke 完成");
    }

    internal static async Task RetryClipboardAsync(Func<Task> write, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await write();
                return;
            }
            catch (ExternalException) when (attempt < 5)
            {
                await Task.Delay(30 * (attempt + 1), token);
            }
        }
    }
}
