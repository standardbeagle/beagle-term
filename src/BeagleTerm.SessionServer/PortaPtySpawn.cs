using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's one real PTY spawn. Both spawn seams (<see cref="SessionManagerInstance.SpawnPtyAsync"/>,
/// <see cref="SessionRpcHandler.SpawnPtyAsync"/>) default to it, so a test that replaces a seam still
/// sees the argv it was given, and only the spawn itself writes it as a Windows command line
/// (<see cref="WindowsCommandLine.ForPortaPty"/>: Porta.Pty's own joining split and merged arguments).
/// </summary>
internal static class PortaPtySpawn
{
    public static Task<IPtyConnection> SpawnAsync(PtyOptions options, CancellationToken ct)
    {
        if (!options.VerbatimCommandLine)
        {
            var (commandLine, verbatim) = WindowsCommandLine.ForPortaPty(options.CommandLine, OperatingSystem.IsWindows());
            options.CommandLine = commandLine;
            options.VerbatimCommandLine = verbatim;
        }
        if (OperatingSystem.IsLinux()) WithOutputProcessing(options);
        return PtyProvider.SpawnAsync(options, ct);
    }

    /// <summary>
    /// The script that turns the terminal's output processing on and becomes the program. <c>$0</c> is the program,
    /// so it keeps its pid and its argv[0] as given; stty's complaint, should a host lack it, is not the program's.
    /// </summary>
    internal const string OutputProcessingScript = "stty opost onlcr 2>/dev/null; exec \"$0\" \"$@\"";

    /// <summary>
    /// Porta.Pty 1.0.7 opens a Linux PTY with NO output processing (<c>c_oflag = 0</c>; its macOS path sets
    /// <c>OPOST|ONLCR</c>), so a program's <c>\n</c> reached the screen as a bare line feed: the cursor went down and
    /// stayed in its column, and every line of a plain program's output began where the last one ended (`devkey list`
    /// drew a staircase). The terminal in the window treats a bare LF as exactly that, on purpose - ConPTY relies on
    /// it - so the translation every Unix terminal gets from its line discipline has to happen here, before the
    /// program runs: the termios is fixed inside the spawn, and setting it on the master afterwards would race the
    /// program's first write. A program that wants raw output still turns it off itself, as everywhere else.
    /// </summary>
    internal static void WithOutputProcessing(PtyOptions options)
    {
        var app = options.App;
        if (string.IsNullOrEmpty(app)) return;
        options.CommandLine = ["-c", OutputProcessingScript, app, .. options.CommandLine];
        options.App = "/bin/sh";
    }
}
