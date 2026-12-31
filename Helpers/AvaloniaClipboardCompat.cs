using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace SystemTools.Helpers;

/// <summary>
/// Avalonia 11.3.17 剪贴板兼容封装，用于替代 Avalonia 12 中的 TryGetTextAsync / TryGetBitmapAsync。
/// </summary>
public static class AvaloniaClipboardCompat
{
    public static async Task<string?> TryGetTextAsync(IClipboard? clipboard)
    {
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            return await clipboard.GetTextAsync();
        }
        catch
        {
            return null;
        }
    }

    public static async Task<Bitmap?> TryGetBitmapAsync(IClipboard? clipboard)
    {
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            var formats = await clipboard.GetFormatsAsync();
            foreach (var format in new[] { "PNG", "image/png", "Bitmap" })
            {
                if (!ContainsFormat(formats, format))
                {
                    continue;
                }

                var data = await clipboard.GetDataAsync(format);
                var bitmap = TryCreateBitmap(data);
                if (bitmap is not null)
                {
                    return bitmap;
                }
            }
        }
        catch
        {
            // 继续尝试 Windows WinForms 剪贴板回退。
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return await Dispatcher.UIThread.InvokeAsync(TryGetBitmapFromWinFormsClipboard);
    }

    private static bool ContainsFormat(string[] formats, string target)
    {
        foreach (var format in formats)
        {
            if (string.Equals(format, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Bitmap? TryCreateBitmap(object? data)
    {
        switch (data)
        {
            case byte[] bytes when bytes.Length > 0:
                using (var ms = new MemoryStream(bytes, writable: false))
                {
                    return new Bitmap(ms);
                }
            case Stream stream when stream.CanRead:
                if (stream.CanSeek)
                {
                    stream.Position = 0;
                }

                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    if (ms.Length == 0)
                    {
                        return null;
                    }

                    ms.Position = 0;
                    return new Bitmap(ms);
                }
            case Bitmap bitmap:
                return bitmap;
            default:
                return null;
        }
    }

    private static Bitmap? TryGetBitmapFromWinFormsClipboard()
    {
        try
        {
            if (!System.Windows.Forms.Clipboard.ContainsImage())
            {
                return null;
            }

            using var image = System.Windows.Forms.Clipboard.GetImage();
            if (image is null)
            {
                return null;
            }

            using var ms = new MemoryStream();
            image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }
}
