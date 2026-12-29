using BeagleTerm.PtyHost;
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
    public static async Task<IPtyConnection> SpawnAsync(PtyOptions options, CancellationToken ct)
    {
        if (!options.VerbatimCommandLine)
        {
            var (commandLine, verbatim) = WindowsCommandLine.ForPortaPty(options.CommandLine, OperatingSystem.IsWindows());
            options.CommandLine = commandLine;
            options.VerbatimCommandLine = verbatim;
        }
        // The PTY host, when this daemon uses one (docs/design/live-upgrade.md §10): the terminal then
        // outlives this process. Anything the host cannot do is done here instead — a refused spawn
        // is retried directly, so a missing program fails with Porta's own exception, as before, unless Windows blocked it. A host that was asked and did
        // not answer may have started it, so that is passed on (PtyHostSpawnUnsureException) and nothing is started here.
        if (PtyHost.PtyHostRouting.TakesTerminals && await PtyHost.PtyHostRouting.GetAsync(ct).ConfigureAwait(false) is { } host)
        {
            try { return await host.SpawnAsync(options, ct).ConfigureAwait(false); }
            catch (PtyHost.PtyHostRequestException ex) when (ProgramBlockedException.From(options.App, ex) is { } blocked) { throw blocked; }
            catch (Exception ex) when (ex is PtyHost.PtyHostRequestException or PtyHost.PtyHostNotAskedException)
            {
                ServerLog.Log($"ptyhost: spawn of {Path.GetFileName(options.App)} not taken by the host ({ex.GetType().Name}); spawning directly");
            }
        }
        if (!OperatingSystem.IsWindows()) options.UseAsyncIo = PtyAsyncIo.Enabled;
        try { return await PtyWinsize.SpawnAsync(options, ct).ConfigureAwait(false); }
        // Its message quotes the whole command line, and every caller logs what it catches.
        catch (Exception ex) when (CommandLog.StartFault(options.App, options.CommandLine, ex) is { } fault) { throw fault; }
    }
}
