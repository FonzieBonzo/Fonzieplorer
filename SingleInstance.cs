using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Fonzieplorer;

/// <summary>
/// When Windows opens a folder in Fonzieplorer (default file explorer), a second program is started with the folder as argument.
/// If Fonzieplorer is already running, that folder opens as a new tab there instead of in yet another window: the new process
/// hands the path over through a named pipe (this user only) and quits at once.
/// </summary>
internal static class SingleInstance
{
    private static string PipeName => "Fonzieplorer.Open." + Environment.UserName;

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Gives the running program the path; false when none answers (then this process just starts normally).</summary>
    public static bool TryForward(string path)
    {
        try
        {
            AllowSetForegroundWindow(-1);   // ASFW_ANY: the running window may come to the front
            using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            c.Connect(500);
            var bytes = Encoding.UTF8.GetBytes(path);
            c.Write(bytes, 0, bytes.Length);
            c.Flush();
            return true;
        }
        catch { return false; }
    }

    /// <summary>The first program listens; <paramref name="onPath"/> is called (on a background thread) with every path received.</summary>
    public static void StartServer(Action<string> onPath)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var s = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    await s.WaitForConnectionAsync();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var buf = new byte[8192];
                    int total = 0, n;
                    while (total < buf.Length && (n = await s.ReadAsync(buf.AsMemory(total), cts.Token)) > 0) total += n;
                    string path = Encoding.UTF8.GetString(buf, 0, total).Trim();
                    if (path.Length > 0) onPath(path);
                }
                catch (IOException) { await Task.Delay(200); }
                catch (OperationCanceledException) { }
                catch { await Task.Delay(1000); }
            }
        });
    }
}
