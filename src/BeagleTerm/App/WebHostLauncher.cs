using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BeagleTerm.App;

/// <summary>
/// <c>BeagleTerm --serve</c>: finds the optional web host add-on (<c>beagle-web</c>, src/BeagleTerm.Web) and runs
/// it with the same arguments. The add-on is a separate executable because it alone needs the ASP.NET Core
/// runtime; this app never loads it, so when the add-on or that runtime is missing, <c>--serve</c> says so
/// plainly and the desktop window is unaffected. <c>beaglectl web</c> applies the same rules (tools/beaglectl/web.go).
/// </summary>
internal static class WebHostLauncher
{
    public const string Name = "beagle-web";

    /// <summary>
    /// What the .NET host exits with when a framework the app needs is not installed
    /// (<c>FrameworkMissingFailure</c>, 0x80008096). Unix keeps the low byte of a process's exit status.
    /// </summary>
    public const int FrameworkMissingWindows = unchecked((int)0x80008096);
    public const int FrameworkMissingUnix = 0x96;

    private static readonly string[] DevConfigs = ["Debug", "Release"];

    /// <summary>How to start the add-on: an apphost, or <c>dotnet beagle-web.dll</c>.</summary>
    internal readonly record struct Target(string FileName, string? Dll);

    /// <summary>
    /// The add-on to run, or null. The dev tree's own build output first (the add-on is not copied beside the
    /// app in a dev build, and running it from another project's directory mixes assembly sets — the reason
    /// LocalSessionBridge probes the same way), then beside the app, where packages put it.
    /// </summary>
    internal static Target? Locate(string baseDirectory, Func<string, bool> fileExists, bool windows)
    {
        var dirs = new List<string>();
        var devBin = Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", "BeagleTerm.Web", "bin"));
        dirs.AddRange(DevConfigs.Select(c => Path.Combine(devBin, c, "net10.0")));
        dirs.Add(baseDirectory);
        foreach (var dir in dirs)
        {
            var apphost = Path.Combine(dir, windows ? Name + ".exe" : Name);
            if (fileExists(apphost)) return new Target(apphost, null);
            var dll = Path.Combine(dir, Name + ".dll");
            if (fileExists(dll)) return new Target("dotnet", dll);
        }
        return null;
    }

    /// <summary>The message for a missing add-on.</summary>
    public const string NotInstalled =
        "The web host add-on (beagle-web) is not installed beside BeagleTerm. It is optional: the desktop app does not need it.";

    /// <summary>A plain explanation of the add-on's exit code, or null when it needs none.</summary>
    internal static string? Explain(int exitCode) => exitCode switch
    {
        0 => null,
        2 => "A web host is already running for this instance (beaglectl web status).",
        FrameworkMissingWindows or FrameworkMissingUnix =>
            "The web host add-on needs the ASP.NET Core runtime (Microsoft.AspNetCore.App 10), which is not installed. " +
            "Install it to use remote access; the desktop app does not need it.",
        _ => $"The web host add-on stopped with exit code {exitCode}.",
    };

    /// <summary>
    /// The add-on's command line: the app's own arguments, and <c>--wwwroot</c> pointing at this app's
    /// frontend when the caller did not name one (in a dev tree the add-on's directory has none).
    /// </summary>
    internal static List<string> Arguments(IReadOnlyList<string> args, string baseDirectory)
    {
        var list = args.Where(a => a != "--serve").ToList();
        if (!list.Contains("--wwwroot"))
        {
            list.Add("--wwwroot");
            list.Add(Path.Combine(baseDirectory, "wwwroot"));
        }
        return list;
    }

    private const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    /// <summary>Runs the add-on in the foreground and returns the exit code for this process.</summary>
    public static int Run(string[] args)
    {
        var baseDirectory = AppContext.BaseDirectory;
        if (Locate(baseDirectory, File.Exists, OperatingSystem.IsWindows()) is not { } target)
        {
            Console.Error.WriteLine(NotInstalled);
            DiagnosticLog.Log("[WebHostLauncher] --serve: beagle-web not found");
            return 1;
        }

        var psi = new ProcessStartInfo(target.FileName) { UseShellExecute = false };
        if (target.Dll is { } dll) psi.ArgumentList.Add(dll);
        foreach (var a in Arguments(args, baseDirectory)) psi.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(psi)!;
            // A stop aimed at this process is the add-on's to act on: passed on as SIGTERM, so it releases its
            // lock and removes web.json, and never left running behind a launcher that has gone.
            PosixSignalRegistration[] forwards = OperatingSystem.IsWindows() ? [] : new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }
                .Select(signal => PosixSignalRegistration.Create(signal, ctx =>
                {
                    ctx.Cancel = true;
                    try { _ = Kill(process.Id, SigTerm); } catch (Exception) { /* it has gone already */ }
                })).ToArray();
            try
            {
                process.WaitForExit();
            }
            finally
            {
                foreach (var f in forwards) f.Dispose();
            }
            // The add-on states its own refusals (lock held, bad argument); a missing ASP.NET Core runtime is
            // the .NET host's, which does not say it in these words.
            if (process.ExitCode is FrameworkMissingWindows or FrameworkMissingUnix)
                Console.Error.WriteLine(Explain(process.ExitCode));
            if (process.ExitCode != 0)
                DiagnosticLog.Log($"[WebHostLauncher] beagle-web exited {process.ExitCode}");
            return process.ExitCode == 0 ? 0 : 1;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // `dotnet` itself is not on PATH (a dll-only add-on), or the apphost could not be executed.
            Console.Error.WriteLine("The web host add-on could not be started: " + target.FileName + " did not run.");
            return 1;
        }
    }
}
