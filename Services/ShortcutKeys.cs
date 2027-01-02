using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace SystemTools.Services;

internal static class ShortcutKeys
{
    internal static Task PressAsync(byte[] keys, CancellationToken token) =>
        PressAsync(keys, token, (key, down) => PInvoke.keybd_event(
            key, 0, down ? 0 : KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP, UIntPtr.Zero));

    internal static async Task PressAsync(byte[] keys, CancellationToken token, Action<byte, bool> send)
    {
        var held = 0;
        try
        {
            while (held < keys.Length)
            {
                token.ThrowIfCancellationRequested();
                send(keys[held], true);
                held++;
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
        finally
        {
            Exception? failure = null;
            while (held > 0)
            {
                try { send(keys[--held], false); }
                catch (Exception ex) { failure ??= ex; }
            }
            if (failure != null) throw new InvalidOperationException("未能释放模拟按键。", failure);
        }
    }
}
