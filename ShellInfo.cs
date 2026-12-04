using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Fonzieplorer;

/// <summary>Iconen en typenamen uit de Windows-shell (met cache). Alleen vanaf de UI-thread gebruiken.</summary>
internal static class ShellInfo
{
    public record Entry(ImageSource? Icon, string Type, string Display);

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> UniqueIconExt = new(StringComparer.OrdinalIgnoreCase)
    { ".exe", ".lnk", ".ico", ".url", ".scr", ".cur", ".ani", ".appref-ms", ".msc" };

    /// <summary>True for UNC paths and mapped network drives (asking the shell about these can take seconds).</summary>
    public static bool IsNetwork(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            if (root.StartsWith(@"\\")) return true;
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch { return false; }
    }

    public static bool NeedsOwnIcon(string name) => UniqueIconExt.Contains(Path.GetExtension(name)) || Path.GetExtension(name).Equals(".svg", StringComparison.OrdinalIgnoreCase) || CadFiles.Is(Path.GetExtension(name));

    public static Entry Folder() => Cached("<dir>", () => Query("folder", true, true));

    public static Entry ForExtension(string name)
    {
        string ext = Path.GetExtension(name);
        return Cached("ext:" + ext, () => Query("file" + ext, true, false));
    }

    /// <summary>Echte shell-info voor een bestaand pad (schijven, exe's, mappen).</summary>
    public static Entry Real(string path) => Query(path, false, false);

    public static string DisplayName(string path) => Cached("disp:" + path, () => Query(path, false, false)).Display;

    private static Entry Cached(string key, Func<Entry> make)
    {
        if (!Cache.TryGetValue(key, out var e))
            Cache[key] = e = make();
        return e;
    }

    private static Entry Query(string path, bool useAttrs, bool isDir)
    {
        uint flags = Native.SHGFI_ICON | Native.SHGFI_SMALLICON | Native.SHGFI_TYPENAME | Native.SHGFI_DISPLAYNAME;
        if (useAttrs) flags |= Native.SHGFI_USEFILEATTRIBUTES;
        var info = new Native.SHFILEINFO();
        try
        {
            Native.SHGetFileInfo(path, isDir ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), flags);
        }
        catch { return new Entry(null, "", Path.GetFileName(path)); }

        ImageSource? icon = null;
        if (info.hIcon != IntPtr.Zero)
        {
            try
            {
                var bmp = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                icon = bmp;
            }
            finally { Native.DestroyIcon(info.hIcon); }
        }
        return new Entry(icon, info.szTypeName ?? "", string.IsNullOrEmpty(info.szDisplayName) ? path : info.szDisplayName);
    }

    public static string? DownloadsFolder()
    {
        try
        {
            if (Native.SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p) == 0)
            {
                string? s = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
                return s;
            }
        }
        catch { }
        return null;
    }
}
