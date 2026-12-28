namespace BeagleTerm.SessionServer.Provenance;

/// <summary>A BeagleTerm terminal, as the daemon that runs it describes it.</summary>
/// <param name="Host">The daemon's machine (<see cref="OriginStamp.HostId"/>).</param>
/// <param name="HostKey">How the window that relayed the answer reaches that daemon (a connection key, null for the
/// asking daemon's own host). <c>&lt;HostKey&gt;/&lt;ProcessId&gt;</c> is a message address.</param>
/// <param name="HostId">The id that daemon keeps for itself, as that window learned it: the same by every route. Null when unknown.</param>
/// <param name="StartedBy">The terminals that provably started this one, nearest first, as its own daemon recorded them: what it runs is theirs too.</param>
/// <param name="AgentOver">The one of those to tell about what it runs, when no agent is at work in this terminal itself.</param>
internal sealed record TerminalInfo(
    string Host, string ProcessId, string? PaneAddress, string? Name, string? Agent,
    string? ProjectKey, string? ProjectName, string? DesktopId, string? DesktopName, string? HostKey = null, string? HostId = null,
    IReadOnlyList<string>? StartedBy = null, string? AgentOver = null);

/// <summary>One step of how a process was traced: a host, a process on it, and what led from it to the next.</summary>
internal sealed record ProvenanceHop(string Host, int? Pid, string? Comm, string Via, string? Detail = null);

/// <summary>What <c>provenance.of</c> answers. <see cref="Method"/>: label | ancestry | ssh-socket | unknown.</summary>
internal sealed record ProvenanceAnswer(string Method, TerminalInfo? Terminal, IReadOnlyList<ProvenanceHop> Chain, string? Note = null,
    string? OriginHost = null, string? ProcessId = null)
{
    public const string Label = "label";
    public const string Ancestry = "ancestry";
    public const string SshSocket = "ssh-socket";
    public const string Unknown = "unknown";
}

/// <summary>A process found at the client end of an ssh connection, on the host whose daemon owns it.</summary>
/// <param name="Host">The host's name as the answering daemon gives it.</param>
/// <param name="Terminal">The terminal whose tree holds it, when there is one.</param>
/// <param name="Chain">The ssh client and its ancestors, nearest first (for the next hop when no terminal holds it).</param>
internal sealed record SocketAnswer(string Host, int Pid, TerminalInfo? Terminal, IReadOnlyList<ProcStep> Chain, string? HostKey = null);

/// <summary>What the resolver needs from the world. A seam: the tests fake it.</summary>
internal interface IProvenanceWorld
{
    /// <summary>The chains of <paramref name="pids"/> on <paramref name="host"/>; null when that host cannot be read.</summary>
    Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ReadChainAsync(string host, IReadOnlyList<int> pids, CancellationToken ct);

    /// <summary>The terminal <paramref name="processId"/> on whichever daemon runs it (<paramref name="host"/> is a hint), or null.</summary>
    Task<TerminalInfo?> DescribeAsync(string? host, string processId, CancellationToken ct);

    /// <summary>The process on a BeagleTerm host that owns the client end of an ssh connection, or null.</summary>
    Task<SocketAnswer?> BySocketAsync(SocketOwner.SshEnd end, CancellationToken ct);
}

/// <summary>
/// The one rule for where a process came from (docs/features/provenance.md), in order:
/// <list type="number">
/// <item><b>label</b> — the run's own labels: <c>origin=&lt;host&gt;/&lt;processId&gt;</c> (every terminal stamps it,
/// <see cref="OriginStamp"/>), else <c>btproc=&lt;processId&gt;</c> (fleet-run's);</item>
/// <item><b>ancestry</b> — the process's environment on its host (inherited, so it survives a reparent): its
/// <c>BEAGLE_ORIGIN</c>, else its <c>BEAGLE_PROCESS_ID</c> (a terminal of the host's own daemon), else an
/// <c>origin</c> in its <c>TMAN_LABELS</c>;</item>
/// <item><b>ssh-socket</b> — its <c>SSH_CLIENT</c>: the BeagleTerm host whose daemon finds the ssh client holding
/// that source port, and that client's terminal; a client that is itself under an ssh session is followed to the
/// next host (ssh → ssh), at most <see cref="MaxHops"/> times;</item>
/// <item><b>unknown</b> — with the chain read so far.</item>
/// </list>
/// The decision is taken on the NEAREST readable process's environment: sshd starts each session with a fresh
/// environment, so what the process carries describes the segment after the last ssh hop, and an ancestor's
/// variables can only be older.
/// </summary>
internal static class ProvenanceResolver
{
    internal const int MaxHops = 4;

    public static async Task<ProvenanceAnswer> ResolveAsync(IProvenanceWorld world, string host, IReadOnlyList<int> pids,
        IReadOnlyDictionary<string, string>? labels, CancellationToken ct)
    {
        var chain = new List<ProvenanceHop>();

        // 1. The run's labels.
        if (labels is not null)
        {
            if (labels.TryGetValue(OriginStamp.OriginLabel, out var o) && OriginStamp.Parse(o) is { } origin)
            {
                chain.Add(new ProvenanceHop(host, pids.FirstOrDefault() is > 0 and var p0 ? p0 : null, null, Label("origin"), o));
                return await FoundAsync(world, ProvenanceAnswer.Label, origin.Host, origin.ProcessId, chain, ct).ConfigureAwait(false);
            }
            if (labels.TryGetValue("btproc", out var bt) && OriginStamp.IsProcessId(bt))
            {
                chain.Add(new ProvenanceHop(host, pids.FirstOrDefault() is > 0 and var p1 ? p1 : null, null, Label("btproc"), bt));
                return await FoundAsync(world, ProvenanceAnswer.Label, null, bt, chain, ct).ConfigureAwait(false);
            }
        }
        if (pids.Count == 0) return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain, "no process to read");

        // 2-3. The process on its host.
        var chains = await world.ReadChainAsync(host, pids, ct).ConfigureAwait(false);
        if (chains is null) return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain, $"{host} cannot be read");
        return await FromChainsAsync(world, host, chains, chain, hops: 0, ct).ConfigureAwait(false);
    }

    private static string Label(string key) => "label:" + key;

    private static async Task<ProvenanceAnswer> FromChainsAsync(IProvenanceWorld world, string host,
        IReadOnlyList<IReadOnlyList<ProcStep>> chains, List<ProvenanceHop> chain, int hops, CancellationToken ct)
    {
        // The nearest process whose environment could be read, across the start pids in order (the run, then its runner).
        var near = chains.SelectMany(c => c).FirstOrDefault(s => s.Env.Count > 0);
        var first = chains.SelectMany(c => c).FirstOrDefault();
        if (near is null)
        {
            if (first is not null) chain.Add(new ProvenanceHop(host, first.Pid, first.Comm, "unreadable"));
            return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain,
                first is null ? "the process is gone" : "its environment cannot be read");
        }

        if (OriginStamp.Parse(near.Get(OriginStamp.EnvVar)) is { } origin)
        {
            chain.Add(new ProvenanceHop(host, near.Pid, near.Comm, "env:" + OriginStamp.EnvVar, near.Get(OriginStamp.EnvVar)));
            return await FoundAsync(world, ProvenanceAnswer.Ancestry, origin.Host, origin.ProcessId, chain, ct).ConfigureAwait(false);
        }
        if (near.Get("BEAGLE_PROCESS_ID") is { } bp && OriginStamp.IsProcessId(bp))
        {
            chain.Add(new ProvenanceHop(host, near.Pid, near.Comm, "env:BEAGLE_PROCESS_ID", bp));
            return await FoundAsync(world, ProvenanceAnswer.Ancestry, host, bp, chain, ct).ConfigureAwait(false);
        }
        if (OriginStamp.ParseLabels(near.Get(OriginStamp.LabelsEnvVar)).TryGetValue(OriginStamp.OriginLabel, out var lo)
            && OriginStamp.Parse(lo) is { } labelled)
        {
            chain.Add(new ProvenanceHop(host, near.Pid, near.Comm, "env:" + OriginStamp.LabelsEnvVar, lo));
            return await FoundAsync(world, ProvenanceAnswer.Ancestry, labelled.Host, labelled.ProcessId, chain, ct).ConfigureAwait(false);
        }
        if (SocketOwner.ParseSsh(near.Get("SSH_CONNECTION"), near.Get("SSH_CLIENT")) is { } ssh)
        {
            chain.Add(new ProvenanceHop(host, near.Pid, near.Comm, "env:SSH_CLIENT", ssh.ToString()));
            if (hops >= MaxHops)
                return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain, $"more than {MaxHops} ssh hops");
            var answer = await world.BySocketAsync(ssh, ct).ConfigureAwait(false);
            if (answer is null)
                return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain,
                    $"no BeagleTerm host owns the ssh connection from {ssh.ClientIp} port {ssh.ClientPort}");
            var clientComm = answer.Chain.FirstOrDefault(s => s.Pid == answer.Pid)?.Comm;
            chain.Add(new ProvenanceHop(answer.Host, answer.Pid, clientComm, "ssh-socket", $"local port {ssh.ClientPort}"));
            if (answer.Terminal is { } t)
                return new ProvenanceAnswer(ProvenanceAnswer.SshSocket, t, chain, null, t.Host, t.ProcessId);
            // No terminal holds the ssh client on that host: decide on ITS environment (an origin, or the next ssh hop).
            var next = await FromChainsAsync(world, answer.Host, [answer.Chain], chain, hops + 1, ct).ConfigureAwait(false);
            return next.Method == ProvenanceAnswer.Unknown ? next : next with { Method = ProvenanceAnswer.SshSocket };
        }
        chain.Add(new ProvenanceHop(host, near.Pid, near.Comm, "env:none"));
        return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, chain, "it carries no origin and did not arrive over ssh");
    }

    private static async Task<ProvenanceAnswer> FoundAsync(IProvenanceWorld world, string method, string? host, string processId,
        List<ProvenanceHop> chain, CancellationToken ct)
    {
        var t = await world.DescribeAsync(host, processId, ct).ConfigureAwait(false);
        return new ProvenanceAnswer(method, t, chain, t is null ? "that terminal is no longer running" : null, t?.Host ?? host, processId);
    }
}
