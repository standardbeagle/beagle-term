using System.Runtime.Versioning;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// The adopter's process-level steps around its daemon's start (<c>--daemon --adopt &lt;socket&gt;</c>,
/// <c>--local --adopt &lt;socket&gt;</c>): take the handover before binding, adopt after binding, and
/// on any failure tell the donor to carry on — releasing, never ending, what it was handed.
/// </summary>
internal sealed class LiveUpgradeLaunch : IDisposable
{
    private readonly object _adopter;
    private readonly object _package;

    private LiveUpgradeLaunch(object adopter, object package)
    {
        _adopter = adopter;
        _package = package;
    }

    /// <summary>The socket path after <c>--adopt</c>, or null.</summary>
    internal static string? SocketArg(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "--adopt") return args[i + 1];
        return null;
    }

    /// <summary>Takes the handover when <c>--adopt</c> was given; null when it was not. Throws when it failed (the donor carries on).</summary>
    internal static async Task<LiveUpgradeLaunch?> ReceiveIfAskedAsync(IReadOnlyList<string> args)
    {
        if (SocketArg(args) is not { } socket) return null;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("a live upgrade is Linux-only in this build");
        return await ReceiveLinuxAsync(socket).ConfigureAwait(false);
    }

    [SupportedOSPlatform("linux")]
    private static async Task<LiveUpgradeLaunch> ReceiveLinuxAsync(string socket)
    {
        ServerLog.Log($"live-upgrade: adopting from {socket}");
        var (adopter, package) = await LiveUpgradeAdopter.ReceiveAsync(socket, CancellationToken.None).ConfigureAwait(false);
        ServerLog.Log($"live-upgrade: received {package.Manifest.Processes.Count} terminal(s), {package.Manifest.Sessions.Count} session(s) from pid {package.Manifest.DonorPid}");
        return new LiveUpgradeLaunch(adopter, package);
    }

    /// <summary>The daemon is bound: adopt everything and tell the donor it may go.</summary>
    internal async Task CompleteAsync(SessionServer server)
    {
        if (!OperatingSystem.IsLinux()) return;
        var adopter = (LiveUpgradeAdopter)_adopter;
        var package = (AdoptionPackage)_package;
        server.AdoptHandover(package);
        using var cts = new CancellationTokenSource(LiveUpgradeAdopter.StepTimeout);
        try { await adopter.ServingAsync(SessionServer.InstanceId, cts.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            // We serve every terminal now; a donor that missed this times out and exits WITHOUT reclaiming
            // (its endpoint is ours) — see SessionServer.UpgradeCoreAsync. Logged, not fatal.
            ServerLog.Log($"live-upgrade: 'serving' did not reach the donor: {ex.GetType().Name}");
        }
        ServerLog.Log("live-upgrade: serving");
    }

    /// <summary>The daemon could not start: the donor reclaims its endpoint and keeps every terminal.</summary>
    internal async Task AbortAsync(string reason)
    {
        if (!OperatingSystem.IsLinux()) return;
        ServerLog.Log($"live-upgrade: aborting adoption: {reason}");
        try { await ((LiveUpgradeAdopter)_adopter).FailAsync(reason).ConfigureAwait(false); } catch { }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsLinux()) return;
        ((AdoptionPackage)_package).Dispose();
        ((LiveUpgradeAdopter)_adopter).Dispose();
    }
}
