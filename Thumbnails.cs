using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Fonzieplorer;

/// <summary>Real Windows thumbnails (images, videos, PDFs, STL if a thumbnail handler is installed, folder icons, ...).</summary>
internal static class Thumbnails
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int cb, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    /// <param name="thumbnailOnly">true = only a real thumbnail of the content; null when the file would only get its type icon.</param>
    public static ImageSource? Get(string path, int size, bool thumbnailOnly = false)
    {
        IShellItemImageFactory? f = null;
        try
        {
            var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out f);
            if (f.GetImage(new SIZE { cx = size, cy = size }, thumbnailOnly ? 0x1u | 0x8u /* BIGGERSIZEOK | THUMBNAILONLY */ : 0x1u /* BIGGERSIZEOK */, out var hbm) != 0 || hbm == IntPtr.Zero) return null;
            try
            {
                GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm);
                int w = bm.bmWidth, h = bm.bmHeight;
                if (w <= 0 || h <= 0) return null;
                var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                var buf = new byte[w * h * 4];
                var dc = GetDC(IntPtr.Zero);
                try { GetDIBits(dc, hbm, 0, (uint)h, buf, ref bmi, 0); }
                finally { ReleaseDC(IntPtr.Zero, dc); }
                bool alpha = false;
                for (int i = 3; i < buf.Length; i += 4) if (buf[i] != 0) { alpha = true; break; }
                var bs = BitmapSource.Create(w, h, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, buf, w * 4);
                bs.Freeze();
                return bs;
            }
            finally { DeleteObject(hbm); }
        }
        catch { return null; }
        finally { if (f != null) Marshal.ReleaseComObject(f); }
    }
}
