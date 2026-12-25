using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Provenance;

/// <summary>A run a provenance source knows: the host it runs on, its pids (the run, then its runner) and its labels.</summary>
internal sealed record ProvenanceRun(string Host, IReadOnlyList<int> Pids, IReadOnlyDictionary<string, string> Labels);

/// <summary>
/// A generic extension point: something that can read processes on hosts this daemon does not run on (a machine
/// inventory reached over ssh, say), and knows runs by an id of its own (a job runner's run id). Registered with
/// <see cref="ProvenanceRpcHandler.RegisterSource"/>; core never names what registers.
/// </summary>
internal interface IProvenanceSource
{
    /// <summary>Whether <paramref name="host"/> is one this source reads.</summary>
    bool Reads(string host);

    /// <summary>Runs <see cref="ProcChain.Script"/> on <paramref name="host"/> for <paramref name="pids"/>; null when it cannot.</summary>
    Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ReadChainAsync(string host, IReadOnlyList<int> pids, CancellationToken ct);

    /// <summary>A run by its id on <paramref name="host"/> (null: any host), or null.</summary>
    ProvenanceRun? FindRun(string? host, string runId);
}

/// <summary>
/// <c>provenance.*</c> — where a process came from (docs/features/provenance.md).
/// <list type="bullet">
/// <item><c>provenance.of {host?, pid? | run?}</c> → <c>{method, originHost, processId, paneAddress, name, agent,
/// project, desktop, hostKey, chain[], note}</c>. The rule is <see cref="ProvenanceResolver"/>'s.</item>
/// <item><c>provenance.describe {processId | pid}</c> — one of THIS daemon's terminals (a pid is walked up to the
/// terminal whose tree holds it). <c>{found: false}</c> when none.</item>
/// <item><c>provenance.bySocket {clientPort, serverPort, clientIp?, serverIp?}</c> — the process on THIS host that
/// owns the client end of an ssh connection (<see cref="SocketOwner"/>), its terminal if a terminal's tree holds it,
/// and its chain (for the next hop when none does).</item>
/// </list>
/// <b>Across hosts, through the window — never daemon to daemon</b> (<see cref="WindowRequests"/>): a describe or a
/// socket this daemon cannot answer is handed to ONE window as <c>provenance.forwardRequested {forwardId, op,
/// params}</c>; the window asks every other host's daemon and answers <c>provenance.forwardResult</c> with the first
/// that found it, labelled with the host it reaches it by. A <c>provenance.of</c> for a host this daemon cannot read
/// goes to the window as op <c>of</c>, which asks the daemon beside it (the one whose sources read the most hosts);
/// a request the window relayed (<c>relayed: true</c>) is never forwarded again.
/// </summary>
internal sealed class ProvenanceRpcHandler : RpcHandlerBase
{
    internal const int MaxPending = 32;
    internal const int MaxResultBytes = 256 * 1024;
    internal static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(30);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The reasons an answer may carry; nothing else crosses.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
    {
        ["bad-request"] = "provenance.of needs a pid or a run id",
        ["not-found"] = "No such run",
        ["no-window"] = "That host is not readable from here, and no BeagleTerm window is attached to relay it",
        ["timeout"] = "The BeagleTerm window did not answer in time",
        ["window-gone"] = "The BeagleTerm window closed before answering",
        ["busy"] = "Too many provenance requests are waiting",
        ["unsupported"] = "This host cannot answer that",
        ["failed"] = "The lookup failed",
        ["not-window"] = "Only a BeagleTerm window may answer a forwarded request",
    };

    private readonly ProcessRpcHandler _processes;
    private readonly MessageRpcHandler _messages;
    private readonly Func<IReadOnlyDictionary<string, (string Id, string Name)>> _desktops;
    private readonly ConcurrentDictionary<IProvenanceSource, byte> _sources = new();
    private WindowRequests? _forwards;

    /// <summary>Test seams: the local probe and the local socket lookup.</summary>
    internal Func<IReadOnlyList<int>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<ProcStep>>>> ReadLocal { get; set; } =
        (pids, ct) => ProcChain.ReadLocalAsync(pids, ct);
    internal Func<SocketOwner.SshEnd, int?> FindSocketPid { get; set; } = end => SocketOwner.FindPid(end);

    /// <summary>
    /// Whether a session manager of THIS daemon is keyed by a tab's id. The desktops recorded here also hold tiles of
    /// other hosts' terminals, so a row alone is no proof that a terminal runs here.
    /// </summary>
    internal Func<string, bool> HoldsShell { get; init; } = _ => false;

    /// <summary>The windows a cross-host lookup is relayed through; null relays nothing.</summary>
    internal DesktopChangeFeed? Feed
    {
        set => _forwards = value is null ? null : new WindowRequests(value, MaxPending);
    }

    public ProvenanceRpcHandler(ProcessRpcHandler processes, MessageRpcHandler messages,
        Func<IReadOnlyDictionary<string, (string Id, string Name)>> desktops)
    {
        _processes = processes;
        _messages = messages;
        _desktops = desktops;
        Register("provenance.of", RpcWork.Plumbing, HandleOf);
        Register("provenance.describe", RpcWork.Plumbing, HandleDescribe);
        Register("provenance.bySocket", RpcWork.Plumbing, HandleBySocket);
        Register("provenance.forwardResult", RpcWork.Plumbing, HandleForwardResult);
        Feature("provenance");
    }

    /// <summary>Registers a source; dispose the result to remove it.</summary>
    public IDisposable RegisterSource(IProvenanceSource source)
    {
        _sources[source] = 0;
        return new Unregister(() => _sources.TryRemove(source, out _));
    }

    private sealed class Unregister(Action undo) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) undo(); }
    }

    public void CleanupClient(string clientId) => _forwards?.ForgetWindow(clientId);

    /// <summary>Whether <paramref name="host"/> names this daemon's own machine.</summary>
    internal static bool IsThisHost(string? host) =>
        string.IsNullOrEmpty(host) || host is "local" or "localhost"
        || string.Equals(host, OriginStamp.HostId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    // ---- provenance.of --------------------------------------------------------------------------

    private async Task HandleOf(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var host = request.GetStringParam("host") is { Length: > 0 and <= 256 } h ? h : null;
        var pid = GetIntParam(request, "pid");
        var runId = request.GetStringParam("run") is { Length: > 0 and <= 128 } r ? r : null;
        if (runId is not null && runId.All(char.IsAsciiDigit) && pid is null && int.TryParse(runId, out var asPid)) { pid = asPid; runId = null; }
        // A window says so on the request itself; only a window's relay is never relayed again.
        client.TryDeclareWindow(request);
        var relayed = request.GetParam("relayed") is { ValueKind: JsonValueKind.True } && client.IsLocalWindow;
        if (pid is not > 0 && runId is null) { await Refuse(client, request, "bad-request", ct); return; }

        var (answer, reason) = await OfAsync(host, pid, runId, relayed, ct).ConfigureAwait(false);
        if (answer is null) { await Refuse(client, request, reason ?? "failed", ct); return; }
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, Wire(answer), ct);
    }

    /// <summary>
    /// The answer for a pid or a run on a host. A host no source and not this daemon can read is relayed to the
    /// window (unless this request was itself relayed): <c>(null, reason)</c> when that fails.
    /// </summary>
    internal async Task<(ProvenanceAnswer? Answer, string? Reason)> OfAsync(string? host, int? pid, string? runId, bool relayed, CancellationToken ct)
    {
        IReadOnlyList<int> pids = pid is > 0 ? [pid.Value] : [];
        IReadOnlyDictionary<string, string>? labels = null;
        var target = host;
        if (runId is not null)
        {
            var run = _sources.Keys.Select(s => s.FindRun(host, runId)).FirstOrDefault(x => x is not null);
            if (run is null)
                return relayed || _forwards is null ? (null, "not-found") : await RelayOfAsync(host, pid, runId, ct).ConfigureAwait(false);
            (target, pids, labels) = (run.Host, run.Pids, run.Labels);
        }
        target ??= OriginStamp.HostId;
        if (!IsThisHost(target) && !_sources.Keys.Any(s => s.Reads(target)) && !relayed && _forwards is not null)
            return await RelayOfAsync(host, pid, runId, ct).ConfigureAwait(false);
        var answer = await ProvenanceResolver.ResolveAsync(new World(this), target, pids, labels, ct).ConfigureAwait(false);
        return (answer, null);
    }

    private async Task<(ProvenanceAnswer?, string?)> RelayOfAsync(string? host, int? pid, string? runId, CancellationToken ct)
    {
        var a = await ForwardAsync("of", new { host, pid, run = runId }, ct).ConfigureAwait(false);
        if (a is not { Ok: true, Result: { } r }) return (null, a?.Reason ?? "no-window");
        var answer = ReadAnswer(r);
        return (answer.Terminal is { } t ? answer with { Terminal = OnItsDesktop(t) } : answer, null);
    }

    // ---- provenance.describe / bySocket (this daemon's own host) ------------------------------------

    private async Task HandleDescribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        TerminalInfo? t = null;
        if (request.GetStringParam("processId") is { } id && OriginStamp.IsProcessId(id)) t = DescribeLocal(id);
        else if (GetIntParam(request, "pid") is int pid and > 0) t = DescribeLocalPid(pid);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, t is null ? new { found = false } : Found(t), ct);
    }

    private async Task HandleBySocket(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var port = GetIntParam(request, "clientPort");
        var sshd = GetIntParam(request, "serverPort");
        var ip = request.GetStringParam("clientIp") ?? "";
        if (port is not (> 0 and < 65536) || sshd is not (> 0 and < 65536) || ip.Length > 64)
        {
            await Refuse(client, request, "bad-request", ct);
            return;
        }
        var end = new SocketOwner.SshEnd(ip, port.Value, request.GetStringParam("serverIp") is { Length: > 0 and <= 64 } s ? s : null, sshd.Value);
        var answer = await BySocketLocalAsync(end, ct).ConfigureAwait(false);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, answer is null ? new { found = false } : FoundSocket(answer), ct);
    }

    /// <summary>One of this daemon's terminals, described; null when it runs none by that id.</summary>
    internal TerminalInfo? DescribeLocal(string processId)
    {
        if (!_processes.TryGetLiveProcess(processId, out var m))
        {
            // A tab whose shell is a session manager (a PowerShell tab) runs no process of its own. Its desktop may be recorded on another host.
            if (!HoldsShell(processId)) return null;
            var tab = DesktopOf(processId);
            return new TerminalInfo(OriginStamp.HostId, processId, null, null, null, null, null, tab?.Id, tab?.Name);
        }
        string? pane = null, paneCwd = null;
        if (_processes.Panes.TryGet(processId, out var p)) { pane = PaneRegistry.PaneId(p.Number); paneCwd = p.Cwd; }
        (string Key, string Name)? project = null;
        if (_processes.ProjectOfCwd is { } projectOf && (m.LaunchCwd ?? paneCwd) is { Length: > 0 } cwd)
        {
            try { project = projectOf(cwd); }
            catch (Exception ex) { ServerLog.Log($"provenance: project read failed ({ex.GetType().Name})"); }
        }
        var desktop = DesktopOf(processId);
        return new TerminalInfo(OriginStamp.HostId, processId, pane, _processes.NameOf(processId) ?? m.Model.Name, m.DetectedAgent,
            project?.Key, project?.Name, desktop?.Id, desktop?.Name)
        {
            StartedBy = _processes.StartersOf(processId) is { Count: > 0 } over ? over : null,
            AgentOver = _processes.AgentOver(processId) is var agent && agent != processId ? agent : null,
        };
    }

    /// <summary>The desktop recorded here that shows the terminal, whichever host runs it.</summary>
    private (string Id, string Name)? DesktopOf(string processId)
    {
        try { return _desktops().TryGetValue(processId, out var d) ? d : null; }
        catch (Exception ex) { ServerLog.Log($"provenance: desktop read failed ({ex.GetType().Name})"); return null; }
    }

    /// <summary>Another host's terminal, with the desktop that shows it when that one is recorded here and not there.</summary>
    internal TerminalInfo OnItsDesktop(TerminalInfo t) =>
        t.DesktopId is null && DesktopOf(t.ProcessId) is { } d ? t with { DesktopId = d.Id, DesktopName = d.Name } : t;

    /// <summary>The terminal of this daemon whose process tree holds OS pid <paramref name="pid"/>, described.</summary>
    internal TerminalInfo? DescribeLocalPid(int pid) =>
        _messages.ResolvePid(MessageRpcHandler.PidPrefix + pid.ToString(CultureInfo.InvariantCulture)).Owner is { } peer
            ? DescribeLocal(peer.Id) : null;

    /// <summary>The ssh client on this host holding <paramref name="end"/>'s client port, its terminal and chain.</summary>
    internal async Task<SocketAnswer?> BySocketLocalAsync(SocketOwner.SshEnd end, CancellationToken ct)
    {
        int? pid;
        try { pid = FindSocketPid(end); }
        catch (Exception ex) { ServerLog.Log($"provenance: socket lookup failed ({ex.GetType().Name})"); return null; }
        if (pid is not > 0) return null;
        var chains = await ReadLocal([pid.Value], ct).ConfigureAwait(false);
        return new SocketAnswer(OriginStamp.HostId, pid.Value, DescribeLocalPid(pid.Value), chains.FirstOrDefault() ?? []);
    }

    // ---- through the window -------------------------------------------------------------------------

    private async Task<WindowRequests.Answer?> ForwardAsync(string op, object args, CancellationToken ct)
    {
        if (_forwards is null) return null;
        return await _forwards.SendAsync("provenance.forwardRequested", id => new { forwardId = id, op, @params = args },
            ForwardTimeout, preferWindow: null, ct).ConfigureAwait(false);
    }

    private async Task HandleForwardResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var forwardId = request.GetStringParam("forwardId");
        var result = request.GetParam("result");
        var reason = request.GetStringParam("reason");
        if (string.IsNullOrEmpty(forwardId) || forwardId.Length > 64
            || (result is { } re && re.GetRawText().Length > MaxResultBytes)
            || (reason is not null && !Reasons.ContainsKey(reason)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid forward result", ct);
            return;
        }
        var settled = _forwards?.Complete(client.Id, forwardId, new WindowRequests.Answer(
            request.GetParam("ok") is { ValueKind: JsonValueKind.True }, result?.Clone(), reason)) ?? false;
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }

    private sealed class World(ProvenanceRpcHandler h) : IProvenanceWorld
    {
        public async Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ReadChainAsync(string host, IReadOnlyList<int> pids, CancellationToken ct)
        {
            foreach (var s in h._sources.Keys)
                if (s.Reads(host) && await s.ReadChainAsync(host, pids, ct).ConfigureAwait(false) is { } chains) return chains;
            return IsThisHost(host) ? await h.ReadLocal(pids, ct).ConfigureAwait(false) : null;
        }

        public async Task<TerminalInfo?> DescribeAsync(string? host, string processId, CancellationToken ct)
        {
            if (h.DescribeLocal(processId) is { } t) return t;
            var a = await h.ForwardAsync("describe", new { processId, host }, ct).ConfigureAwait(false);
            return a is { Ok: true, Result: { } r } && ReadTerminal(r) is { } far ? h.OnItsDesktop(far) : null;
        }

        public async Task<SocketAnswer?> BySocketAsync(SocketOwner.SshEnd end, CancellationToken ct)
        {
            if (await h.BySocketLocalAsync(end, ct).ConfigureAwait(false) is { } local) return local;
            var a = await h.ForwardAsync("bySocket",
                new { clientIp = end.ClientIp, clientPort = end.ClientPort, serverIp = end.ServerIp, serverPort = end.ServerPort }, ct).ConfigureAwait(false);
            return a is { Ok: true, Result: { } r } && ReadSocket(r) is { } far
                ? far with { Terminal = far.Terminal is { } t ? h.OnItsDesktop(t) : null } : null;
        }
    }

    // ---- wire ---------------------------------------------------------------------------------------

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string reason, CancellationToken ct)
    {
        if (!Reasons.ContainsKey(reason)) reason = "failed";
        return client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, Reasons[reason], new { reason }, ct);
    }

    internal static object Found(TerminalInfo t) => new
    {
        found = true, host = t.Host, processId = t.ProcessId, paneAddress = t.PaneAddress, name = t.Name, agent = t.Agent,
        projectKey = t.ProjectKey, projectName = t.ProjectName, desktopId = t.DesktopId, desktopName = t.DesktopName, hostKey = t.HostKey,
        startedBy = t.StartedBy, agentOver = t.AgentOver,
    };

    private static object FoundSocket(SocketAnswer a) => new
    {
        found = true, host = a.Host, pid = a.Pid, terminal = a.Terminal is null ? null : Found(a.Terminal),
        chain = a.Chain.Select(s => new { pid = s.Pid, parentPid = s.ParentPid, comm = s.Comm, env = s.Env }),
    };

    /// <summary>The <c>provenance.of</c> answer on the wire.</summary>
    internal static object Wire(ProvenanceAnswer a) => new
    {
        method = a.Method,
        originHost = a.Terminal?.Host ?? a.OriginHost,
        processId = a.Terminal?.ProcessId ?? a.ProcessId,
        paneAddress = a.Terminal?.PaneAddress,
        name = a.Terminal?.Name,
        agent = a.Terminal?.Agent,
        project = a.Terminal?.ProjectKey is { } pk ? new { key = pk, name = a.Terminal.ProjectName } : null,
        desktop = a.Terminal?.DesktopId is { } di ? new { id = di, name = a.Terminal.DesktopName } : null,
        hostKey = a.Terminal?.HostKey,
        chain = a.Chain.Select(c => new { host = c.Host, pid = c.Pid, comm = c.Comm, via = c.Via, detail = c.Detail }),
        note = a.Note,
    };

    private static string? S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? I(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>A relayed <c>describe</c> answer; null unless it found one.</summary>
    internal static TerminalInfo? ReadTerminal(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.True
            && S(e, "processId") is { } id && OriginStamp.IsProcessId(id)
            ? new TerminalInfo(S(e, "host") ?? "?", id, S(e, "paneAddress"), S(e, "name"), S(e, "agent"), S(e, "projectKey"), S(e, "projectName"),
                S(e, "desktopId"), S(e, "desktopName"), S(e, "hostKey"), S(e, "hostId") is { } hid && DeliveryStore.IsHostId(hid) ? hid : null,
                e.TryGetProperty("startedBy", out var by) && by.ValueKind == JsonValueKind.Array
                    ? by.EnumerateArray().Take(ProcChain.MaxHops).Where(b => b.ValueKind == JsonValueKind.String).Select(b => b.GetString()!).Where(OriginStamp.IsProcessId).ToList() : null,
                S(e, "agentOver") is { } agent && OriginStamp.IsProcessId(agent) ? agent : null)
            : null;

    internal static SocketAnswer? ReadSocket(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("found", out var f) || f.ValueKind != JsonValueKind.True) return null;
        if (I(e, "pid") is not { } pid || pid <= 0) return null;
        var chain = new List<ProcStep>();
        if (e.TryGetProperty("chain", out var c) && c.ValueKind == JsonValueKind.Array)
            foreach (var s in c.EnumerateArray().Take(ProcChain.MaxHops))
            {
                if (I(s, "pid") is not int sp) continue;
                var env = new Dictionary<string, string>(StringComparer.Ordinal);
                if (s.TryGetProperty("env", out var ev) && ev.ValueKind == JsonValueKind.Object)
                    foreach (var kv in ev.EnumerateObject())
                        if (Array.IndexOf(ProcChain.Keys, kv.Name) >= 0 && kv.Value.ValueKind == JsonValueKind.String)
                            env[kv.Name] = kv.Value.GetString()!;
                chain.Add(new ProcStep(sp, I(s, "parentPid") ?? 0, S(s, "comm") ?? "", env));
            }
        var terminal = e.TryGetProperty("terminal", out var t) ? ReadTerminal(t) : null;
        var hostKey = S(e, "hostKey");
        if (terminal is not null && hostKey is not null) terminal = terminal with { HostKey = hostKey };
        return new SocketAnswer(S(e, "host") ?? "?", pid, terminal, chain, hostKey);
    }

    /// <summary>A relayed <c>provenance.of</c> answer.</summary>
    internal static ProvenanceAnswer ReadAnswer(JsonElement e)
    {
        var chain = new List<ProvenanceHop>();
        if (e.TryGetProperty("chain", out var c) && c.ValueKind == JsonValueKind.Array)
            foreach (var s in c.EnumerateArray().Take(64))
                chain.Add(new ProvenanceHop(S(s, "host") ?? "?", I(s, "pid"), S(s, "comm"), S(s, "via") ?? "?", S(s, "detail")));
        TerminalInfo? t = null;
        // An id alone can be a claim nobody answered for, which the note then says. A PowerShell tab is found and has neither name nor pane.
        if (S(e, "processId") is { } id && OriginStamp.IsProcessId(id)
            && (S(e, "name") is not null || S(e, "paneAddress") is not null || (S(e, "note") is null && S(e, "method") is not (null or ProvenanceAnswer.Unknown))))
        {
            string? pk = null, pn = null, di = null, dn = null;
            if (e.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object) { pk = S(p, "key"); pn = S(p, "name"); }
            if (e.TryGetProperty("desktop", out var d) && d.ValueKind == JsonValueKind.Object) { di = S(d, "id"); dn = S(d, "name"); }
            t = new TerminalInfo(S(e, "originHost") ?? "?", id, S(e, "paneAddress"), S(e, "name"), S(e, "agent"), pk, pn, di, dn, S(e, "hostKey"));
        }
        return new ProvenanceAnswer(S(e, "method") ?? ProvenanceAnswer.Unknown, t, chain, S(e, "note"), S(e, "originHost"), S(e, "processId"));
    }
}
