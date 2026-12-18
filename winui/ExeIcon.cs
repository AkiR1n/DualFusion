using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DualFusion;

internal static class ExeIcon
{
    const uint ShgfiIcon = 0x000000100;
    const uint ShgfiLargeIcon = 0x000000000;
    const uint ShgfiSmallIcon = 0x000000001;
    const uint DibRgbColors = 0;
    const uint BiRgb = 0;
    const int MaxCacheEntries = 128;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern nuint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetIconInfo(nint hIcon, out IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    static extern int GetObjectW(nint h, int c, out BitmapInfo pv);

    [DllImport("gdi32.dll")]
    static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BitmapInfoHeader lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeleteObject(nint ho);

    readonly record struct RawIcon(int Width, int Height, byte[] Pixels);

    static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RawIcon?> PixelCache = new(StringComparer.Ordinal);

    internal static void ClearCache()
    {
        Cache.Clear();
        PixelCache.Clear();
    }

    // Safe to run on a background thread at startup so Profiles opens with zero SHGetFileInfo UI stall.
    internal static void PrewarmPixels(IEnumerable<string> paths, bool large = true)
    {
        if (App.Testing) return;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string key = (large ? "L:" : "S:") + path.Trim().ToLowerInvariant();
            if (PixelCache.ContainsKey(key)) continue;
            try
            {
                PixelCache[key] = File.Exists(path) ? ExtractPixels(path, large) : null;
            }
            catch
            {
                PixelCache[key] = null;
            }
        }
    }

    internal static ImageSource? Get(string? path, bool large = false)
    {
        if (App.Testing || string.IsNullOrWhiteSpace(path)) return null;

        string key = (large ? "L:" : "S:") + path.Trim().ToLowerInvariant();
        if (Cache.TryGetValue(key, out var cached)) return cached;

        ImageSource? loaded = null;
        try
        {
            if (PixelCache.TryGetValue(key, out var raw))
            {
                loaded = raw is RawIcon r ? ToBitmap(r) : null;
            }
            else if (File.Exists(path))
            {
                var extracted = ExtractPixels(path, large);
                PixelCache[key] = extracted;
                loaded = extracted is RawIcon r ? ToBitmap(r) : null;
            }
        }
        catch
        {
            loaded = null;
        }

        if (Cache.Count >= MaxCacheEntries) Cache.Clear();
        Cache[key] = loaded;
        return loaded;
    }

    static WriteableBitmap ToBitmap(RawIcon raw)
    {
        var bitmap = new WriteableBitmap(raw.Width, raw.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(raw.Pixels, 0, raw.Pixels.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    static RawIcon? ExtractPixels(string path, bool large)
    {
        var info = new ShFileInfo();
        uint flags = ShgfiIcon | (large ? ShgfiLargeIcon : ShgfiSmallIcon);
        if (SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags) == 0 || info.hIcon == 0)
            return null;

        nint hdc = 0;
        IconInfo iconInfo = default;
        try
        {
            if (!GetIconInfo(info.hIcon, out iconInfo) || iconInfo.hbmColor == 0) return null;
            if (GetObjectW(iconInfo.hbmColor, Marshal.SizeOf<BitmapInfo>(), out var bm) == 0) return null;

            int w = bm.bmWidth;
            int h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0 || w > 256 || h > 256) return null;

            hdc = GetDC(0);
            if (hdc == 0) return null;

            var header = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = w,
                biHeight = -h, // Top-down BGRA scanlines
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb
            };

            var pixels = new byte[w * h * 4];
            if (GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)h, pixels, ref header, DibRgbColors) == 0)
                return null;

            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            if (!hasAlpha && iconInfo.hbmMask != 0)
            {
                var maskHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                };
                var mask = new byte[w * h * 4];
                if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)h, mask, ref maskHeader, DibRgbColors) != 0)
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                        pixels[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
                }
                else
                {
                    for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                }
            }

            // WinUI WriteableBitmap uses premultiplied BGRA.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i + 3];
                if (a == 0)
                {
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = 0;
                }
                else if (a < 255)
                {
                    pixels[i] = (byte)((pixels[i] * a + 127) / 255);
                    pixels[i + 1] = (byte)((pixels[i + 1] * a + 127) / 255);
                    pixels[i + 2] = (byte)((pixels[i + 2] * a + 127) / 255);
                }
            }

            return new RawIcon(w, h, pixels);
        }
        finally
        {
            if (hdc != 0) ReleaseDC(0, hdc);
            if (iconInfo.hbmColor != 0) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != 0) DeleteObject(iconInfo.hbmMask);
            DestroyIcon(info.hIcon);
        }
    }
}
