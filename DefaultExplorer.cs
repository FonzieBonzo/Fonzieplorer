using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Fonzieplorer;

/// <summary>
/// "Use Fonzieplorer as the default file explorer": makes Windows open folders and drives in this program.
/// Windows has no official setting for this, so it is done the way other file managers do it, with keys under
/// HKEY_CURRENT_USER\Software\Classes (this user only, no administrator rights, nothing in HKLM, nothing is deleted):
///  - a verb "Open in Fonzieplorer" on Directory and Drive, set as the default verb (double-click, Enter, Open)
///  - the Win+E shortcut (the "launch folder window" handler of Explorer), best effort
/// What was there before is remembered (HKCU\Software\Fonzieplorer\ReplacedExplorer) and put back by <see cref="Disable"/>.
/// The uninstaller runs "Fonzieplorer.exe --restore-default-explorer", so folders never point to a program that is gone.
/// </summary>
internal static class DefaultExplorer
{
    /// <summary>Where the keys go; tests point these at a scratch key.</summary>
    public static string ClassesPath = @"Software\Classes";
    public static string BackupPath = @"Software\Fonzieplorer\ReplacedExplorer";

    private const string Verb = "openinfonzieplorer";
    private const string WinEClsid = "{52205fd8-5dfb-447d-801a-d0b52f2e83e1}";
    private const string None = "<none>";
    private static readonly string[] Targets = { "Directory", "Drive" };

    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static string Shell(string target) => $@"{ClassesPath}\{target}\shell";
    private static string WinEVerb => $@"{ClassesPath}\CLSID\{WinEClsid}\shell\opennewwindow";

    /// <summary>True when folders currently open in Fonzieplorer (read from the registry, that is the truth).</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var shell = Registry.CurrentUser.OpenSubKey(Shell("Directory"));
            if (shell == null || !string.Equals(shell.GetValue("") as string, Verb, StringComparison.OrdinalIgnoreCase)) return false;
            using var cmd = shell.OpenSubKey(Verb + @"\command");
            return cmd?.GetValue("") is string s && s.Contains("Fonzieplorer", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void Enable(string exePath)
    {
        string command = $"\"{exePath}\" \"%1\"";
        using var backup = Registry.CurrentUser.CreateSubKey(BackupPath);

        foreach (string t in Targets)
        {
            using var shell = Registry.CurrentUser.CreateSubKey(Shell(t));
            // remember the original default verb once (not again when the path is refreshed)
            if (backup.GetValue(t) == null)
            {
                string? current = shell.GetValue("") as string;
                backup.SetValue(t, current == null || current.Equals(Verb, StringComparison.OrdinalIgnoreCase) ? None : current);
            }
            using var verb = shell.CreateSubKey(Verb);
            verb.SetValue("", "Open in Fonzieplorer");
            verb.SetValue("Icon", $"\"{exePath}\",0");
            using var cmd = verb.CreateSubKey("command");
            cmd.SetValue("", command);
            shell.SetValue("", Verb);
        }

        // Win+E: Explorer's "launch folder window" handler, replaced for this user
        using (var winE = Registry.CurrentUser.CreateSubKey(WinEVerb + @"\command"))
        {
            if (backup.GetValue("WinE") == null)
            {
                // a handler of another program (or an older value of ours) is kept, so Disable can put it back
                string? old = winE.GetValue("") as string;
                if (old == null || old.Contains("Fonzieplorer", StringComparison.OrdinalIgnoreCase)) backup.SetValue("WinE", "created");
                else
                {
                    backup.SetValue("WinE", "existing");
                    backup.SetValue("WinECommand", old);
                    backup.SetValue("WinEDelegate", winE.GetValue("DelegateExecute") as string ?? None);
                }
            }
            winE.SetValue("", $"\"{exePath}\"");
            winE.SetValue("DelegateExecute", "");
        }
        Notify();
    }

    /// <summary>Puts everything back as it was. Safe to call when nothing was changed.</summary>
    public static void Disable()
    {
        using var backup = Registry.CurrentUser.OpenSubKey(BackupPath);
        foreach (string t in Targets)
        {
            using var shell = Registry.CurrentUser.OpenSubKey(Shell(t), true);
            if (shell == null) continue;
            shell.DeleteSubKeyTree(Verb, false);
            if (string.Equals(shell.GetValue("") as string, Verb, StringComparison.OrdinalIgnoreCase))
            {
                string? original = backup?.GetValue(t) as string;
                if (original == null || original == None) shell.DeleteValue("", false);
                else shell.SetValue("", original);
            }
            DeleteIfEmpty($@"{ClassesPath}\{t}\shell");
            DeleteIfEmpty($@"{ClassesPath}\{t}");
        }

        // Win+E: only touch it when it is ours; a handler that was there before comes back
        bool ours;
        using (var winE = Registry.CurrentUser.OpenSubKey(WinEVerb + @"\command"))
            ours = winE?.GetValue("") is string s && s.Contains("Fonzieplorer", StringComparison.OrdinalIgnoreCase);
        if (ours)
        {
            if (backup?.GetValue("WinE") as string == "existing" && backup.GetValue("WinECommand") is string oldCmd)
            {
                using var winE = Registry.CurrentUser.OpenSubKey(WinEVerb + @"\command", true)!;
                winE.SetValue("", oldCmd);
                if (backup.GetValue("WinEDelegate") is string del && del != None) winE.SetValue("DelegateExecute", del);
                else winE.DeleteValue("DelegateExecute", false);
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(WinEVerb, false);
                foreach (string p in new[] { $@"{ClassesPath}\CLSID\{WinEClsid}\shell", $@"{ClassesPath}\CLSID\{WinEClsid}", $@"{ClassesPath}\CLSID" }) DeleteIfEmpty(p);
            }
        }

        backup?.Close();
        Registry.CurrentUser.DeleteSubKeyTree(BackupPath, false);
        DeleteIfEmpty(@"Software\Fonzieplorer");
        Notify();
    }

    private static void DeleteIfEmpty(string path)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(path);
            if (k == null || k.SubKeyCount > 0 || k.ValueCount > 0) return;
            k.Close();
            Registry.CurrentUser.DeleteSubKey(path, false);
        }
        catch { }
    }

    private static void Notify()
    {
        try { SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
    }

    /// <summary>The folder that Windows passes as "%1": a drive root arrives as D:" (the backslash eats the closing quote).</summary>
    public static string NormalizeStartPath(string arg)
    {
        string p = arg.Trim().Trim('"');
        if (p.Length == 2 && p[1] == ':') p += "\\";
        return p;
    }
}
