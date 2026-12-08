using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Fonzieplorer;

/// <summary>
/// Toont het echte Windows-contextmenu (IContextMenu) voor bestanden/mappen of de achtergrond van een map.
/// </summary>
internal static class ShellMenu
{
    public const int CustomBase = 0x8001;

    private const uint CMF_NORMAL = 0, CMF_EXPLORE = 0x4, CMF_CANRENAME = 0x10, CMF_ITEMMENU = 0x80, CMF_EXTENDEDVERBS = 0x100;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, MF_BYPOSITION = 0x400;
    private const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100;
    private const int WM_INITMENUPOPUP = 0x117, WM_DRAWITEM = 0x2B, WM_MEASUREITEM = 0x2C, WM_MENUCHAR = 0x120;
    private const int CMIC_MASK_UNICODE = 0x4000, CMIC_MASK_PTINVOKE = 0x20000000;

    private static Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");

    private sealed class Holder : IDisposable
    {
        public readonly List<IntPtr> Pidls = new();
        public readonly List<object> Coms = new();
        public IContextMenu? Menu;

        public void Dispose()
        {
            foreach (var c in Coms) { try { Marshal.ReleaseComObject(c); } catch { } }
            foreach (var p in Pidls) Marshal.FreeCoTaskMem(p);
        }

        public static Holder? ForItems(IntPtr hwnd, IReadOnlyList<string> paths)
        {
            var h = new Holder();
            foreach (var p in paths)
                if (Native.SHParseDisplayName(p, IntPtr.Zero, out var pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                    h.Pidls.Add(pidl);
            if (h.Pidls.Count == 0) { h.Dispose(); return null; }

            var iidSf = IID_IShellFolder;
            if (Native.SHBindToParent(h.Pidls[0], ref iidSf, out var ppv, out _) != 0) { h.Dispose(); return null; }
            var parent = (IShellFolder)Marshal.GetObjectForIUnknown(ppv);
            Marshal.Release(ppv);
            h.Coms.Add(parent);

            var children = h.Pidls.Select(Native.ILFindLastID).ToArray();
            var iidCm = IID_IContextMenu;
            if (parent.GetUIObjectOf(hwnd, (uint)children.Length, children, ref iidCm, IntPtr.Zero, out var pcm) != 0 || pcm == IntPtr.Zero)
            { h.Dispose(); return null; }
            h.Menu = (IContextMenu)Marshal.GetObjectForIUnknown(pcm);
            Marshal.Release(pcm);
            h.Coms.Add(h.Menu);
            return h;
        }

        public static Holder? ForBackground(IntPtr hwnd, string folder)
        {
            var h = new Holder();
            if (Native.SHParseDisplayName(folder, IntPtr.Zero, out var pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
            { h.Dispose(); return null; }
            h.Pidls.Add(pidl);

            if (Native.SHGetDesktopFolder(out var pDesk) != 0) { h.Dispose(); return null; }
            var desktop = (IShellFolder)Marshal.GetObjectForIUnknown(pDesk);
            Marshal.Release(pDesk);
            h.Coms.Add(desktop);

            var iidSf = IID_IShellFolder;
            if (desktop.BindToObject(pidl, IntPtr.Zero, ref iidSf, out var pFolder) != 0) { h.Dispose(); return null; }
            var sf = (IShellFolder)Marshal.GetObjectForIUnknown(pFolder);
            Marshal.Release(pFolder);
            h.Coms.Add(sf);

            var iidCm = IID_IContextMenu;
            if (sf.CreateViewObject(hwnd, ref iidCm, out var pcm) != 0 || pcm == IntPtr.Zero) { h.Dispose(); return null; }
            h.Menu = (IContextMenu)Marshal.GetObjectForIUnknown(pcm);
            Marshal.Release(pcm);
            h.Coms.Add(h.Menu);
            return h;
        }
    }

    // handler(customId, verb) -> true als de aanroeper de actie zelf afhandelt.
    public static bool ShowItems(IntPtr hwnd, IReadOnlyList<string> paths, int x, int y,
        IReadOnlyList<(int Id, string Text)> extras, Func<int, string, bool> handler)
    {
        string kind = paths.Count > 0 && Directory.Exists(paths[0]) ? "folder" : Path.GetExtension(paths.Count > 0 ? paths[0] : "");
        CrashReporter.Note($"Right-click menu on {paths.Count} item(s) ({kind})");
        using var h = Holder.ForItems(hwnd, paths);
        if (h?.Menu == null) return false;
        uint flags = CMF_NORMAL | CMF_EXPLORE | CMF_CANRENAME | CMF_ITEMMENU;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) flags |= CMF_EXTENDEDVERBS;
        return Run(hwnd, h.Menu, flags, x, y, extras, handler);
    }

    public static bool ShowBackground(IntPtr hwnd, string folder, int x, int y, Func<int, string, bool> handler,
        IReadOnlyList<(int Id, string Text)>? extras = null)
    {
        CrashReporter.Note("Right-click menu on empty space of a folder");
        using var h = Holder.ForBackground(hwnd, folder);
        if (h?.Menu == null) return false;
        uint flags = CMF_NORMAL | CMF_EXPLORE;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) flags |= CMF_EXTENDEDVERBS;
        return Run(hwnd, h.Menu, flags, x, y, extras ?? Array.Empty<(int, string)>(), handler);
    }

    public static void InvokeVerbOnItems(IntPtr hwnd, IReadOnlyList<string> paths, string verb)
    {
        using var h = Holder.ForItems(hwnd, paths);
        if (h?.Menu != null) InvokeByName(hwnd, h.Menu, verb);
    }

    public static void InvokeVerbOnBackground(IntPtr hwnd, string folder, string verb)
    {
        using var h = Holder.ForBackground(hwnd, folder);
        if (h?.Menu != null) InvokeByName(hwnd, h.Menu, verb);
    }

    private static void InvokeByName(IntPtr hwnd, IContextMenu cm, string verb)
    {
        IntPtr menu = Native.CreatePopupMenu();
        try
        {
            cm.QueryContextMenu(menu, 0, 1, 0x7FFF, CMF_NORMAL | CMF_CANRENAME);
            IntPtr a = Marshal.StringToHGlobalAnsi(verb), w = Marshal.StringToHGlobalUni(verb);
            try { Invoke(cm, hwnd, a, w, 0, 0); }
            finally { Marshal.FreeHGlobal(a); Marshal.FreeHGlobal(w); }
        }
        finally { Native.DestroyMenu(menu); }
    }

    private static bool Run(IntPtr hwnd, IContextMenu cm, uint flags, int x, int y,
        IReadOnlyList<(int Id, string Text)> extras, Func<int, string, bool> handler)
    {
        IntPtr menu = Native.CreatePopupMenu();
        var cm2 = cm as IContextMenu2;
        var cm3 = cm as IContextMenu3;
        var src = HwndSource.FromHwnd(hwnd);

        IntPtr Hook(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == WM_INITMENUPOPUP || msg == WM_DRAWITEM || msg == WM_MEASUREITEM || msg == WM_MENUCHAR)
            {
                if (cm3 != null)
                {
                    if (cm3.HandleMenuMsg2((uint)msg, wp, lp, out var res) == 0) { handled = true; return res; }
                }
                else if (cm2 != null && msg != WM_MENUCHAR)
                {
                    if (cm2.HandleMenuMsg((uint)msg, wp, lp) == 0)
                    {
                        handled = true;
                        return msg == WM_INITMENUPOPUP ? IntPtr.Zero : (IntPtr)1;
                    }
                }
            }
            return IntPtr.Zero;
        }

        HwndSourceHook hook = Hook;
        try
        {
            CrashReporter.Note("  menu: building (QueryContextMenu, shell extensions load here)");
            if (cm.QueryContextMenu(menu, 0, 1, 0x7FFF, flags) < 0) return false;

            int pos = 0;
            foreach (var (id, text) in extras)
                Native.InsertMenuW(menu, pos++, MF_BYPOSITION | MF_STRING, (UIntPtr)(uint)id, text);
            if (extras.Count > 0)
                Native.InsertMenuW(menu, pos, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);

            src?.AddHook(hook);
            Native.SetForegroundWindow(hwnd);
            CrashReporter.Note("  menu: shown");
            uint cmd = Native.TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, x, y, hwnd, IntPtr.Zero);
            Native.PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            if (cmd == 0) { CrashReporter.Note("  menu: closed without a choice"); return false; }

            if (cmd >= CustomBase) { CrashReporter.Note("  menu: own command " + cmd); handler((int)cmd, ""); return true; }

            string verb = GetVerb(cm, cmd - 1);
            CrashReporter.Note($"  menu: chosen '{verb}' (id {cmd - 1})");
            if (handler(0, verb)) return true;
            Invoke(cm, hwnd, (IntPtr)(cmd - 1), (IntPtr)(cmd - 1), x, y);
            return true;
        }
        finally
        {
            src?.RemoveHook(hook);
            Native.DestroyMenu(menu);
        }
    }

    private static string GetVerb(IContextMenu cm, uint id)
    {
        IntPtr buf = Marshal.AllocHGlobal(1024);
        try
        {
            Marshal.WriteInt64(buf, 0);
            if (cm.GetCommandString((UIntPtr)id, 4 /*GCS_VERBW*/, IntPtr.Zero, buf, 512) == 0)
                return Marshal.PtrToStringUni(buf) ?? "";
            Marshal.WriteInt64(buf, 0);
            if (cm.GetCommandString((UIntPtr)id, 0 /*GCS_VERBA*/, IntPtr.Zero, buf, 512) == 0)
                return Marshal.PtrToStringAnsi(buf) ?? "";
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
        return "";
    }

    private static int Invoke(IContextMenu cm, IntPtr hwnd, IntPtr verbA, IntPtr verbW, int x, int y)
    {
        var info = new Native.CMINVOKECOMMANDINFOEX
        {
            cbSize = Marshal.SizeOf<Native.CMINVOKECOMMANDINFOEX>(),
            fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE,
            hwnd = hwnd,
            lpVerb = verbA,
            lpVerbW = verbW,
            nShow = 1,
            ptInvoke = new Native.POINT { X = x, Y = y }
        };
        return cm.InvokeCommand(ref info);
    }
}
