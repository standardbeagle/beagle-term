namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// The adopter's process-level steps around its daemon's start (<c>--daemon --adopt &lt;socket&gt;</c>,
/// <c>--local --adopt &lt;socket&gt;</c>): take the handover before binding, adopt after binding, and
/// on any failure tell the donor to carry on — releasing, never ending, what it was handed.
/// </summary>
internal sealed class LiveUpgradeLaunch : IDisposable
{
    private readonly LiveUpgradeAdopter _adopter;
    private readonly AdoptionPackage _package;

    private LiveUpgradeLaunch(LiveUpgradeAdopter adopter, AdoptionPackage package)
    {
        _adopter = adopter;
        _package = package;
    }

    /// <summary>The value after <c>--adopt</c> (a socket path, or <c>pipe:&lt;name&gt;</c>), or null.</summary>
    internal static string? SocketArg(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "--adopt") return args[i + 1];
        return null;
    }

    /// <summary>True when this daemon was started to adopt (it must not sweep the PTY host's sessions: they are being handed to it).</summary>
    internal static bool IsAdopting(IReadOnlyList<string> args) => SocketArg(args) is not null;

    /// <summary>Takes the handover when <c>--adopt</c> was given; null when it was not. Throws when it failed (the donor carries on).</summary>
    internal static async Task<LiveUpgradeLaunch?> ReceiveIfAskedAsync(IReadOnlyList<string> args)
    {
        if (SocketArg(args) is not { } socket) return null;
        ServerLog.Log($"live-upgrade: adopting from {socket}");
        // The handover socket is made beside the donor's own (SessionServer.UpgradeCoreAsync).
        if (Path.IsPathRooted(socket) && BeagleTerm.Utilities.SocketPathBuilder.StayWithDonor(Path.GetDirectoryName(socket)))
            ServerLog.Log("live-upgrade: serving where the donor did, under the directory name of an earlier build");
        var (adopter, package) = await LiveUpgradeAdopter.ReceiveAsync(socket, CancellationToken.None).ConfigureAwait(false);
        ServerLog.Log($"live-upgrade: received {package.Manifest.Processes.Count} terminal(s), {package.Manifest.Sessions.Count} session(s), {package.Manifest.Pipes?.Count ?? 0} pipes process(es) from pid {package.Manifest.DonorPid}");
        return new LiveUpgradeLaunch(adopter, package);
    }

    /// <summary>The daemon is made and not started yet.</summary>
    internal void Expect(SessionServer server) => server.ExpectHandover(_package.Manifest);

    /// <summary>The daemon is bound: adopt everything and tell the donor it may go.</summary>
    internal async Task CompleteAsync(SessionServer server)
    {
        server.AdoptHandover(_package);
        server.HandoverAdopted();
        using var cts = new CancellationTokenSource(LiveUpgradeAdopter.StepTimeout);
        try
        {
            if (LiveUpgradeFaults.Is("adopter-word-lost")) throw new IOException("injected: 'serving' lost");
            await _adopter.ServingAsync(SessionServer.InstanceId, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // We serve every terminal now; a donor that missed this times out and exits WITHOUT reclaiming
            // (its endpoint is ours) — see SessionServer.UpgradeCoreAsync. Logged, not fatal.
            ServerLog.Log($"live-upgrade: 'serving' did not reach the donor: {ex.GetType().Name}");
        }
        // The donor has let go: a failure from here on must not end this server, which would end every terminal.
        try { server.GoOnWithWhatWasTakenOver(); }
        catch (Exception ex) { ServerLog.Log($"live-upgrade: what waited for this server did not go on: {ex.GetType().Name}: {ex.Message}"); }
        ServerLog.Log("live-upgrade: serving");
    }

    /// <summary>The daemon could not start: the donor reclaims its endpoint and keeps every terminal.</summary>
    internal async Task AbortAsync(string reason)
    {
        ServerLog.Log($"live-upgrade: aborting adoption: {reason}");
        try { await _adopter.FailAsync(reason).ConfigureAwait(false); } catch { }
    }

    public void Dispose()
    {
        _package.Dispose();
        _adopter.Dispose();
    }
}
