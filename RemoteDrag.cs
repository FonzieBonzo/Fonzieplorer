using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;

namespace Fonzieplorer;

/// <summary>
/// Drag files and folders from an FTP/SFTP server to Windows Explorer, the desktop or any other program.
/// The files are offered as "virtual files": they are downloaded in the background while you drag,
/// and the target reads them when you drop.
/// </summary>
internal static class RemoteDrag
{
    private sealed class Item
    {
        public string Rel = "";
        public string Url = "";
        public bool IsDir;
        public long Size;
        public DateTime Modified = DateTime.Now;
        public string Temp = "";
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, int grfKeyState);
        [PreserveSig] int GiveFeedback(int dwEffect);
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject pDataObj,
        [MarshalAs(UnmanagedType.Interface)] IDropSource pDropSource, int dwOKEffects, out int pdwEffect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);

    private static readonly short CfDescriptor = (short)RegisterClipboardFormatW("FileGroupDescriptorW");
    private static readonly short CfContents = (short)RegisterClipboardFormatW("FileContents");
    private const short CfUnicodeText = 13;

    private sealed class DropSource : IDropSource
    {
        public int QueryContinueDrag(bool escape, int keyState)
        {
            if (escape) return 0x00040101;            // DRAGDROP_S_CANCEL
            if ((keyState & 1) == 0) return 0x00040100; // DRAGDROP_S_DROP (left button released)
            return 0;
        }
        public int GiveFeedback(int effect) => 0x00040102; // DRAGDROP_S_USEDEFAULTCURSORS
    }

    /// <summary>Starts the drag. Returns when the drag has ended.</summary>
    public static void Start(IReadOnlyList<string> urls, Action<string>? report = null)
    {
        List<Item> items;
        try
        {
            items = Task.Run(() => Enumerate(urls)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Application.Current.MainWindow, "Couldn't read the folder on the server.\n\n" + RemoteDialog.Describe(ex), "Fonzieplorer");
            return;
        }
        if (items.Count == 0) return;

        string root = Path.Combine(RemoteManager.TempRoot, "drag", Guid.NewGuid().ToString("N")[..10]);
        foreach (var it in items) it.Temp = Path.Combine(root, it.Rel);

        // download in the background while the user is still dragging
        _ = Task.Run(async () =>
        {
            if (report != null) RemoteManager.CurrentMeter.Value = new TransferMeter(report);
            int files = 0;
            foreach (var it in items)
            {
                if (it.IsDir) { it.Ready.TrySetResult(); continue; }
                try
                {
                    await RemoteManager.DownloadFileAsync(it.Url, it.Temp, it.Size > 0 ? it.Size : -1);
                    it.Ready.TrySetResult();
                    files++;
                }
                catch (Exception ex) { it.Ready.TrySetException(ex); }
            }
            report?.Invoke($"Downloaded {files} file{(files == 1 ? "" : "s")} for the drop.");
        });

        var data = new VirtualFiles(items, urls);
        DoDragDrop(data, new DropSource(), 1 | 2, out _);
    }

    private static async Task<List<Item>> Enumerate(IReadOnlyList<string> urls)
    {
        var list = new List<Item>();
        async Task Add(string url, string rel)
        {
            if (list.Count > 20000) return;
            bool dir = await RemoteManager.IsDirAsync(url);
            if (dir)
            {
                list.Add(new Item { Rel = rel, Url = url, IsDir = true });
                foreach (var e in await RemoteManager.ListAsync(url))
                    await Add(RemoteManager.Combine(url, e.Name), rel + "\\" + e.Name);
            }
            else
            {
                var parent = RemoteManager.Parent(url);
                long size = 0; DateTime mod = DateTime.Now;
                if (parent != null)
                {
                    var e = (await RemoteManager.ListAsync(parent)).FirstOrDefault(x => x.Name == RemoteManager.FileName(url));
                    if (e != null) { size = e.Size; mod = e.Modified ?? DateTime.Now; }
                }
                list.Add(new Item { Rel = rel, Url = url, Size = size, Modified = mod });
            }
        }
        foreach (var u in urls) await Add(u, RemoteManager.FileName(u));
        return list;
    }

    // ───────────────────────── The data object ─────────────────────────

    private sealed class VirtualFiles : System.Runtime.InteropServices.ComTypes.IDataObject
    {
        private readonly List<Item> _items;
        private readonly string _text;
        private readonly List<Item> _files;

        public VirtualFiles(List<Item> items, IReadOnlyList<string> urls)
        {
            _items = items;
            _files = items.Where(i => !i.IsDir).ToList();
            _text = string.Join("\r\n", urls);
        }

        private static FORMATETC Fmt(short cf, TYMED t) => new()
        { cfFormat = cf, ptd = IntPtr.Zero, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = t };

        private static IntPtr ToGlobal(byte[] bytes)
        {
            IntPtr h = GlobalAlloc(0x0042 /* GMEM_MOVEABLE | GMEM_ZEROINIT */, (UIntPtr)(uint)Math.Max(1, bytes.Length));
            IntPtr p = GlobalLock(h);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            GlobalUnlock(h);
            return h;
        }

        private byte[] Descriptor()
        {
            // FILEGROUPDESCRIPTORW: UINT count + count * FILEDESCRIPTORW (592 bytes each)
            var buf = new byte[4 + _items.Count * 592];
            BitConverter.GetBytes(_items.Count).CopyTo(buf, 0);
            for (int i = 0; i < _items.Count; i++)
            {
                var it = _items[i];
                int o = 4 + i * 592;
                uint flags = 0x04 /*ATTRIBUTES*/ | 0x20 /*WRITESTIME*/ | 0x4000 /*PROGRESSUI*/ | (it.IsDir ? 0u : 0x40u /*FILESIZE*/);
                BitConverter.GetBytes(flags).CopyTo(buf, o);
                BitConverter.GetBytes(it.IsDir ? 0x10u : 0x80u).CopyTo(buf, o + 36);
                BitConverter.GetBytes(it.Modified.ToFileTimeUtc()).CopyTo(buf, o + 56);
                BitConverter.GetBytes((uint)((ulong)it.Size >> 32)).CopyTo(buf, o + 64);
                BitConverter.GetBytes((uint)(it.Size & 0xFFFFFFFF)).CopyTo(buf, o + 68);
                string name = it.Rel.Length > 259 ? it.Rel[..259] : it.Rel;
                Encoding.Unicode.GetBytes(name).CopyTo(buf, o + 72);
            }
            return buf;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;
            if (format.cfFormat == CfDescriptor && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            {
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToGlobal(Descriptor());
                return;
            }
            if (format.cfFormat == CfContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0)
            {
                // lindex counts all entries of the descriptor (folders included)
                int idx = format.lindex;
                if (idx < 0 || idx >= _items.Count || _items[idx].IsDir) throw new COMException("", unchecked((int)0x80040064));
                medium.tymed = TYMED.TYMED_ISTREAM;
                medium.unionmember = Marshal.GetComInterfaceForObject(new FileStreamCom(_items[idx]), typeof(IStream));
                return;
            }
            if (format.cfFormat == CfUnicodeText && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            {
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToGlobal(Encoding.Unicode.GetBytes(_text + "\0"));
                return;
            }
            throw new COMException("", unchecked((int)0x80040064)); // DV_E_FORMATETC
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("", unchecked((int)0x80004001));

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.cfFormat == CfDescriptor && (format.tymed & TYMED.TYMED_HGLOBAL) != 0) return 0;
            if (format.cfFormat == CfContents && (format.tymed & TYMED.TYMED_ISTREAM) != 0) return 0;
            if (format.cfFormat == CfUnicodeText && (format.tymed & TYMED.TYMED_HGLOBAL) != 0) return 0;
            return unchecked((int)0x80040064);
        }

        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = IntPtr.Zero;
            return 0x00040130; // DATA_S_SAMEFORMATETC
        }

        public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) { /* ignore (e.g. "Performed DropEffect") */ }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET) throw new COMException("", unchecked((int)0x80004001));
            return new FormatEnum(new[]
            {
                Fmt(CfDescriptor, TYMED.TYMED_HGLOBAL),
                Fmt(CfContents, TYMED.TYMED_ISTREAM),
                Fmt(CfUnicodeText, TYMED.TYMED_HGLOBAL),
            });
        }

        public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
        { connection = 0; return unchecked((int)0x80040003); }
        public void DUnadvise(int connection) => throw new COMException("", unchecked((int)0x80040003));
        public int EnumDAdvise(out IEnumSTATDATA enumAdvise) { enumAdvise = null!; return unchecked((int)0x80040003); }
    }

    private sealed class FormatEnum : IEnumFORMATETC
    {
        private readonly FORMATETC[] _f;
        private int _pos;
        public FormatEnum(FORMATETC[] f) => _f = f;
        public int Next(int celt, FORMATETC[] rgelt, int[] pceltFetched)
        {
            int n = 0;
            while (n < celt && _pos < _f.Length) rgelt[n++] = _f[_pos++];
            if (pceltFetched != null && pceltFetched.Length > 0) pceltFetched[0] = n;
            return n == celt ? 0 : 1;
        }
        public int Skip(int celt) { _pos += celt; return _pos <= _f.Length ? 0 : 1; }
        public int Reset() { _pos = 0; return 0; }
        public void Clone(out IEnumFORMATETC newEnum) => newEnum = new FormatEnum(_f) { _pos = _pos };
    }

    /// <summary>Read-only stream over a file that is being downloaded; reads wait until the download is complete.</summary>
    /// <summary>Waits for a download while the window keeps repainting (so the status bar shows speed and time left).</summary>
    private static void WaitKeepingUiAlive(Task task)
    {
        if (task.IsCompleted) { task.Wait(); return; }
        var dispatcher = Application.Current.Dispatcher;
        if (!dispatcher.CheckAccess()) { task.Wait(); return; }
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        task.Wait();
    }

    private sealed class FileStreamCom : IStream
    {
        private readonly Item _item;
        private FileStream? _fs;
        public FileStreamCom(Item item) => _item = item;

        private FileStream Open()
        {
            if (_fs == null)
            {
                try { WaitKeepingUiAlive(_item.Ready.Task); }
                catch (AggregateException ex) { throw new COMException(ex.InnerException?.Message ?? "Download failed", unchecked((int)0x80004005)); }
                _fs = new FileStream(_item.Temp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            return _fs;
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int n = Open().Read(pv, 0, cb);
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, n);
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            long p = Open().Seek(dlibMove, (SeekOrigin)dwOrigin);
            if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, p);
        }

        public void Stat(out STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new STATSTG { type = 2 /* STGTY_STREAM */, cbSize = _item.Size };
            if ((grfStatFlag & 1) == 0) pstatstg.pwcsName = Path.GetFileName(_item.Rel);
        }

        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("", unchecked((int)0x80030005));
        public void SetSize(long libNewSize) => throw new COMException("", unchecked((int)0x80004001));
        public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) => throw new COMException("", unchecked((int)0x80004001));
        public void Commit(int grfCommitFlags) { }
        public void Revert() { }
        public void LockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("", unchecked((int)0x80004001));
        public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("", unchecked((int)0x80004001));
        public void Clone(out IStream ppstm) => throw new COMException("", unchecked((int)0x80004001));
    }
}
