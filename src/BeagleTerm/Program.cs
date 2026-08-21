using BeagleTerm.App;

namespace BeagleTerm;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // FIRST, before Photino, the WebView, or any message pump: take this process's console and
        // hide it. Creating a local PTY allocates one in-process, and in a shell-launched GUI that
        // allocation produces a briefly visible console window. See HiddenConsole.
        if (OperatingSystem.IsWindows())
            HiddenConsole.ClaimHidden();

        try
        {
            Run(args);
        }
        catch (Exception ex)
        {
            var crashLog = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "beagle-term", "crash.log");
            Directory.CreateDirectory(Path.GetDirectoryName(crashLog)!);
            File.WriteAllText(crashLog, $"{DateTime.UtcNow:O}\n{ex}");

            // On Windows WinExe there's no console — write to stderr as best-effort
            Console.Error.WriteLine($"BeagleTerm crashed: {ex.Message}");
            Console.Error.WriteLine($"Full log: {crashLog}");
            Environment.Exit(1);
        }
    }

    private static void Run(string[] args)
    {
        // PowerShell SDK's PSSnapInReader resolves PSHOME via registry/assembly location.
        // When hosted outside pwsh.exe, this fails. Point it at our app directory
        // where System.Management.Automation.dll and modules live.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PSHOME")))
        {
            Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);
        }

        if (HasFlag(args, "--dev-server"))
        {
            var port = GetIntArg(args, "--port") ?? 5280;
            using var server = new DevServer(port);
            using var cts = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            server.RunAsync(cts.Token).GetAwaiter().GetResult();
        }
        else
        {
            var devUrl = GetStringArg(args, "--dev-url");
            using var host = new AppHost(devUrl);
            host.Run();

            // Best-effort cleanup with a hard timeout — don't let
            // hung runspaces / SSH connections keep the process alive.
            var cleanupDone = new ManualResetEventSlim();
            var cleanupThread = new Thread(() =>
            {
                try { host.Dispose(); } catch { /* best-effort */ }
                cleanupDone.Set();
            }) { IsBackground = true };
            cleanupThread.Start();

            if (!cleanupDone.Wait(TimeSpan.FromSeconds(3)))
            {
                DiagnosticLog.Log("Shutdown cleanup timed out after 3s — force exiting");
            }
            Environment.Exit(0);
        }
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Contains(flag);
    }

    private static string? GetStringArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static int? GetIntArg(string[] args, string name)
    {
        var value = GetStringArg(args, name);
        return value != null && int.TryParse(value, out var result) ? result : null;
    }
}
