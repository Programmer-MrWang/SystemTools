using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace SystemTools.Helpers;

/// <summary>Use the typed 11.3 clipboard API and keep a Windows fallback for bitmap-only producers.</summary>
public static class AvaloniaClipboardCompat
{
    public static async Task<string?> TryGetTextAsync(IClipboard? clipboard) =>
        clipboard == null ? null : await clipboard.TryGetTextAsync();

    public static async Task<Bitmap?> TryGetBitmapAsync(IClipboard? clipboard)
    {
        if (clipboard == null) return null;
        try
        {
            var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap != null || !OperatingSystem.IsWindows()) return bitmap;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"无法读取 Avalonia 位图：{ex.GetType().Name}");
        }

        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!System.Windows.Forms.Clipboard.ContainsImage()) return null;
            using var image = System.Windows.Forms.Clipboard.GetImage();
            if (image == null) return null;
            using var ms = new MemoryStream();
            image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;
            return new Bitmap(ms);
        });
    }
}
