using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Fonzieplorer;

/// <summary>Copy/move/delete through the Windows shell (progress, conflict dialogs, recycle bin) plus our own clipboard.</summary>
internal static class FileOps
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
    private const ushort FOF_RENAMEONCOLLISION = 0x8, FOF_ALLOWUNDO = 0x40, FOF_WANTNUKEWARNING = 0x4000;

    /// <summary>Why the last shell operation failed (null = fine or cancelled by the user).</summary>
    public static string? LastFailure;
    public static bool LastDenied;

    private static void SetFailure(int r, int aborted)
    {
        LastFailure = null; LastDenied = false;
        if (r == 0 || aborted != 0) return;
        if (r == 0x75 || r == 0x4C7 || r == 0x402) return; // cancelled by the user
        LastDenied = r == 5 || r == 0x78;
        LastFailure = r switch
        {
            5 or 0x78 => "Access was denied.",
            0x79 or 0x10B => "The path is too long.",
            0x7C or 0x7E or 2 or 3 => "A file or folder could not be found.",
            0x71 or 0x7D => "The source and the destination are the same.",
            0x76 => "A folder can't be moved or copied into itself.",
            32 => "A file is in use by another program.",
            112 => "There is not enough free disk space.",
            _ => $"Windows reported error 0x{r:X}."
        };
    }

    public static void Log(string text)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "fonzie.log"), text + "\n"); } catch { }
    }

    public static IntPtr MainHwnd =>
        Application.Current.MainWindow is Window w ? new WindowInteropHelper(w).Handle : IntPtr.Zero;

    private static bool Run(uint func, IEnumerable<string> from, string? to, ushort flags)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = MainHwnd,
            wFunc = func,
            pFrom = string.Join("\0", from) + "\0",
            pTo = to == null ? null : to + "\0",
            fFlags = flags
        };
        int r = SHFileOperationW(ref op);
        SetFailure(r, op.fAnyOperationsAborted);
        return r == 0 && op.fAnyOperationsAborted == 0;
    }

    private static HashSet<string> Names(string dir)
    {
        try { return new HashSet<string>(Directory.EnumerateFileSystemEntries(dir).Select(p => p), StringComparer.OrdinalIgnoreCase); }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>Copy or move; returns what actually arrived at the destination (source -> destination).</summary>
    public static List<(string Src, string Dst)> Transfer(IReadOnlyList<string> sources, string destDir, bool move)
    {
        var result = new List<(string, string)>();
        if (sources.Count == 0) return result;
        bool sameDir = sources.All(s => string.Equals(Path.GetDirectoryName(s.TrimEnd('\\')), destDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        var before = Names(destDir);

        ushort flags = (ushort)(sameDir ? FOF_RENAMEONCOLLISION : 0);
        Run(move ? FO_MOVE : FO_COPY, sources, destDir, flags);

        if (move)
        {
            foreach (var s in sources)
            {
                string dst = Path.Combine(destDir, Path.GetFileName(s.TrimEnd('\\')));
                if (!PathExists(s) && PathExists(dst)) result.Add((s, dst));
            }
        }
        else
        {
            var created = Names(destDir).Where(p => !before.Contains(p)).ToList();
            // Pair by order where possible; undo only needs the created paths.
            for (int i = 0; i < created.Count; i++)
                result.Add((i < sources.Count ? sources[i] : "", created[i]));
        }
        return result;
    }

    public static string UniquePath(string dir, string name)
    {
        string full = Path.Combine(dir, name);
        if (!File.Exists(full) && !Directory.Exists(full)) return full;
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            full = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(full) && !Directory.Exists(full)) return full;
        }
    }

    public static bool PathExists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>Send to recycle bin (or delete permanently). Returns the paths that are really gone.</summary>
    public static List<string> Delete(IReadOnlyList<string> paths, bool permanent = false)
    {
        Run(FO_DELETE, paths, null, (ushort)(permanent ? 0 : (FOF_ALLOWUNDO | FOF_WANTNUKEWARNING)));
        return paths.Where(p => !PathExists(p)).ToList();
    }

    // ───────────────────────── Clipboard ─────────────────────────

    public static void SetClipboard(IEnumerable<string> paths, bool cut)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(list);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1)));
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(data, true); return; }
            catch (COMException) { System.Threading.Thread.Sleep(40); }
        }
    }

    public static (List<string> Paths, bool Cut)? GetClipboard()
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (!Clipboard.ContainsFileDropList()) return null;
                var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
                bool cut = false;
                if (Clipboard.GetDataObject()?.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
                    cut = (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0;
                return (paths, cut);
            }
            catch (COMException) { System.Threading.Thread.Sleep(40); }
        }
        return null;
    }

    // ───────────────────────── Recycle bin restore ─────────────────────────

    /// <summary>Restore items from the recycle bin by their original path (used by Undo of a delete).</summary>
    public static void Restore(IReadOnlyList<string> originalPaths)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic bin = shell.NameSpace(10);
            var wanted = new HashSet<string>(originalPaths, StringComparer.OrdinalIgnoreCase);
            foreach (dynamic item in bin.Items())
            {
                string name = item.Name;
                string where = bin.GetDetailsOf(item, 1);
                string full = Path.Combine(where, name);
                bool match = wanted.Contains(full) ||
                             wanted.Any(w => string.Equals(Path.Combine(Path.GetDirectoryName(w) ?? "", Path.GetFileNameWithoutExtension(w)), full, StringComparison.OrdinalIgnoreCase));
                if (match) item.InvokeVerb("undelete");
            }
        }
        catch { }
    }
}

/// <summary>Undo / redo for file operations done in this program.</summary>
internal static class UndoManager
{
    public sealed record Entry(string Text, Action Undo, Action Redo);

    private static readonly List<Entry> UndoStack = new();
    private static readonly List<Entry> RedoStack = new();

    public static event Action? Changed;

    public static bool CanUndo => UndoStack.Count > 0;
    public static bool CanRedo => RedoStack.Count > 0;
    public static string? UndoText => UndoStack.Count > 0 ? UndoStack[^1].Text : null;
    public static string? RedoText => RedoStack.Count > 0 ? RedoStack[^1].Text : null;

    public static void Push(Entry e)
    {
        UndoStack.Add(e);
        if (UndoStack.Count > 50) UndoStack.RemoveAt(0);
        RedoStack.Clear();
        Changed?.Invoke();
    }

    public static void Undo()
    {
        if (UndoStack.Count == 0) return;
        var e = UndoStack[^1];
        UndoStack.RemoveAt(UndoStack.Count - 1);
        try { e.Undo(); } catch (Exception ex) { FileOps.Log("undo failed: " + ex); }
        RedoStack.Add(e);
        Changed?.Invoke();
    }

    public static void Redo()
    {
        if (RedoStack.Count == 0) return;
        var e = RedoStack[^1];
        RedoStack.RemoveAt(RedoStack.Count - 1);
        try { e.Redo(); } catch { }
        UndoStack.Add(e);
        Changed?.Invoke();
    }
}
