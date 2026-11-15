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
        return PtyProvider.SpawnAsync(options, ct);
    }
}
