using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace Fonzieplorer;

/// <summary>Friendly error messages, with an offer to retry in an administrator window when access is denied.</summary>
internal static class ErrorHelper
{
    private static Window? Owner => Application.Current.MainWindow;

    public static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
        (ex is IOException io && (io.HResult & 0xFFFF) == 5);

    public static void Show(Window? owner, string what, Exception ex, string? elevateFolder = null)
    {
        if (IsAccessDenied(ex)) { ShowDenied(owner, what, elevateFolder); return; }
        MessageBox.Show(owner ?? Owner, $"{what}\n\n{ex.Message}", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public static void ShowDenied(Window? owner, string what, string? elevateFolder)
    {
        string msg = $"{what}\n\nAccess was denied. You may need administrator rights for this.";
        if (string.IsNullOrEmpty(elevateFolder) || !Directory.Exists(elevateFolder))
        {
            MessageBox.Show(owner ?? Owner, msg, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var r = MessageBox.Show(owner ?? Owner, msg + "\n\nOpen this folder in an administrator window?", "Fonzieplorer",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r == MessageBoxResult.Yes) RunElevated(elevateFolder);
    }

    /// <summary>If the last shell file operation failed, tell the user why (cancel is not an error).</summary>
    public static void ReportFileOperation(Window? owner, string what, string? folder)
    {
        string? failure = FileOps.LastFailure;
        if (failure == null) return;
        if (FileOps.LastDenied) ShowDenied(owner, what, folder);
        else MessageBox.Show(owner ?? Owner, $"{what}\n\n{failure}", "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        FileOps.LastFailure = null;
    }

    public static void RunElevated(string folder)
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            Process.Start(new ProcessStartInfo(exe, $"--tab \"{folder}\"") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { /* UAC cancelled */ }
        catch (Exception ex)
        {
            MessageBox.Show(Owner, ex.Message, "Fonzieplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
