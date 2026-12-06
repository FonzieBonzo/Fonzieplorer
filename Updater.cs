using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Fonzieplorer;

/// <summary>
/// Looks on the website (default https://easyfactuur.com/fonzieplorer/) for a newer version, downloads it and starts the installer.
/// build.bat uploads Fonzieplorer-Setup.zip and Fonzieplorer-Setup.version.txt (line 1 = build stamp yyyyMMdd.HHmmss = date of
/// the last change, line 2 = SHA-256 of the zip). A larger stamp = a newer version. No login is needed to download.
/// </summary>
internal static class Updater
{
    public const string ZipName = "Fonzieplorer-Setup.zip";
    public const string SetupName = "Fonzieplorer-Setup.exe";
    // newer versions ask the .php (it returns the same two lines and logs date, time and IP); the .txt is the fallback
    // and what older program versions use, so build.bat keeps both up to date
    public const string VersionPhp = "Fonzieplorer-Setup.version.php";
    public const string VersionTxt = "Fonzieplorer-Setup.version.txt";
    /// <summary>The website is asked at most this often.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(2);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Fonzieplorer-Updater");
        c.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        return c;
    }

    /// <summary>Build stamp of this program, or null for a build without stamp (development build, or one made before updates existed).</summary>
    public static string? CurrentStamp
    {
        get
        {
            string? v = typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var m = Regex.Match(v ?? "", @"^\d{8}\.\d{6}");
            return m.Success ? m.Value : null;
        }
    }

    public sealed record Offer(string Stamp, string Sha256);

    internal static string BaseUrl
    {
        get
        {
            string u = Settings.Current.UpdateUrl.Trim();
            return (u.Length == 0 ? "https://easyfactuur.com/fonzieplorer/" : u).TrimEnd('/') + "/";
        }
    }

    /// <summary>A build without stamp counts as older than any published version.</summary>
    public static bool IsNewer(Offer o) => CurrentStamp == null || string.CompareOrdinal(o.Stamp, CurrentStamp) > 0;

    /// <summary>Reads the small version file from the website. Runs on a background thread; never throws.</summary>
    public static async Task<(Offer? Offer, string? Error)> FetchLatestAsync()
    {
        // first the .php (which logs the check); if that doesn't work (no PHP, error), the plain .txt
        string? error = null;
        foreach (string name in new[] { VersionPhp, VersionTxt })
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string text = await Http.GetStringAsync(BaseUrl + name + "?t=" + DateTime.UtcNow.Ticks, cts.Token);
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length >= 2 && Regex.IsMatch(lines[0], @"^\d{8}\.\d{6}$") && Regex.IsMatch(lines[1], @"^[0-9a-fA-F]{64}$"))
                    return (new Offer(lines[0], lines[1].ToLowerInvariant()), null);
                error = "The version file on the website is not valid.";
            }
            catch (Exception ex) { error = ex.Message; }
        }
        return (null, error);
    }

    /// <summary>Downloads the zip, checks it against the SHA-256 from the version file, unpacks the installer and starts it.
    /// The caller must close the program right after this returns (the installer needs the files; the program restarts afterwards).</summary>
    public static async Task DownloadAndStartAsync(Offer offer, IProgress<double>? progress = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "FonzieplorerUpdate");
        if (Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch { }
        Directory.CreateDirectory(dir);
        string zipPath = Path.Combine(dir, ZipName), setupPath = Path.Combine(dir, SetupName);

        using (var resp = await Http.GetAsync(BaseUrl + ZipName + "?t=" + DateTime.UtcNow.Ticks, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zipPath);
            var buf = new byte[1 << 16];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                done += n;
                if (total > 0) progress?.Report(100.0 * done / total);
            }
        }

        string sha;
        await using (var fs = File.OpenRead(zipPath)) sha = Convert.ToHexString(await SHA256.HashDataAsync(fs)).ToLowerInvariant();
        if (sha != offer.Sha256)
        {
            File.Delete(zipPath);
            throw new InvalidDataException("The download is damaged or the website changed while downloading. Try again in a minute.");
        }

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entry = zip.GetEntry(SetupName) ?? throw new InvalidDataException($"{SetupName} is not in the downloaded zip.");
            entry.ExtractToFile(setupPath, true);
        }
        StartInstaller(setupPath);
    }

    private static void StartInstaller(string setupPath)
    {
#if UPDATE_TEST
        // only in a test build (-p:DefineConstants=UPDATE_TEST): don't start the installer, just leave a marker
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "fz_update_test.txt"), setupPath);
        return;
#endif
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");
        static string Q(string s) => s.Replace("'", "''");
        // The installer asks for administrator rights itself. Whatever happens (also when UAC is cancelled), the program is started again.
        string script = $"try {{ Start-Process -FilePath '{Q(setupPath)}' -ArgumentList '/SILENT','/CLOSEAPPLICATIONS' -Wait }} catch {{ }}; Start-Process -FilePath '{Q(exe)}'";
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        Process.Start(psi);
    }
}
