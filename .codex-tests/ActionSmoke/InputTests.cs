using System.Runtime.InteropServices;
using ClassIsland.Core.Abstractions.Automation;
using SystemTools.Actions;
using SystemTools.Services;
using SystemTools.Settings;

namespace ActionSmoke;

internal static partial class Program
{
    private static async Task InputTest(string root)
    {
        foreach (var type in new[] { typeof(AltF4Action), typeof(AltTabAction), typeof(CtrlZAction),
            typeof(EnterKeyAction), typeof(EscAction), typeof(F11Action) })
            Check(type.BaseType == typeof(ActionBase<ShortcutKeyNotificationSettings>), "Missing notification option.");
        var events = new List<(byte Key, bool Down)>();
        using var stop = new CancellationTokenSource();
        await Throws<OperationCanceledException>(() => ShortcutKeys.PressAsync([1, 2], stop.Token,
            (key, down) =>
            {
                events.Add((key, down));
                if (key == 2 && down) stop.Cancel();
            }));
        Check(events.SequenceEqual(new (byte, bool)[] { (1,true), (2,true), (2,false), (1,false) }),
            "Shortcut left modifiers held.");

        var attempts = 0;
        await TypeContentAction.RetryClipboardAsync(() =>
            ++attempts == 3 ? Task.CompletedTask : throw new ExternalException("busy"), default);
        Check(attempts == 3, "Clipboard did not retry.");
        var pasted = false;
        await Throws<ExternalException>(async () =>
        {
            await TypeContentAction.RetryClipboardAsync(() => throw new ExternalException("busy"), default);
            pasted = true;
        });
        Check(!pasted, "A failed clipboard write continued to paste.");
    }

    private static async Task AudioTest(string root)
    {
        Check(SetVolumeAction.ToScalar(-1) == 0 && SetVolumeAction.ToScalar(187) == 1 &&
            SetVolumeAction.ToScalar(50) == 0.5f, "Invalid volume bounds.");
        await Throws<ArgumentOutOfRangeException>(() => { SetVolumeAction.ToScalar(float.NaN); return Task.CompletedTask; });
        var literal = Path.Combine(root, "铃声 100% # %20 中文.wav");
        File.WriteAllText(literal, "fixture");
        var uri = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri + Uri.EscapeDataString(Path.GetFileName(literal));
        Check(BackgroundPlayAudioAction.NormalizeAudioPath(literal) == literal, "Literal path was decoded.");
        Check(BackgroundPlayAudioAction.NormalizeAudioPath(uri) == literal && File.Exists(
            BackgroundPlayAudioAction.NormalizeAudioPath(uri)), "The file URI was decoded more than once.");
    }
}
