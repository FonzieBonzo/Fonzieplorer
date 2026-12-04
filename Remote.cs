using System.Security.Cryptography;
using System.Text;
using System.Windows;
using FluentFTP;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Fonzieplorer;

public enum RemoteProtocol { Sftp = 0, Ftp = 1, Ftps = 2 }

/// <summary>A saved FTP / FTPS / SFTP login. The password is stored encrypted (Windows DPAPI, current user only).</summary>
public sealed class RemoteProfile
{
    public string Name { get; set; } = "";
    public RemoteProtocol Protocol { get; set; } = RemoteProtocol.Sftp;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    /// <summary>DPAPI-encrypted password (or key passphrase), base64.</summary>
    public string Secret { get; set; } = "";
    public string KeyFile { get; set; } = "";
    public string StartPath { get; set; } = "/";
    /// <summary>Program used to open files from this server: "" = Windows default, "npp", "vscode", or the path of an .exe.</summary>
    public string Editor { get; set; } = "";
    /// <summary>Website that belongs to the start folder, for example https://easyfactuur.com (used for "Open in browser" / "Copy URL").</summary>
    public string Website { get; set; } = "";

    /// <summary>Web address of a file on the server: the start folder is the website root.</summary>
    public string? WebUrl(string remotePath)
    {
        if (string.IsNullOrWhiteSpace(Website)) return null;
        string root = "/" + string.Join('/', (string.IsNullOrWhiteSpace(StartPath) ? "/" : StartPath).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        string path = "/" + string.Join('/', remotePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        string rel;
        if (root == "/") rel = path;
        else if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) rel = "/";
        else if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) rel = path[root.Length..];
        else return null; // outside the website folder
        string escaped = string.Join('/', rel.Split('/').Select(Uri.EscapeDataString));
        return Website.TrimEnd('/') + (escaped.Length == 0 ? "/" : escaped);
    }
    /// <summary>Trusted server fingerprint / certificate thumbprint (trust on first use).</summary>
    public string HostKey { get; set; } = "";

    public string Scheme => Protocol == RemoteProtocol.Sftp ? "sftp" : "ftp";
    public string RootUrl => $"{Scheme}://{Name}";
    public string StartUrl => RemoteManager.Combine(RootUrl, string.IsNullOrWhiteSpace(StartPath) ? "/" : StartPath);

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Fonzieplorer.Remote.v1");

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
    }

    public string GetPassword()
    {
        if (string.IsNullOrEmpty(Secret)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    public RemoteProfile Clone() => (RemoteProfile)MemberwiseClone();
}

public sealed record RemoteEntry(string Name, string Path, bool IsDir, long Size, DateTime? Modified, int Mode = -1);

/// <summary>One live connection to a server. Calls are serialized by RemoteManager.</summary>
internal abstract class RemoteConnection : IDisposable
{
    public abstract bool IsConnected { get; }
    public abstract Task ConnectAsync();
    public abstract Task<List<RemoteEntry>> ListAsync(string dir);
    public abstract Task DownloadAsync(string remote, string local, Action<long>? progress);
    public abstract Task UploadAsync(string local, string remote, Action<long>? progress);
    public abstract Task DeleteFileAsync(string path);
    public abstract Task DeleteDirAsync(string path);
    public abstract Task RenameAsync(string from, string to);
    public abstract Task MkdirAsync(string path);
    public abstract Task ChmodAsync(string path, int mode);
    public abstract Task<bool> ExistsAsync(string path);
    public abstract void Dispose();
}

internal sealed class SftpConnection : RemoteConnection
{
    private readonly RemoteProfile _p;
    private SftpClient? _c;
    public SftpConnection(RemoteProfile p) => _p = p;

    public override bool IsConnected => _c?.IsConnected == true;

    public override Task ConnectAsync() => Task.Run(() =>
    {
        var auth = new List<AuthenticationMethod>();
        string pw = _p.GetPassword();
        if (!string.IsNullOrWhiteSpace(_p.KeyFile))
        {
            var key = string.IsNullOrEmpty(pw) ? new PrivateKeyFile(_p.KeyFile) : new PrivateKeyFile(_p.KeyFile, pw);
            auth.Add(new PrivateKeyAuthenticationMethod(_p.User, key));
        }
        else
        {
            auth.Add(new PasswordAuthenticationMethod(_p.User, pw));
            auth.Add(new KeyboardInteractiveAuthenticationMethod(_p.User));
            ((KeyboardInteractiveAuthenticationMethod)auth[^1]).AuthenticationPrompt += (_, e) =>
            {
                foreach (var pr in e.Prompts) pr.Response = pw;
            };
        }
        var info = new Renci.SshNet.ConnectionInfo(_p.Host, _p.Port, _p.User, auth.ToArray()) { Timeout = TimeSpan.FromSeconds(15) };
        var c = new SftpClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30), OperationTimeout = TimeSpan.FromMinutes(5) };
        c.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = RemoteManager.CheckHostKey(_p, e.HostKeyName + " " + e.FingerPrintSHA256);
        };
        c.Connect();
        _c = c;
    });

    public override Task<List<RemoteEntry>> ListAsync(string dir) => Task.Run(() =>
    {
        var list = new List<RemoteEntry>();
        foreach (var f in _c!.ListDirectory(dir))
        {
            if (f.Name == "." || f.Name == "..") continue;
            var a = f.Attributes;
            int mode = (a.OwnerCanRead ? 256 : 0) | (a.OwnerCanWrite ? 128 : 0) | (a.OwnerCanExecute ? 64 : 0) |
                       (a.GroupCanRead ? 32 : 0) | (a.GroupCanWrite ? 16 : 0) | (a.GroupCanExecute ? 8 : 0) |
                       (a.OthersCanRead ? 4 : 0) | (a.OthersCanWrite ? 2 : 0) | (a.OthersCanExecute ? 1 : 0);
            list.Add(new RemoteEntry(f.Name, f.FullName, f.IsDirectory, f.IsDirectory ? 0 : f.Length, f.LastWriteTime, mode));
        }
        return list;
    });

    public override Task DownloadAsync(string remote, string local, Action<long>? progress) => Task.Run(() =>
    {
        using var fs = File.Create(local);
        _c!.DownloadFile(remote, fs, progress == null ? null : b => progress((long)b));
    });

    public override Task UploadAsync(string local, string remote, Action<long>? progress) => Task.Run(() =>
    {
        using var fs = File.OpenRead(local);
        _c!.UploadFile(fs, remote, true, progress == null ? null : b => progress((long)b));
    });

    public override Task DeleteFileAsync(string path) => Task.Run(() => _c!.DeleteFile(path));
    public override Task DeleteDirAsync(string path) => Task.Run(() => _c!.DeleteDirectory(path));
    public override Task RenameAsync(string from, string to) => Task.Run(() => _c!.RenameFile(from, to));
    public override Task MkdirAsync(string path) => Task.Run(() => _c!.CreateDirectory(path));
    public override Task ChmodAsync(string path, int mode) => Task.Run(() => _c!.ChangePermissions(path, (short)mode));
    public override Task<bool> ExistsAsync(string path) => Task.Run(() => _c!.Exists(path));

    public override void Dispose() { try { _c?.Dispose(); } catch { } _c = null; }
}

internal sealed class FtpConnection : RemoteConnection
{
    private readonly RemoteProfile _p;
    private AsyncFtpClient? _c;
    public FtpConnection(RemoteProfile p) => _p = p;

    public override bool IsConnected => _c?.IsConnected == true;

    public override async Task ConnectAsync()
    {
        var c = new AsyncFtpClient(_p.Host, string.IsNullOrEmpty(_p.User) ? "anonymous" : _p.User, _p.GetPassword(), _p.Port);
        c.Config.ConnectTimeout = 15000;
        c.Config.ReadTimeout = 60000;
        c.Config.DataConnectionConnectTimeout = 15000;
        c.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        c.Config.EncryptionMode = _p.Protocol == RemoteProtocol.Ftps ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        c.Config.DataConnectionEncryption = _p.Protocol == RemoteProtocol.Ftps;
        c.ValidateCertificate += (_, e) =>
        {
            string thumb = e.Certificate != null ? new System.Security.Cryptography.X509Certificates.X509Certificate2(e.Certificate).Thumbprint : "";
            e.Accept = RemoteManager.CheckHostKey(_p, "TLS certificate " + thumb);
        };
        await c.Connect();
        _c = c;
    }

    public override async Task<List<RemoteEntry>> ListAsync(string dir)
    {
        var items = await _c!.GetListing(dir);
        var list = new List<RemoteEntry>();
        foreach (var f in items)
        {
            if (f.Type != FtpObjectType.File && f.Type != FtpObjectType.Directory && f.Type != FtpObjectType.Link) continue;
            bool isDir = f.Type == FtpObjectType.Directory;
            list.Add(new RemoteEntry(f.Name, f.FullName, isDir, isDir ? 0 : Math.Max(0, f.Size), f.Modified == DateTime.MinValue ? null : f.Modified, ModeFromFtp(f.Chmod)));
        }
        return list;
    }

    public override async Task DownloadAsync(string remote, string local, Action<long>? progress)
    {
        IProgress<FtpProgress>? ip = progress == null ? null : new Progress<FtpProgress>(p => progress(p.TransferredBytes));
        var st = await _c!.DownloadFile(local, remote, FtpLocalExists.Overwrite, FtpVerify.None, ip);
        if (st == FtpStatus.Failed) throw new IOException("The download failed.");
    }

    public override async Task UploadAsync(string local, string remote, Action<long>? progress)
    {
        IProgress<FtpProgress>? ip = progress == null ? null : new Progress<FtpProgress>(p => progress(p.TransferredBytes));
        var st = await _c!.UploadFile(local, remote, FtpRemoteExists.Overwrite, false, FtpVerify.None, ip);
        if (st == FtpStatus.Failed) throw new IOException("The upload failed.");
    }

    public override Task DeleteFileAsync(string path) => _c!.DeleteFile(path);
    public override Task DeleteDirAsync(string path) => _c!.DeleteDirectory(path);
    public override async Task RenameAsync(string from, string to) => await _c!.Rename(from, to);
    public override async Task MkdirAsync(string path) => await _c!.CreateDirectory(path);

    private static int ModeFromFtp(int digits)
    {
        if (digits <= 0) return -1;
        try { return Convert.ToInt32(digits.ToString(), 8) & 0x1FF; } catch { return -1; }
    }

    public override async Task ChmodAsync(string path, int mode)
    {
        string digits = Convert.ToString(mode & 0x1FF, 8).PadLeft(3, '0');
        var reply = await _c!.Execute($"SITE CHMOD {digits} {path}");
        if (!reply.Success) throw new IOException("The server refused to change the permissions: " + reply.Message);
    }
    public override async Task<bool> ExistsAsync(string path) => await _c!.FileExists(path) || await _c.DirectoryExists(path);

    public override void Dispose() { try { _c?.Dispose(); } catch { } _c = null; }
}

/// <summary>Connections, path handling and recursive file operations for FTP / FTPS / SFTP locations (ftp://Name/dir, sftp://Name/dir).</summary>
public static class RemoteManager
{
    private sealed class Slot
    {
        public RemoteConnection? Conn;
        public readonly SemaphoreSlim Lock = new(1, 1);
    }

    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.OrdinalIgnoreCase);

    // ───────────────────────── Paths ─────────────────────────

    public static bool IsRemote(string? p) =>
        p != null && (p.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) || p.StartsWith("sftp://", StringComparison.OrdinalIgnoreCase));

    /// <summary>"sftp://Name/a/b" -> ("Name", "/a/b").</summary>
    public static (string Name, string Path) Split(string url)
    {
        int i = url.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = url.IndexOf('/', i);
        if (slash < 0) return (Uri.UnescapeDataString(url[i..]), "/");
        string name = url[i..slash];
        string path = url[slash..];
        return (name, path.Length == 0 ? "/" : path);
    }

    public static string Normalize(string url)
    {
        var (name, path) = Split(url);
        path = "/" + string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        var p = Find(name);
        string scheme = p?.Scheme ?? (url.StartsWith("sftp", StringComparison.OrdinalIgnoreCase) ? "sftp" : "ftp");
        return $"{scheme}://{p?.Name ?? name}{(path == "/" ? "/" : path)}";
    }

    public static string Combine(string url, string child)
    {
        var (name, path) = Split(url);
        string scheme = url[..url.IndexOf("://", StringComparison.Ordinal)];
        string full = child.StartsWith('/') ? child : path.TrimEnd('/') + "/" + child;
        return $"{scheme}://{name}{Clean(full)}";
    }

    private static string Clean(string p)
    {
        var parts = p.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }

    public static string? Parent(string url)
    {
        var (name, path) = Split(url);
        string scheme = url[..url.IndexOf("://", StringComparison.Ordinal)];
        if (path == "/" || path == "") return null;
        int i = path.TrimEnd('/').LastIndexOf('/');
        string parent = i <= 0 ? "/" : path[..i];
        return $"{scheme}://{name}{parent}";
    }

    public static string FileName(string url)
    {
        var (_, path) = Split(url);
        path = path.TrimEnd('/');
        int i = path.LastIndexOf('/');
        return i < 0 ? path : path[(i + 1)..];
    }

    public static string DisplayName(string url)
    {
        var (name, path) = Split(url);
        return path == "/" ? name : FileName(url);
    }

    public static string RemotePath(string url) => Split(url).Path;

    public static RemoteProfile? Find(string name) =>
        Settings.Current.Remotes.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    public static RemoteProfile Profile(string url) =>
        Find(Split(url).Name) ?? throw new InvalidOperationException($"The connection '{Split(url).Name}' no longer exists.");

    // ───────────────────────── Trust on first use ─────────────────────────

    /// <summary>Ask once whether to trust a server fingerprint; refuse when it later changes.</summary>
    internal static bool CheckHostKey(RemoteProfile p, string fingerprint)
    {
        var saved = Settings.Current.Remotes.FirstOrDefault(r => r.Name == p.Name) ?? p;
        if (!string.IsNullOrEmpty(saved.HostKey))
        {
            if (saved.HostKey == fingerprint) return true;
            return Application.Current.Dispatcher.Invoke(() =>
            {
                var r = MessageBox.Show(Application.Current.MainWindow,
                    $"WARNING: the identity of '{p.Host}' has changed.\n\nSaved:\n{saved.HostKey}\n\nNow:\n{fingerprint}\n\nThis can mean the server was reinstalled, or that someone is intercepting the connection.\n\nDo you still trust this server?",
                    "Server identity changed", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (r != MessageBoxResult.Yes) return false;
                Settings.Update(_ => saved.HostKey = fingerprint);
                return true;
            });
        }
        return Application.Current.Dispatcher.Invoke(() =>
        {
            var r = MessageBox.Show(Application.Current.MainWindow,
                $"You are connecting to '{p.Host}' for the first time.\n\n{fingerprint}\n\nDo you trust this server?",
                "New server", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) return false;
            saved.HostKey = fingerprint;
            p.HostKey = fingerprint;
            Settings.Update(_ => { });
            return true;
        });
    }

    // ───────────────────────── Connections ─────────────────────────

    private static Slot GetSlot(string name)
    {
        lock (Slots)
        {
            if (!Slots.TryGetValue(name, out var s)) Slots[name] = s = new Slot();
            return s;
        }
    }

    private sealed class SignInCancelledException : Exception
    {
        public SignInCancelledException() : base("Sign-in was cancelled.") { }
    }

    private static readonly Dictionary<string, string> SessionPasswords = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsAuthFailure(Exception ex) =>
        ex is Renci.SshNet.Common.SshAuthenticationException || ex is FluentFTP.Exceptions.FtpAuthenticationException ||
        (ex is FluentFTP.Exceptions.FtpException f && f.InnerException is FluentFTP.Exceptions.FtpAuthenticationException);

    /// <summary>Connects; when the password is rejected, asks for a new one (up to 3 times) and offers to remember it.</summary>
    private static async Task<RemoteConnection> ConnectWithRetryAsync(RemoteProfile p)
    {
        for (int attempt = 0; ; attempt++)
        {
            var use = p;
            if (SessionPasswords.TryGetValue(p.Name, out var sessionPw))
            {
                use = p.Clone();
                use.Secret = RemoteProfile.Protect(sessionPw);
            }
            RemoteConnection c = use.Protocol == RemoteProtocol.Sftp ? new SftpConnection(use) : new FtpConnection(use);
            try
            {
                await c.ConnectAsync();
                return c;
            }
            catch (Exception ex) when (IsAuthFailure(ex) && attempt < 3)
            {
                c.Dispose();
                string reason = attempt == 0
                    ? $"The server {p.Host} rejected the saved login. Enter the password again."
                    : "That password was rejected too. Try again.";
                var answer = PasswordPrompt.Ask(p.Name, p.User, reason);
                if (answer == null) throw new SignInCancelledException();
                SessionPasswords[p.Name] = answer.Value.Password;
                if (answer.Value.Remember && !p.Name.StartsWith("__test__"))
                {
                    p.Secret = RemoteProfile.Protect(answer.Value.Password);
                    Settings.Update(_ => { });
                    SessionPasswords.Remove(p.Name);
                }
            }
            catch { c.Dispose(); throw; }
        }
    }

    private static async Task<T> Use<T>(RemoteProfile p, Func<RemoteConnection, Task<T>> action)
    {
        var slot = GetSlot(p.Name);
        await slot.Lock.WaitAsync();
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                if (slot.Conn == null || !slot.Conn.IsConnected)
                {
                    slot.Conn?.Dispose();
                    slot.Conn = await ConnectWithRetryAsync(p);
                }
                try { return await action(slot.Conn); }
                catch (Exception) when (attempt == 0 && !slot.Conn.IsConnected) { /* connection dropped: reconnect once */ }
            }
        }
        finally { slot.Lock.Release(); }
    }

    private static Task Use(RemoteProfile p, Func<RemoteConnection, Task> action) =>
        Use<bool>(p, async c => { await action(c); return true; });

    public static void Disconnect(string name)
    {
        lock (Slots)
        {
            if (Slots.TryGetValue(name, out var s)) { s.Conn?.Dispose(); s.Conn = null; }
        }
        lock (Pools) { if (Pools.TryGetValue(name, out var pl)) DisposePool(pl); }
    }

    public static void DisconnectAll()
    {
        lock (Slots) foreach (var s in Slots.Values) { s.Conn?.Dispose(); s.Conn = null; }
        lock (Pools) foreach (var pl in Pools.Values) DisposePool(pl);
    }

    public static Task TestAsync(RemoteProfile p) => Use(p.Clone(), c => c.ListAsync(string.IsNullOrWhiteSpace(p.StartPath) ? "/" : p.StartPath));

    // ───────────────────────── Operations ─────────────────────────

    public static async Task<List<RemoteEntry>> ListAsync(string url)
    {
        var p = Profile(url);
        string path = RemotePath(url);
        return await Use(p, c => c.ListAsync(path));
    }

    public static async Task<bool> ExistsAsync(string url)
    {
        var p = Profile(url);
        string path = RemotePath(url);
        return await Use(p, c => c.ExistsAsync(path));
    }

    public static async Task<bool> IsDirAsync(string url)
    {
        var parent = Parent(url);
        if (parent == null) return true;
        string name = FileName(url);
        var list = await ListAsync(parent);
        return list.FirstOrDefault(e => e.Name == name)?.IsDir == true;
    }

    public static async Task<int> GetModeAsync(string url)
    {
        var parent = Parent(url);
        if (parent == null) return -1;
        string name = FileName(url);
        return (await ListAsync(parent)).FirstOrDefault(e => e.Name == name)?.Mode ?? -1;
    }

    public static Task ChmodAsync(string url, int mode)
    {
        var p = Profile(url);
        return Use(p, c => c.ChmodAsync(RemotePath(url), mode));
    }

    public static Task MkdirAsync(string url)
    {
        var p = Profile(url);
        return Use(p, c => c.MkdirAsync(RemotePath(url)));
    }

    public static Task RenameAsync(string url, string newName)
    {
        var p = Profile(url);
        string from = RemotePath(url);
        string to = RemotePath(Combine(Parent(url) ?? url, newName));
        return Use(p, c => c.RenameAsync(from, to));
    }

    public static async Task DeleteAsync(string url)
    {
        var p = Profile(url);
        if (await IsDirAsync(url))
        {
            foreach (var e in await ListAsync(url))
                await DeleteAsync(Combine(url, e.Name));
            await Use(p, c => c.DeleteDirAsync(RemotePath(url)));
        }
        else await Use(p, c => c.DeleteFileAsync(RemotePath(url)));
    }

    /// <summary>When set, transfers report their progress through this sink.</summary>
    public static readonly AsyncLocal<ITransferSink?> CurrentMeter = new();

    // ───────────────────────── Connection pool for transfers ─────────────────────────

    /// <summary>Number of files (and connections) that are transferred at the same time per server.</summary>
    public const int MaxParallel = 3;

    private sealed class Pool
    {
        public readonly SemaphoreSlim Limit = new(MaxParallel, MaxParallel);
        public readonly SemaphoreSlim ConnectLock = new(1, 1);
        public readonly System.Collections.Concurrent.ConcurrentBag<RemoteConnection> Idle = new();
    }

    private static readonly Dictionary<string, Pool> Pools = new(StringComparer.OrdinalIgnoreCase);

    private static Pool GetPool(string name)
    {
        lock (Pools)
        {
            if (!Pools.TryGetValue(name, out var p)) Pools[name] = p = new Pool();
            return p;
        }
    }

    private static void DisposePool(Pool p)
    {
        while (p.Idle.TryTake(out var c)) c.Dispose();
    }

    /// <summary>Runs one transfer on its own connection, so several can run at the same time and listing stays responsive.</summary>
    private static async Task UseTransfer(RemoteProfile p, Func<RemoteConnection, Task> action)
    {
        var pool = GetPool(p.Name);
        await pool.Limit.WaitAsync();
        RemoteConnection? c = null;
        try
        {
            while (pool.Idle.TryTake(out var cand))
            {
                if (cand.IsConnected) { c = cand; break; }
                cand.Dispose();
            }
            if (c == null)
            {
                await pool.ConnectLock.WaitAsync(); // one sign-in prompt at a time
                try { c = await ConnectWithRetryAsync(p); }
                finally { pool.ConnectLock.Release(); }
            }
            await action(c);
            pool.Idle.Add(c);
            c = null;
        }
        finally
        {
            c?.Dispose();
            pool.Limit.Release();
        }
    }

    public static async Task DownloadFileAsync(string url, string localFile, long size = -1)
    {
        var p = Profile(url);
        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);
        var m = CurrentMeter.Value;
        m?.Begin("Downloading", FileName(url), size);
        try { await UseTransfer(p, c => c.DownloadAsync(RemotePath(url), localFile, m == null ? null : m.OnBytes)); }
        finally { m?.End(); }
    }

    public static async Task UploadFileAsync(string localFile, string url)
    {
        var p = Profile(url);
        var m = CurrentMeter.Value;
        long size = -1;
        try { size = new FileInfo(localFile).Length; } catch { }
        m?.Begin("Uploading", Path.GetFileName(localFile), size);
        try { await UseTransfer(p, c => c.UploadAsync(localFile, RemotePath(url), m == null ? null : m.OnBytes)); }
        finally { m?.End(); }
    }

    public enum Conflict { Overwrite, Skip, Cancel }

    private static Conflict AskOverwrite(string name, bool toRemote)
    {
        return Application.Current.Dispatcher.Invoke(() =>
        {
            var r = MessageBox.Show(Application.Current.MainWindow,
                $"'{name}' already exists in the destination{(toRemote ? " on the server" : "")}.\n\nYes = replace it\nNo = skip this item\nCancel = stop",
                "Item already exists", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            return r == MessageBoxResult.Yes ? Conflict.Overwrite : r == MessageBoxResult.No ? Conflict.Skip : Conflict.Cancel;
        });
    }

    // ───────────────────────── Transfer plans ─────────────────────────

    public sealed record TransferFile(string Src, string Dst, long Size, bool Upload);

    /// <summary>Everything that has to happen for one source: folders to create and files to copy.</summary>
    public sealed class TransferPlan
    {
        public readonly List<string> LocalDirs = new();
        public readonly List<string> RemoteDirs = new();
        public readonly List<TransferFile> Files = new();
        /// <summary>True when the user chose to skip at least one existing item (the source must then not be deleted on a move).</summary>
        public bool Skipped;
    }

    private static async Task<(bool IsDir, long Size)> StatAsync(string url)
    {
        var parent = Parent(url);
        if (parent == null) return (true, 0);
        string name = FileName(url);
        var e = (await ListAsync(parent)).FirstOrDefault(x => x.Name == name);
        return e == null ? (false, -1) : (e.IsDir, e.Size);
    }

    public static async Task<TransferPlan> PlanDownloadAsync(string url, string localDir)
    {
        var plan = new TransferPlan();
        var (isDir, size) = await StatAsync(url);
        await PlanDownloadEntry(plan, url, isDir, size, localDir);
        return plan;
    }

    private static async Task PlanDownloadEntry(TransferPlan plan, string url, bool isDir, long size, string localDir)
    {
        string name = FileName(url);
        string target = Path.Combine(localDir, name);
        if (isDir)
        {
            plan.LocalDirs.Add(target);
            foreach (var e in await ListAsync(url))
                await PlanDownloadEntry(plan, Combine(url, e.Name), e.IsDir, e.Size, target);
            return;
        }
        if (File.Exists(target))
        {
            var c = AskOverwrite(name, false);
            if (c == Conflict.Cancel) throw new OperationCanceledException();
            if (c == Conflict.Skip) { plan.Skipped = true; return; }
        }
        plan.Files.Add(new TransferFile(url, target, size, false));
    }

    private static async Task<HashSet<string>> NamesAsync(string dirUrl)
    {
        try { return (await ListAsync(dirUrl)).Select(e => e.Name).ToHashSet(); }
        catch { return new HashSet<string>(); }
    }

    public static async Task<TransferPlan> PlanUploadAsync(string local, string destDirUrl)
    {
        var plan = new TransferPlan();
        await PlanUploadEntry(plan, local, destDirUrl, await NamesAsync(destDirUrl));
        return plan;
    }

    private static async Task PlanUploadEntry(TransferPlan plan, string local, string destDirUrl, HashSet<string> existing)
    {
        string name = Path.GetFileName(local.TrimEnd('\\'));
        string target = Combine(destDirUrl, name);
        if (Directory.Exists(local))
        {
            bool exists = existing.Contains(name);
            if (!exists) plan.RemoteDirs.Add(target);
            var inner = exists ? await NamesAsync(target) : new HashSet<string>();
            foreach (var f in Directory.EnumerateFileSystemEntries(local))
                await PlanUploadEntry(plan, f, target, inner);
            return;
        }
        if (existing.Contains(name))
        {
            var c = AskOverwrite(name, true);
            if (c == Conflict.Cancel) throw new OperationCanceledException();
            if (c == Conflict.Skip) { plan.Skipped = true; return; }
        }
        long size = 0;
        try { size = new FileInfo(local).Length; } catch { }
        plan.Files.Add(new TransferFile(local, target, size, true));
    }

    /// <summary>Creates the folders, then transfers the files up to <see cref="MaxParallel"/> at a time. Progress goes to <see cref="TransferManager"/>.</summary>
    public static async Task ExecuteAsync(IReadOnlyList<TransferPlan> plans)
    {
        var files = plans.SelectMany(p => p.Files).ToList();
        TransferManager.AddWork(files.Count, files.Sum(f => Math.Max(0, f.Size)));

        foreach (var d in plans.SelectMany(p => p.LocalDirs)) Directory.CreateDirectory(d);
        foreach (var d in plans.SelectMany(p => p.RemoteDirs))
        {
            try { await MkdirAsync(d); }
            catch { if (!await ExistsAsync(d)) throw; }
        }

        using var sem = new SemaphoreSlim(MaxParallel);
        using var cts = new CancellationTokenSource();
        Exception? first = null;
        var tasks = files.Select(async f =>
        {
            await sem.WaitAsync();
            try
            {
                if (cts.IsCancellationRequested) return;
                CurrentMeter.Value = TransferManager.NewFileSink();
                if (f.Upload) await UploadFileAsync(f.Src, f.Dst);
                else await DownloadFileAsync(f.Src, f.Dst, f.Size);
            }
            catch (Exception ex)
            {
                first ??= ex;
                cts.Cancel();
            }
            finally { sem.Release(); }
        }).ToList();
        await Task.WhenAll(tasks);
        if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
    }

    /// <summary>Moves inside one server (a rename, instant).</summary>
    public static async Task<bool> RenameMoveAsync(string srcUrl, string destDirUrl)
    {
        string name = FileName(srcUrl);
        string target = Combine(destDirUrl, name);
        if (await ExistsAsync(target))
        {
            var c = AskOverwrite(name, true);
            if (c == Conflict.Cancel) throw new OperationCanceledException();
            if (c == Conflict.Skip) return false;
            await DeleteAsync(target);
        }
        var p = Profile(srcUrl);
        await Use(p, c => c.RenameAsync(RemotePath(srcUrl), RemotePath(target)));
        return true;
    }

    // ───────────────────────── Temp files (open / edit / preview) ─────────────────────────

    public static string TempRoot => Path.Combine(Path.GetTempPath(), "Fonzieplorer", "remote");

    public static void CleanTemp()
    {
        try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, true); } catch { }
    }
}

/// <summary>Turns byte counts of a running transfer into a status line: percentage, speed and time left.</summary>
public sealed class TransferMeter : ITransferSink
{
    private readonly Action<string> _report;
    private readonly object _lock = new();
    private readonly Queue<(long Ticks, long Bytes)> _samples = new();
    private string _verb = "", _name = "";
    private long _size;
    private long _lastReportTicks;

    public TransferMeter(Action<string> report) => _report = report;

    public void Begin(string verb, string name, long size)
    {
        lock (_lock)
        {
            _verb = verb; _name = name; _size = size;
            _samples.Clear();
            _samples.Enqueue((Environment.TickCount64, 0));
            _lastReportTicks = 0;
        }
        OnBytes(0);
    }

    public void End() { lock (_lock) { _samples.Clear(); } }

    public void OnBytes(long bytes)
    {
        string text;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            _samples.Enqueue((now, bytes));
            while (_samples.Count > 2 && now - _samples.Peek().Ticks > 6000) _samples.Dequeue();
            if (now - _lastReportTicks < 250 && bytes != 0 && !(_size > 0 && bytes >= _size)) return;
            _lastReportTicks = now;

            var first = _samples.Peek();
            double secs = (now - first.Ticks) / 1000.0;
            double speed = secs > 0.4 ? (bytes - first.Bytes) / secs : 0;

            var sb = new System.Text.StringBuilder();
            sb.Append(_verb).Append(' ').Append(_name);
            if (_size > 0)
                sb.Append($" — {Math.Min(100, bytes * 100 / _size)} % ({FileItem.FormatBytes(bytes)} of {FileItem.FormatBytes(_size)})");
            else
                sb.Append($" — {FileItem.FormatBytes(bytes)}");
            if (speed > 0)
            {
                sb.Append($" · {FileItem.FormatBytes((long)speed)}/s");
                if (_size > bytes) sb.Append(" · about ").Append(Duration((_size - bytes) / speed)).Append(" left");
            }
            text = sb.ToString();
        }
        _report(text);
    }

    private static string Duration(double seconds)
    {
        int s = (int)Math.Ceiling(seconds);
        if (s < 60) return $"{s} s";
        if (s < 3600) return $"{s / 60} min {s % 60:00} s";
        return $"{s / 3600} h {s % 3600 / 60:00} min";
    }
}

/// <summary>Receives the progress of one file transfer.</summary>
public interface ITransferSink
{
    void Begin(string verb, string name, long size);
    void OnBytes(long bytes);
    void End();
}

/// <summary>
/// Adds up everything that is being transferred right now (files and bytes of all running transfers)
/// and turns it into one status line: files done, percentage, speed and time left.
/// </summary>
public static class TransferManager
{
    private static readonly object L = new();
    private static Action<string>? _report;
    private static int _jobs, _filesTotal, _filesDone;
    private static long _bytesTotal, _bytesDone, _lastReport, _startTicks;
    private static string _verb = "Transferring", _lastName = "";
    private static readonly Queue<(long Ticks, long Bytes)> Samples = new();
    private static readonly HashSet<string> Active = new();

    /// <summary>Marks the start of a transfer job; dispose it when the job is over.</summary>
    public static IDisposable StartJob(Action<string> report)
    {
        lock (L)
        {
            if (_jobs == 0) { _filesTotal = _filesDone = 0; _bytesTotal = _bytesDone = 0; Samples.Clear(); Active.Clear(); _startTicks = Environment.TickCount64; }
            _jobs++;
            _report = report;
        }
        return new Job();
    }

    private sealed class Job : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            string? final = null; Action<string>? rep;
            lock (L)
            {
                _jobs--;
                rep = _report;
                if (_jobs == 0 && _filesTotal > 0)
                {
                    double secs = Math.Max(1, (Environment.TickCount64 - _startTicks) / 1000.0);
                    final = $"Transferred {_filesDone} of {_filesTotal} file{(_filesTotal == 1 ? "" : "s")} ({FileItem.FormatBytes(_bytesDone)}) in {Duration(secs)} · {FileItem.FormatBytes((long)(_bytesDone / secs))}/s";
                }
            }
            if (final != null) rep?.Invoke(final);
        }
    }

    public static void AddWork(int files, long bytes)
    {
        lock (L) { _filesTotal += files; _bytesTotal += bytes; }
    }

    public static ITransferSink NewFileSink() => new FileSink();

    private sealed class FileSink : ITransferSink
    {
        private long _last;
        private string _name = "";
        public void Begin(string verb, string name, long size)
        {
            lock (L) { _verb = verb; _lastName = name; _name = name; Active.Add(name); }
            Report(false);
        }
        public void OnBytes(long bytes)
        {
            lock (L) { long d = bytes - _last; _last = bytes; if (d > 0) _bytesDone += d; }
            Report(false);
        }
        public void End()
        {
            lock (L) { Active.Remove(_name); _filesDone++; }
            Report(true);
        }
    }

    private static void Report(bool force)
    {
        string text; Action<string>? rep;
        lock (L)
        {
            long now = Environment.TickCount64;
            Samples.Enqueue((now, _bytesDone));
            while (Samples.Count > 2 && now - Samples.Peek().Ticks > 6000) Samples.Dequeue();
            if (!force && now - _lastReport < 250) return;
            _lastReport = now;
            rep = _report;

            var first = Samples.Peek();
            double secs = (now - first.Ticks) / 1000.0;
            double speed = secs > 0.4 ? (_bytesDone - first.Bytes) / secs : 0;

            var sb = new System.Text.StringBuilder();
            if (_filesTotal <= 1) sb.Append(_verb).Append(' ').Append(_lastName);
            else
            {
                sb.Append(_jobs > 1 ? "Transferring" : _verb).Append($" {Math.Min(_filesDone + 1, _filesTotal)} of {_filesTotal} files");
                if (Active.Count == 1) sb.Append(" — ").Append(Active.First());
                else if (Active.Count > 1) sb.Append($" — {Active.Count} at a time");
            }
            if (_bytesTotal > 0)
                sb.Append($" — {Math.Min(100, _bytesDone * 100 / _bytesTotal)} % ({FileItem.FormatBytes(_bytesDone)} of {FileItem.FormatBytes(_bytesTotal)})");
            else
                sb.Append($" — {FileItem.FormatBytes(_bytesDone)}");
            if (speed > 0)
            {
                sb.Append($" · {FileItem.FormatBytes((long)speed)}/s");
                if (_bytesTotal > _bytesDone) sb.Append(" · about ").Append(Duration((_bytesTotal - _bytesDone) / speed)).Append(" left");
            }
            text = sb.ToString();
        }
        rep?.Invoke(text);
    }

    private static string Duration(double seconds)
    {
        int s = (int)Math.Ceiling(seconds);
        if (s < 60) return $"{s} s";
        if (s < 3600) return $"{s / 60} min {s % 60:00} s";
        return $"{s / 3600} h {s % 3600 / 60:00} min";
    }
}
