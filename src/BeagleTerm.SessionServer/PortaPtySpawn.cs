using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's one real PTY spawn. Both spawn seams (<see cref="SessionManagerInstance.SpawnPtyAsync"/>,
/// <see cref="SessionRpcHandler.SpawnPtyAsync"/>) default to it, so a test that replaces a seam still
/// sees the argv it was given, and only the spawn itself writes it as a Windows command line
/// (<see cref="WindowsCommandLine.ForPortaPty"/>: Porta.Pty's own joining split and merged arguments),
/// and only the spawn decides the Unix I/O mode (<see cref="PtyAsyncIo"/>).
/// </summary>
/// <remarks>
/// What this no longer has to do, since Porta.Pty 2.x: close the master on dispose (2.0 closes it;
/// 1.0.7 never did, so every ended terminal leaked a <c>/dev/ptmx</c>), mark it close-on-exec (the
/// native spawn does it under its spawn lock), or turn on <c>OPOST|ONLCR</c> on Linux (2.2.2 opens the
/// PTY with them, as macOS always had). <c>PtyMasterLeakTests</c> and <c>PortaPtySpawnTests</c> hold
/// Porta to each of those.
/// </remarks>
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
        if (!OperatingSystem.IsWindows()) options.UseAsyncIo = PtyAsyncIo.Enabled;
        return PtyProvider.SpawnAsync(options, ct);
    }
}
