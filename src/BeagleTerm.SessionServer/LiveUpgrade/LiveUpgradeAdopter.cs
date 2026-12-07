using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// Test seam for the failure-injection tests: <c>BEAGLE_HANDOVER_FAIL_AT=&lt;point&gt;</c> makes the named
/// step throw. Read per call, so a test sets it around one upgrade. Points: <c>donor-after-ready</c>,
/// <c>adopter-after-fds</c>, <c>adopter-after-released</c>.
/// </summary>
internal static class LiveUpgradeFaults
{
    internal const string EnvVar = "BEAGLE_HANDOVER_FAIL_AT";

    /// <summary>An in-process override for tests that must not touch the environment (wins over the variable).</summary>
    internal static string? Override { get; set; }

    internal static bool Is(string point) =>
        string.Equals(Override ?? Environment.GetEnvironmentVariable(EnvVar), point, StringComparison.Ordinal);
}

/// <summary>
/// What an adopter received: the manifest, and one connection per handed terminal built over the
/// passed descriptors. Until <see cref="MarkAdopted"/>, disposing it RELEASES every descriptor without
/// signalling anything — the donor still owns the terminals, and a failed adopter must not end them.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class AdoptionPackage : IDisposable
{
    private readonly Dictionary<int, AdoptedPtyConnection> _byMaster;
    private readonly int[] _extra;
    private bool _adopted;

    internal AdoptionPackage(HandoverManifest manifest, Dictionary<int, AdoptedPtyConnection> byMaster, int[] extra)
    {
        Manifest = manifest;
        _byMaster = byMaster;
        _extra = extra;
    }

    public HandoverManifest Manifest { get; }

    public IReadOnlyCollection<AdoptedPtyConnection> Connections => _byMaster.Values;

    public AdoptedPtyConnection Connection(int masterIndex) => _byMaster[masterIndex];

    public void MarkAdopted() => _adopted = true;

    public void Dispose()
    {
        foreach (var fd in _extra) UnixHandles.close(fd);
        if (_adopted) return;
        foreach (var c in _byMaster.Values) c.Release();
    }
}

/// <summary>
/// The adopter's side of docs/design/live-upgrade.md §5.2, up to the point where the daemon binds
/// the socket: <see cref="ReceiveAsync"/> connects, offers the formats it reads, takes the manifest
/// and the descriptors, answers <c>ready</c> and waits for <c>released</c>. The caller then starts
/// its <see cref="SessionServer"/>, calls <see cref="SessionServer.AdoptHandover"/> and finishes with
/// <see cref="ServingAsync"/> — or <see cref="FailAsync"/>, which leaves the donor carrying on.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LiveUpgradeAdopter : IDisposable
{
    private readonly HandoverChannel _channel;

    private LiveUpgradeAdopter(HandoverChannel channel) => _channel = channel;

    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    public static async Task<(LiveUpgradeAdopter Adopter, AdoptionPackage Package)> ReceiveAsync(string socketPath, CancellationToken ct)
    {
        var socket = HandoverChannel.NewSocket();
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var channel = new HandoverChannel(socket);
        var adopter = new LiveUpgradeAdopter(channel);
        AdoptionPackage? package = null;
        try
        {
            var cred = UnixHandles.PeerCredentials(channel.Fd);
            if (cred is not { } c || c.Uid != UnixHandles.getuid())
                throw new HandoverRefusedException("the handover socket belongs to another user");

            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(StepTimeout);
            await channel.SendAsync("hello", new { format = HandoverManifest.ReadableFormats, pid = Environment.ProcessId }, step.Token).ConfigureAwait(false);
            var doc = await channel.ExpectAsync("manifest", step.Token).ConfigureAwait(false);
            var manifest = doc.Deserialize<HandoverManifest>(HandoverManifest.Json)
                ?? throw new InvalidDataException("empty manifest");
            if (!HandoverManifest.ReadableFormats.Contains(manifest.FormatVersion))
                throw new HandoverRefusedException($"manifest format {manifest.FormatVersion} is not one this build reads");

            var fds = manifest.FdCount > 0 ? channel.ReceiveFds(manifest.FdCount) : [];
            package = Build(manifest, fds);
            if (LiveUpgradeFaults.Is("adopter-after-fds")) throw new IOException("injected: adopter failure after the descriptors");

            await channel.SendAsync("ready", null, step.Token).ConfigureAwait(false);
            using var released = CancellationTokenSource.CreateLinkedTokenSource(ct);
            released.CancelAfter(StepTimeout);
            await channel.ExpectAsync("released", released.Token).ConfigureAwait(false);
            if (LiveUpgradeFaults.Is("adopter-after-released")) throw new IOException("injected: adopter failure after the endpoint was released");
            return (adopter, package);
        }
        catch (Exception ex)
        {
            try { await adopter.FailAsync(ex is HandoverRefusedException ? ex.Message : "the successor could not adopt").ConfigureAwait(false); } catch { }
            package?.Dispose();
            adopter.Dispose();
            throw;
        }
    }

    /// <summary>Builds the connections. Every descriptor ends up owned by exactly one of them, or closed.</summary>
    private static AdoptionPackage Build(HandoverManifest manifest, int[] fds)
    {
        var claimed = new HashSet<int>();
        var owned = new HashSet<int>();
        var byMaster = new Dictionary<int, AdoptedPtyConnection>();
        try
        {
            void Add(int master, int pidfd, int pid, int? exitCode)
            {
                if (master < 0 || master >= fds.Length || !claimed.Add(master)) throw new InvalidDataException("bad master index in the manifest");
                if (pidfd >= fds.Length || pidfd >= 0 && !claimed.Add(pidfd)) throw new InvalidDataException("bad pidfd index in the manifest");
                byMaster[master] = new AdoptedPtyConnection(fds[master], pidfd >= 0 ? fds[pidfd] : -1, pid, exitCode);
                owned.Add(master);
                if (pidfd >= 0) owned.Add(pidfd);
            }
            foreach (var p in manifest.Processes) Add(p.MasterFd, p.Pidfd, p.Pid, p.ExitCode);
            foreach (var s in manifest.Sessions) Add(s.MasterFd, s.Pidfd, s.Pid, s.ExitCode);
        }
        catch
        {
            foreach (var c in byMaster.Values) c.Release();
            for (var i = 0; i < fds.Length; i++) if (!owned.Contains(i)) UnixHandles.close(fds[i]);
            throw;
        }
        var extra = Enumerable.Range(0, fds.Length).Where(i => !owned.Contains(i)).Select(i => fds[i]).ToArray();
        return new AdoptionPackage(manifest, byMaster, extra);
    }

    /// <summary>The successor is bound and has adopted every terminal: the donor may let go.</summary>
    public Task ServingAsync(string instanceId, CancellationToken ct) =>
        _channel.SendAsync("serving", new { pid = Environment.ProcessId, instanceId }, ct);

    /// <summary>Tells the donor to carry on (best effort: a donor that already gave up sees the socket close).</summary>
    public async Task FailAsync(string reason)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _channel.SendAsync("fail", new { reason }, cts.Token).ConfigureAwait(false);
    }

    /// <summary>Waits until <paramref name="pid"/> has exited (or the bound runs out).</summary>
    internal static async Task WaitForExitAsync(int pid, TimeSpan bound)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(bound);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (ArgumentException) { /* already gone */ }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { }
    }

    public void Dispose() => _channel.Dispose();
}
