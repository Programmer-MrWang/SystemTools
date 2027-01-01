/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Microsoft.Win32.SafeHandles;

namespace SystemTools.Services;

// Stretch directly into the bounded, top-down BGRA buffer. In particular, opening
// an AI window on a 4K screen never creates a monitor-sized bitmap in this plugin.
internal sealed class GlassDesktopSource : IDisposable
{
    private readonly PixelSize _size;
    private readonly BitmapHandle _bitmap;
    private readonly IntPtr _pixels;

    public GlassDesktopSource(PixelSize size)
    {
        _size = size;
        var info = new BitmapInfo
        {
            HeaderSize = (uint)Marshal.SizeOf<BitmapInfo>(),
            Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32
        };
        _bitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out _pixels, IntPtr.Zero, 0);
        if (_bitmap.IsInvalid || _pixels == IntPtr.Zero) throw new Win32Exception();
    }

    public ReadOnlySpan<int> Capture(PixelRect area)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception();
        try { return CopyFrom(screen, area); }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    // Also used by the smoke test with a synthetic, memory-backed DC.
    internal unsafe ReadOnlySpan<int> CopyFrom(IntPtr source, PixelRect area)
    {
        const int halftone = 4;
        const uint srcCopy = 0x00CC0020;
        IntPtr dc = CreateCompatibleDC(source);
        if (dc == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr old = SelectObject(dc, _bitmap.DangerousGetHandle());
            if (old == IntPtr.Zero || old == -1) throw new Win32Exception();
            try
            {
                if (area.Size != _size)
                {
                    if (SetStretchBltMode(dc, halftone) == 0 || !SetBrushOrgEx(dc, 0, 0, IntPtr.Zero))
                        throw new Win32Exception();
                }
                if (!StretchBlt(dc, 0, 0, _size.Width, _size.Height, source,
                        area.X, area.Y, area.Width, area.Height, srcCopy) || !GdiFlush())
                    throw new Win32Exception();
            }
            finally
            {
                SelectObject(dc, old);
                GC.KeepAlive(_bitmap);
            }
        }
        finally { DeleteDC(dc); }
        return new ReadOnlySpan<int>(_pixels.ToPointer(), _size.Width * _size.Height);
    }

    public void Dispose() => _bitmap.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint HeaderSize;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    private sealed class BitmapHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public BitmapHandle() : base(true) { }
        protected override bool ReleaseHandle() => DeleteObject(handle);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern BitmapHandle CreateDIBSection(
        IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool StretchBlt(
        IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, int sw, int sh, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
*/
