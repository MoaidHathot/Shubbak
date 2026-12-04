using System.Diagnostics;

namespace Shubbak.TestWindow;

/// <summary>A shell that stays alive while its child reports its own PID and sleeps.</summary>
public static class WorkerTree
{
    private const string Shell = "cmd.exe";

    // cmd /s strips the outer quotes; the inner pair belongs to the executable path.
    private static string Arguments
    {
        get
        {
            string leaf = Path.Combine(AppContext.BaseDirectory, "Shubbak.TestWindow.exe");
            if (!File.Exists(leaf)) throw new FileNotFoundException("Missing worker test apphost.", leaf);
            return $"/d /s /c \"\"{leaf}\" --worker-leaf\"";
        }
    }

    public static string CommandLine => $"{Shell} {Arguments}";

    public static ProcessStartInfo StartInfo() => new(Shell, Arguments)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
    };
}
