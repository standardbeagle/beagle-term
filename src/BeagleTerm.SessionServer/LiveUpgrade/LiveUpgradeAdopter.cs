using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// Test seam for the failure-injection tests: <c>BEAGLE_HANDOVER_FAIL_AT=&lt;point&gt;</c> makes the named
/// step throw. Read per call, so a test sets it around one upgrade. Points: <c>donor-after-ready</c>,
/// <c>adopter-after-fds</c>, <c>adopter-after-released</c>; <c>adopter-before-remote-managers</c> and
/// <c>adopter-before-mixed-terminals</c> say hello as an older build does.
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
/// What an adopter received: the manifest, and one connection per handed terminal — over the passed
/// descriptors (Linux) or attached in the PTY host (§10). Until <see cref="MarkAdopted"/>, disposing it
/// RELEASES every connection without signalling anything — the donor still owns the terminals, and a
/// failed adopter must not end them.
/// </summary>
internal sealed class AdoptionPackage : IDisposable
{
    private readonly Porta.Pty.IPtyConnection[] _processes;
    private readonly Porta.Pty.IPtyConnection[] _sessions;
    private readonly Porta.Pty.IPtyConnection[] _pipes;
    private readonly int[] _extra;
    private bool _adopted;

    internal AdoptionPackage(HandoverManifest manifest, Porta.Pty.IPtyConnection[] processes, Porta.Pty.IPtyConnection[] sessions, int[] extra,
        Porta.Pty.IPtyConnection[]? pipes = null)
    {
        Manifest = manifest;
        _processes = processes;
        _sessions = sessions;
        _pipes = pipes ?? [];
        _extra = extra;
    }

    public HandoverManifest Manifest { get; }

    /// <summary>The processes a crashed server left whose program had ended before this server took them over.</summary>
    internal IReadOnlySet<string> Ended { get; init; } = new HashSet<string>();

    public IEnumerable<Porta.Pty.IPtyConnection> Connections => _processes.Concat(_sessions).Concat(_pipes);

    /// <summary>The connection of <c>Manifest.Processes[index]</c>.</summary>
    public Porta.Pty.IPtyConnection ProcessConnection(int index) => _processes[index];

    /// <summary>
    /// Output that came after <c>Manifest.Processes[index]</c>'s screen and that its last server had already been sent:
    /// a crash recovery's (<see cref="SessionServer.RecoverFromCrashAsync"/>). Null for a handover, whose screens are final.
    /// </summary>
    internal IReadOnlyList<ReplayPiece>[]? Replays { get; init; }

    /// <summary>The connection of <c>Manifest.Pipes[index]</c>.</summary>
    public Porta.Pty.IPtyConnection PipeConnection(int index) => _pipes[index];

    /// <summary>The connection of <c>Manifest.Sessions[index]</c>.</summary>
    public Porta.Pty.IPtyConnection SessionConnection(int index) => _sessions[index];

    public void MarkAdopted() => _adopted = true;

    public void Dispose()
    {
        if (OperatingSystem.IsLinux()) foreach (var fd in _extra) UnixHandles.close(fd);
        if (_adopted) return;
        foreach (var c in Connections) Release(c);
    }

    internal static void Release(Porta.Pty.IPtyConnection connection)
    {
        if (connection is PtyHost.HostPtyConnection host) host.Release();
        else if (OperatingSystem.IsLinux() && connection is AdoptedPtyConnection adopted) adopted.Release();
    }
}

/// <summary>
/// The adopter's side of docs/design/live-upgrade.md §5.2, up to the point where the daemon binds
/// the socket: <see cref="ReceiveAsync"/> connects, offers the formats it reads, takes the manifest
/// (and the descriptors, or attaches the host sessions it names), answers <c>ready</c> and waits for
/// <c>released</c>. The caller then starts its <see cref="SessionServer"/>, calls
/// <see cref="SessionServer.AdoptHandover"/> and finishes with <see cref="ServingAsync"/> — or
/// <see cref="FailAsync"/>, which leaves the donor carrying on.
/// </summary>
internal sealed class LiveUpgradeAdopter : IDisposable
{
    private readonly IHandoverWire _channel;

    private LiveUpgradeAdopter(IHandoverWire channel) => _channel = channel;

    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    /// <summary><paramref name="adopt"/> is the <c>--adopt</c> argument: a socket path (descriptors) or <c>pipe:&lt;name&gt;</c> (PTY host).</summary>
    public static async Task<(LiveUpgradeAdopter Adopter, AdoptionPackage Package)> ReceiveAsync(string adopt, CancellationToken ct)
    {
        IHandoverWire channel;
        if (adopt.StartsWith(HandoverWire.PipePrefix, StringComparison.Ordinal))
            channel = await PipeHandoverWire.ConnectAsync(adopt[HandoverWire.PipePrefix.Length..], ct).ConfigureAwait(false);
        else if (OperatingSystem.IsLinux())
            channel = await ConnectSocketAsync(adopt, ct).ConfigureAwait(false);
        else
            throw new HandoverRefusedException("this platform takes a handover only through the PTY host");

        var adopter = new LiveUpgradeAdopter(channel);
        AdoptionPackage? package = null;
        try
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(StepTimeout);
            await channel.SendAsync("hello", new
            {
                format = HandoverManifest.ReadableFormats,
                features = LiveUpgradeFaults.Is("adopter-before-remote-managers") ? [HandoverManifest.FeaturePipes]
                    : LiveUpgradeFaults.Is("adopter-before-mixed-terminals") ? [HandoverManifest.FeaturePipes, HandoverManifest.FeatureRemoteManagers]
                    : HandoverManifest.ReadableFeatures,
                pid = Environment.ProcessId,
                slots = HandoverManifest.SlotTransfer,
            }, step.Token).ConfigureAwait(false);
            var doc = await channel.ExpectAsync("manifest", step.Token).ConfigureAwait(false);
            var manifest = doc.Deserialize<HandoverManifest>(HandoverManifest.Json)
                ?? throw new InvalidDataException("empty manifest");
            if (!HandoverManifest.ReadableFormats.Contains(manifest.FormatVersion))
                throw new HandoverRefusedException($"manifest format {manifest.FormatVersion} is not one this build reads");

            int[] fds = [];
            if (manifest.FdCount > 0)
            {
                if (!OperatingSystem.IsLinux() || channel is not HandoverChannel withFds)
                    throw new HandoverRefusedException("the manifest carries descriptors this wire cannot");
                fds = withFds.ReceiveFds(manifest.FdCount);
            }
            package = await BuildAsync(manifest, fds, step.Token).ConfigureAwait(false);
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

    [SupportedOSPlatform("linux")]
    private static async Task<IHandoverWire> ConnectSocketAsync(string socketPath, CancellationToken ct)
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
        var cred = UnixHandles.PeerCredentials(channel.Fd);
        if (cred is not { } c || c.Uid != UnixHandles.getuid())
        {
            channel.Dispose();
            throw new HandoverRefusedException("the handover socket belongs to another user");
        }
        return channel;
    }

    /// <summary>
    /// Builds the connections. Every descriptor ends up owned by exactly one of them, or closed; every
    /// host session attached is released again if anything after it fails.
    /// </summary>
    private static async Task<AdoptionPackage> BuildAsync(HandoverManifest manifest, int[] fds, CancellationToken ct)
    {
        var claimed = new HashSet<int>();
        var owned = new HashSet<int>();
        var built = new List<Porta.Pty.IPtyConnection>();
        var clients = new Dictionary<string, PtyHost.PtyHostClient>(StringComparer.Ordinal);
        try
        {
            async Task<Porta.Pty.IPtyConnection> Make(int master, int pidfd, int pid, int? exitCode, HostTerminal? host)
            {
                Porta.Pty.IPtyConnection made;
                if (host is not null)
                {
                    // One connection for all terminals of a program that holds some (the PTY host, a remote connection's holder).
                    if (!clients.TryGetValue(host.Pipe, out var client) || client.IsClosed)
                    {
                        clients[host.Pipe] = client = await PtyHost.PtyHostRouting.ClientForAsync(host.Pipe, ct).ConfigureAwait(false);
                        client.LeavesWithLast = client.Has(RemoteTerminals.RemoteTerminalSource.Feature);
                    }
                    made = await client.AttachAsync(host.Session, host.Offset, pid, ct).ConfigureAwait(false);
                }
                else
                {
                    if (!OperatingSystem.IsLinux()) throw new HandoverRefusedException("a terminal by descriptor cannot be adopted here");
                    if (master < 0 || master >= fds.Length || !claimed.Add(master)) throw new InvalidDataException("bad master index in the manifest");
                    if (pidfd >= fds.Length || pidfd >= 0 && !claimed.Add(pidfd)) throw new InvalidDataException("bad pidfd index in the manifest");
                    made = new AdoptedPtyConnection(fds[master], pidfd >= 0 ? fds[pidfd] : -1, pid, exitCode);
                    owned.Add(master);
                    if (pidfd >= 0) owned.Add(pidfd);
                }
                built.Add(made);
                return made;
            }
            var processes = new Porta.Pty.IPtyConnection[manifest.Processes.Count];
            for (var i = 0; i < processes.Length; i++)
            {
                var p = manifest.Processes[i];
                processes[i] = await Make(p.MasterFd, p.Pidfd, p.Pid, p.ExitCode, p.Host).ConfigureAwait(false);
            }
            var sessions = new Porta.Pty.IPtyConnection[manifest.Sessions.Count];
            for (var i = 0; i < sessions.Length; i++)
            {
                var s = manifest.Sessions[i];
                sessions[i] = await Make(s.MasterFd, s.Pidfd, s.Pid, s.ExitCode, s.Host).ConfigureAwait(false);
            }
            var handedPipes = manifest.Pipes ?? [];
            var pipes = new Porta.Pty.IPtyConnection[handedPipes.Count];
            for (var i = 0; i < pipes.Length; i++)
            {
                var p = handedPipes[i];
                // Pipes move only in the PTY host: a pipes child a daemon spawned itself is a ledger record.
                if (p.Host is null) throw new InvalidDataException("a pipes process in the manifest names no host session");
                pipes[i] = await Make(-1, -1, p.Pid, p.ExitCode, p.Host).ConfigureAwait(false);
            }
            var extra = Enumerable.Range(0, fds.Length).Where(i => !owned.Contains(i)).Select(i => fds[i]).ToArray();
            return new AdoptionPackage(manifest, processes, sessions, extra, pipes);
        }
        catch
        {
            foreach (var c in built) AdoptionPackage.Release(c);
            if (OperatingSystem.IsLinux()) for (var i = 0; i < fds.Length; i++) if (!owned.Contains(i)) UnixHandles.close(fds[i]);
            throw;
        }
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

    /// <summary>
    /// Waits until <paramref name="pid"/> has exited (or the bound runs out). One whose parent never collects it has exited too:
    /// in a container without an init it would otherwise count as running for good. A process that can't be read has not.
    /// </summary>
    internal static async Task WaitForExitAsync(int pid, TimeSpan bound)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(bound);
            for (var unreadable = false; ; await Task.Delay(ExitPollEvery, cts.Token).ConfigureAwait(false))
            {
                try
                {
                    if (IsUncollected(pid) || (unreadable ? !Runs(pid) : process.HasExited)) return;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    ServerLog.Log($"live-upgrade: the exit of process {pid} can't be read ({ex.GetType().Name}); waiting until its id is gone");
                    unreadable = true;
                }
            }
        }
        catch (ArgumentException) { /* already gone */ }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) { }
    }

    private static readonly TimeSpan ExitPollEvery = TimeSpan.FromMilliseconds(100);

    private static bool Runs(int pid)
    {
        try { Process.GetProcessById(pid).Dispose(); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Linux: it has exited and only its entry is left (state Z, or X in passing).</summary>
    private static bool IsUncollected(int pid)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var close = stat.LastIndexOf(')'); // the name before it may hold anything
            return close >= 0 && stat.AsSpan(close + 1).TrimStart() is [('Z' or 'X'), ..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _channel.Dispose();
}
