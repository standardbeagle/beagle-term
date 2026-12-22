using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// A session manager's runspace when it lives in a runspace host (docs/design/live-upgrade.md §11): the
/// typed face of <see cref="RunspaceHostClient"/>. One method per runspace method of
/// <see cref="SessionManagerInstance"/>, each answering what the in-process path answers and throwing what
/// it throws (<see cref="RunspaceBusyException"/>, <see cref="CwdSyncException"/>, the stopping and
/// abandoned messages), so the handlers above cannot tell the two apart.
///
/// <para>Owns the connection, not the process: <see cref="StopAsync"/> ends the session (the host exits),
/// <see cref="Detach"/> lets go of it (a live upgrade's donor, after its successor serves), and
/// <see cref="DisposeAsync"/> without either also ends it — a daemon that is going away without a
/// successor ends its runspaces, as it always has.</para>
/// </summary>
internal sealed class HostedRunspace : IAsyncDisposable
{
    /// <summary>The deadline on a read beyond the host's own 2s runspace wait (<c>ReadWait</c>).</summary>
    internal static readonly TimeSpan DefaultReadDeadline = TimeSpan.FromSeconds(7);

    /// <summary>The read budget; <see cref="DefaultReadDeadline"/> in the product. A test that measures what a
    /// large answer does, not how fast a loaded runner lists a directory, widens it (serial collection only).</summary>
    internal static TimeSpan ReadDeadline { get; set; } = DefaultReadDeadline;

    /// <summary><c>pty.resolve</c> waits up to 30s for a running command in the host; this is that and a margin.</summary>
    internal static readonly TimeSpan PtyResolveDeadline = TimeSpan.FromSeconds(35);

    internal static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(30);

    /// <summary>Events held for an execution nobody has claimed yet (an adopter's running command, before it binds): at most this many.</summary>
    internal const int MaxHeldEvents = 20_000;

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, ExecutionSink> _executions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<RunspaceHostEvent>> _unclaimed = new(StringComparer.Ordinal);
    private RunspaceHostClient _client;
    private Process? _process;
    private int _lost;
    private int _detached;

    public HostedRunspace(RunspaceHostClient client, Process? process)
    {
        _client = client;
        _process = process;
        Bind(client);
    }

    public string PipeName => _client.PipeName;
    public string SessionId => _client.SessionId;
    public int HostPid => _client.HostPid;
    public RunspaceHostInfo Info => _client.Info;
    public RunningExecution? RunningAtWelcome => _client.RunningAtWelcome;
    public long NextSeq => _client.NextSeq;
    public bool IsLost => Volatile.Read(ref _lost) == 1;
    public bool Has(string feature) => _client.Has(feature);

    /// <summary>The launcher's count: called once when this runspace ends, by stop, loss or detach.</summary>
    internal Action<HostedRunspace>? OnEnded { get; set; }

    private int _ended;

    private void Ended()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0) OnEnded?.Invoke(this);
    }

    /// <summary>Raised once when the host is gone for good, with what to tell the user.</summary>
    public event Action<HostedRunspace, string>? Lost;

    /// <summary>A job event (§11.3 <c>job</c>).</summary>
    public event Action<string, JobSnapshot>? JobEvent;

    /// <summary>Events that aged out of the host's ring before this daemon read them.</summary>
    public event Action<long, long>? Gap;

    private void Bind(RunspaceHostClient client)
    {
        client.OnEvent = OnEvent;
        client.OnGap = (from, to) => Gap?.Invoke(from, to);
        client.OnClosed = OnClosed;
    }

    // ---- execution ---------------------------------------------------------------------------

    private sealed class ExecutionSink
    {
        public required Action<OutputBlock> OnOutput { get; init; }
        public required Action<ObjectData> OnObject { get; init; }
        public required Action<string> OnError { get; init; }
        public Action<BeagleTerm.PowerShell.Xray.XrayReport>? OnXray { get; init; }
        public TaskCompletionSource<JsonElement> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>What a finished execution reports: its exit code and the session's directory afterwards.</summary>
    internal readonly record struct ExecutionResult(int ExitCode, string Cwd);

    /// <summary>
    /// Runs <paramref name="command"/> in the host and delivers its stream to the callbacks, in order. A
    /// cancelled <paramref name="ct"/> asks the host to stop the pipeline and waits for it to say how it
    /// ended, exactly as the in-process engine polls its token. Throws what the in-process path throws.
    /// </summary>
    public async Task<ExecutionResult> ExecuteAsync(string executionId, string command, string? syncCwd, bool xray,
        Action<OutputBlock> onOutput, Action<ObjectData> onObject, Action<string> onError,
        Action<BeagleTerm.PowerShell.Xray.XrayReport>? onXray, CancellationToken ct, bool bashMode = false)
    {
        var sink = new ExecutionSink { OnOutput = onOutput, OnObject = onObject, OnError = onError, OnXray = onXray };
        if (!_executions.TryAdd(executionId, sink)) throw new InvalidOperationException("execution id in use");
        try
        {
            // bashMode: the host judges the exit by bash's status (BashExitStatus). Additive — a host that predates it
            // ignores the field and judges by PowerShell's.
            await _client.CallAsync("exec", new JsonObject
            {
                ["executionId"] = executionId, ["command"] = command, ["syncCwd"] = syncCwd, ["xray"] = xray,
                ["bashMode"] = bashMode,
            }, ReadDeadline, CancellationToken.None).ConfigureAwait(false);
            return await AwaitCompletionAsync(executionId, sink, ct).ConfigureAwait(false);
        }
        catch (RunspaceHostCallException ex) { throw MapCallError(ex); }
        finally { _executions.TryRemove(executionId, out _); }
    }

    /// <summary>
    /// Claims an execution the host was already running when this daemon connected (an adopter's, §11.6):
    /// events held for it are delivered first, in order, then the rest as they come.
    /// </summary>
    public async Task<ExecutionResult> ResumeExecutionAsync(string executionId,
        Action<OutputBlock> onOutput, Action<ObjectData> onObject, Action<string> onError,
        Action<BeagleTerm.PowerShell.Xray.XrayReport>? onXray, CancellationToken ct)
    {
        var sink = new ExecutionSink { OnOutput = onOutput, OnObject = onObject, OnError = onError, OnXray = onXray };
        lock (_lock)
        {
            if (!_executions.TryAdd(executionId, sink)) throw new InvalidOperationException("execution id in use");
            if (_unclaimed.Remove(executionId, out var held))
                foreach (var e in held) Deliver(sink, e);
        }
        try { return await AwaitCompletionAsync(executionId, sink, ct).ConfigureAwait(false); }
        finally { _executions.TryRemove(executionId, out _); }
    }

    /// <summary>The session's directory as the last finished execution reported it (a failed one too).</summary>
    public string? LastReportedCwd { get; private set; }

    private async Task<ExecutionResult> AwaitCompletionAsync(string executionId, ExecutionSink sink, CancellationToken ct)
    {
        JsonElement complete;
        using (ct.Register(() => _ = CancelExecutionQuietlyAsync(executionId)))
        {
            // No deadline: a command may run for days. It ends with its complete event, or with the host.
            complete = await sink.Done.Task.ConfigureAwait(false);
        }
        var exitCode = complete.TryGetProperty("exitCode", out var code) && code.TryGetInt32(out var c) ? c : 1;
        var cwd = complete.TryGetProperty("cwd", out var dir) ? dir.GetString() ?? "" : "";
        if (cwd.Length > 0) LastReportedCwd = cwd;
        if (complete.TryGetProperty("fault", out var fault) && fault.ValueKind == JsonValueKind.Object)
            throw MapFault(fault, ct);
        return new ExecutionResult(exitCode, cwd);
    }

    private async Task CancelExecutionQuietlyAsync(string executionId)
    {
        try { await _client.CallAsync("exec.cancel", new JsonObject { ["executionId"] = executionId }, ReadDeadline, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is RunspaceHostLostException or RunspaceHostCallException) { }
    }

    /// <summary>The exception the in-process path throws for this fault (so <c>DescribeExecFault</c> answers the same).</summary>
    private static Exception MapFault(JsonElement fault, CancellationToken ct)
    {
        var kind = fault.TryGetProperty("kind", out var k) ? k.GetString() : null;
        var message = fault.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        return kind switch
        {
            RunspaceHostProtocol.Errors.Cancelled => new OperationCanceledException(ct),
            RunspaceHostProtocol.Errors.CwdSync => new CwdSyncException(
                fault.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
                fault.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : ""),
            RunspaceHostProtocol.Errors.Busy => new RunspaceBusyException(),
            RunspaceHostProtocol.Errors.Stopping => new InvalidOperationException(SessionManagerInstance.StoppingMessage),
            RunspaceHostProtocol.Errors.Abandoned => new InvalidOperationException(SessionManagerInstance.RunspaceAbandonedMessage),
            "user" => new System.Management.Automation.RuntimeException(message),
            _ => new InvalidOperationException("the runspace host failed the command"),
        };
    }

    internal static Exception MapCallError(RunspaceHostCallException ex) => ex.Code switch
    {
        RunspaceHostProtocol.Errors.Busy => new RunspaceBusyException(),
        RunspaceHostProtocol.Errors.Stopping => new InvalidOperationException(SessionManagerInstance.StoppingMessage),
        RunspaceHostProtocol.Errors.Abandoned => new InvalidOperationException(SessionManagerInstance.RunspaceAbandonedMessage),
        RunspaceHostProtocol.Errors.Cancelled => new OperationCanceledException(),
        // A host older than this daemon that lacks a read answers like a busy runspace: every caller
        // of a read already handles that, and says to try again.
        RunspaceHostProtocol.Errors.UnknownMethod => new RunspaceBusyException(),
        RunspaceHostProtocol.Errors.TooLarge => new RunspaceAnswerTooLargeException(),
        _ => new InvalidOperationException("the runspace host failed the request"),
    };

    private void OnEvent(RunspaceHostEvent e)
    {
        if (e.Kind == RunspaceHostProtocol.Events.Job)
        {
            var what = e.Data.TryGetProperty("event", out var w) ? w.GetString() ?? "" : "";
            var job = e.Data.TryGetProperty("job", out var j) ? j.Deserialize<JobSnapshot>(RunspaceHostProtocol.Json) : null;
            if (job is not null) JobEvent?.Invoke(what, job);
            return;
        }
        if (e.ExecutionId is not { } id) return;
        lock (_lock)
        {
            if (_executions.TryGetValue(id, out var sink))
            {
                Deliver(sink, e);
                return;
            }
            // Not (yet) claimed: an adopter's running command whose stream began before the manager
            // that resumes it existed. Held, bounded; the oldest goes first past the bound.
            if (!_unclaimed.TryGetValue(id, out var held)) _unclaimed[id] = held = new Queue<RunspaceHostEvent>();
            held.Enqueue(e);
            while (held.Count > MaxHeldEvents) held.Dequeue();
        }
    }

    private static void Deliver(ExecutionSink sink, RunspaceHostEvent e)
    {
        switch (e.Kind)
        {
            case RunspaceHostProtocol.Events.Output:
                if (e.Data.Deserialize<OutputBlock>(RunspaceHostProtocol.Json) is { } block) sink.OnOutput(block);
                break;
            case RunspaceHostProtocol.Events.Object:
                if (e.Data.Deserialize<ObjectData>(RunspaceHostProtocol.Json) is { } obj) sink.OnObject(PlainJson.Normalize(obj));
                break;
            case RunspaceHostProtocol.Events.Error:
                sink.OnError(e.Data.ValueKind == JsonValueKind.String ? e.Data.GetString() ?? "" : e.Data.GetRawText());
                break;
            case RunspaceHostProtocol.Events.Xray:
                if (sink.OnXray is { } xray && e.Data.Deserialize<BeagleTerm.PowerShell.Xray.XrayReport>(RunspaceHostProtocol.Json) is { } report)
                    xray(report with { Stages = report.Stages.Select(s => s with { Samples = PlainJson.Normalize(s.Samples) }).ToList() });
                break;
            case RunspaceHostProtocol.Events.Complete:
                sink.Done.TrySetResult(e.Data);
                break;
        }
    }

    // ---- reads and writes --------------------------------------------------------------------

    private JsonNode? Call(string method, JsonObject? args, TimeSpan? deadline = null, CancellationToken ct = default)
    {
        try { return _client.CallAsync(method, args, deadline ?? ReadDeadline, ct).GetAwaiter().GetResult(); }
        catch (RunspaceHostCallException ex) { throw MapCallError(ex); }
    }

    private async Task<JsonNode?> CallAsync(string method, JsonObject? args, TimeSpan? deadline = null, CancellationToken ct = default)
    {
        try { return await _client.CallAsync(method, args, deadline ?? ReadDeadline, ct).ConfigureAwait(false); }
        catch (RunspaceHostCallException ex) { throw MapCallError(ex); }
    }

    private static T? As<T>(JsonNode? node) => RunspaceHostProtocol.FromNode<T>(node);

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    public void Cancel() => Call("cancel", null);

    public async Task RunInternalAsync(string script, Action<OutputBlock> onOutput, Action<string> onError, TimeSpan wait, CancellationToken ct)
    {
        var reply = await CallAsync("internal", new JsonObject { ["script"] = script, ["waitMs"] = (long)wait.TotalMilliseconds },
            Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        foreach (var o in As<List<OutputBlock>>(reply?["outputs"]) ?? []) onOutput(o);
        foreach (var e in As<List<string>>(reply?["errors"]) ?? []) onError(e);
    }

    public TabCompletionResult? GetCompletions(string input, int cursor, CancellationToken ct) =>
        As<TabCompletionResult>(Call("completions", new JsonObject { ["input"] = input, ["cursor"] = cursor }, ct: ct));

    public List<ObjectData> GetChildren(string path, string? rows = null) =>
        PlainJson.Normalize(As<List<ObjectData>>(Call("children", new JsonObject { ["path"] = path, ["rows"] = rows })) ?? []);

    public CommandHelpAtCursor GetCommandHelp(string input, int cursor, CancellationToken ct) =>
        As<CommandHelpAtCursor>(Call("help", new JsonObject { ["input"] = input, ["cursor"] = cursor }, ct: ct)) ?? new CommandHelpAtCursor();

    public BeagleTerm.PowerShell.Assist.CommandExplanation ExplainLine(string line, CancellationToken ct) =>
        As<BeagleTerm.PowerShell.Assist.CommandExplanation>(Call("explain", new JsonObject { ["line"] = line }, ct: ct))
        ?? new BeagleTerm.PowerShell.Assist.CommandExplanation();

    public BeagleTerm.PowerShell.Forms.CommandFormSchema? ReadCommandForm(string name, IReadOnlyList<string>? positional, CancellationToken ct) =>
        As<BeagleTerm.PowerShell.Forms.CommandFormSchema>(Call("form.read",
            new JsonObject { ["name"] = name, ["positional"] = positional is null ? null : Strings(positional) }, ct: ct));

    public (BeagleTerm.PowerShell.Forms.CommandFormSchema? Form, Dictionary<string, object?> Values, bool FromSelection) ReadCommandFormForLine(
        string line, CancellationToken ct)
    {
        var reply = Call("form.forLine", new JsonObject { ["line"] = line }, ct: ct);
        var form = As<BeagleTerm.PowerShell.Forms.CommandFormSchema>(reply?["form"]);
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (reply?["values"] is JsonObject v)
            foreach (var (k, node) in v) values[k] = PlainJson.ToPlain(node is null ? default : JsonSerializer.SerializeToElement(node));
        return (form, values, reply?["fromSelection"]?.GetValue<bool>() == true);
    }

    public BeagleTerm.PowerShell.Forms.FormBuild? BuildCommandLine(string name, string? setName, IReadOnlyDictionary<string, JsonElement> values)
    {
        var map = new JsonObject();
        foreach (var (k, v) in values) map[k] = JsonNode.Parse(v.GetRawText());
        return As<BeagleTerm.PowerShell.Forms.FormBuild>(Call("form.build", new JsonObject { ["name"] = name, ["setName"] = setName, ["values"] = map }));
    }

    public object? GetVariableValue(string name) =>
        As<VariableWire>(Call("var.get", new JsonObject { ["name"] = name }))?.ToValue();

    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects() =>
        (As<Dictionary<string, ObjectData>>(Call("screen.objects", null)) ?? new())
            .ToDictionary(p => p.Key, p => PlainJson.Normalize(p.Value), StringComparer.Ordinal);

    public CommandAliasResolver.PtyRoutingDecision ResolveCommandForPty(string command, CancellationToken ct)
    {
        var reply = Call("pty.resolve", new JsonObject { ["command"] = command }, PtyResolveDeadline, ct);
        return new CommandAliasResolver.PtyRoutingDecision(
            reply?["usePty"]?.GetValue<bool>() == true,
            reply?["expandedCommand"]?.GetValue<string>(),
            As<List<string>>(reply?["argv"]));
    }

    public IReadOnlyList<string>? ResolveLaunch(string command, string? cwd, CancellationToken ct) =>
        As<List<string>>(Call("launch.resolve", new JsonObject { ["command"] = command, ["cwd"] = cwd }, ct: ct));

    /// <summary>The session's aliases. A host started by an older server has no such call, and answers as a busy one does.</summary>
    public SessionCommandAliases CommandAliases(CancellationToken ct) =>
        As<SessionCommandAliases>(Call("aliases", null, ct: ct)) is { } read
            // The wire does not carry how names compare.
            ? new SessionCommandAliases(read.Bash, new Dictionary<string, string>(read.PowerShell, StringComparer.OrdinalIgnoreCase))
            : SessionCommandAliases.None;

    public string? TranspileBash(string command) =>
        Call("transpile", new JsonObject { ["command"] = command })?.GetValue<string>();

    public (string? Failure, string Cwd) SyncCwd(string path)
    {
        var reply = Call("cwd.sync", new JsonObject { ["path"] = path });
        return (reply?["failure"]?.GetValue<string>(), reply?["cwd"]?.GetValue<string>() ?? "");
    }

    public RunspaceHostInfo ReadInfo() => As<RunspaceHostInfo>(Call("info", null)) ?? Info;

    public Dictionary<string, string> GetEnvironmentVariables() => As<Dictionary<string, string>>(Call("env.snapshot", null)) ?? new();
    public Dictionary<string, string> GetEnvironmentOverlay() => As<Dictionary<string, string>>(Call("env.overlay", null)) ?? new();
    public Dictionary<string, string?> SnapshotEnvironmentOverlay() => As<Dictionary<string, string?>>(Call("env.launchOverlay", null)) ?? new();
    public string? GetEnvironmentValue(string name) => Call("env.get", new JsonObject { ["name"] = name })?.GetValue<string>();
    public bool SetEnvironmentVariable(string name, string value) => Call("env.set", new JsonObject { ["name"] = name, ["value"] = value })?.GetValue<bool>() == true;
    public bool DeleteEnvironmentVariable(string name) => Call("env.delete", new JsonObject { ["name"] = name })?.GetValue<bool>() == true;

    public (int Count, IReadOnlyList<string> Missing) SetSelection(IReadOnlyList<string> rowIds)
    {
        var reply = Call("grid.select", new JsonObject { ["rowIds"] = Strings(rowIds) });
        return (reply?["count"]?.GetValue<int>() ?? 0, As<List<string>>(reply?["missing"]) ?? []);
    }

    public Dictionary<string, IReadOnlyList<EditableProperty>> GetEditableCells(IReadOnlyList<string> rowIds) =>
        (As<Dictionary<string, List<EditableProperty>>>(Call("grid.editable", new JsonObject { ["rowIds"] = Strings(rowIds) })) ?? new())
            .ToDictionary(p => p.Key, p => (IReadOnlyList<EditableProperty>)p.Value, StringComparer.Ordinal);

    public (BeagleTerm.PowerShell.Styling.StyledRender Render, IReadOnlyList<string> Missing) RenderStyled(
        IReadOnlyList<string> rowIds, IReadOnlyList<string> columns, string? css)
    {
        var reply = Call("grid.render", new JsonObject { ["rowIds"] = Strings(rowIds), ["columns"] = Strings(columns), ["css"] = css });
        return (As<BeagleTerm.PowerShell.Styling.StyledRender>(reply?["render"]) ?? new("", 0, false),
            As<List<string>>(reply?["missing"]) ?? []);
    }

    public EditPlan PlanCellEdit(string rowId, string property, string? value) =>
        As<EditPlan>(Call("grid.plan", new JsonObject { ["rowId"] = rowId, ["property"] = property, ["value"] = value }))
        ?? EditPlan.No("The object could not be read");

    public List<JobSnapshot> ListJobs() => As<List<JobSnapshot>>(Call("jobs.list", null)) ?? [];

    private static JsonObject JobRef(Guid? instanceId, int? id) => new()
    {
        ["instanceId"] = instanceId?.ToString(),
        ["id"] = instanceId is null ? id : null,
    };

    public (JobSnapshot Job, JobOutputSnapshot Output)? ReadJobOutput(Guid? instanceId, int? id, JobOutputCursor? after, bool keep)
    {
        var args = JobRef(instanceId, id);
        if (after is { } c) args["after"] = new JsonObject { ["output"] = c.Output, ["errors"] = c.Errors, ["warnings"] = c.Warnings };
        args["keep"] = keep;
        var reply = Call("jobs.output", args);
        if (reply is null) return null;
        var job = As<JobSnapshot>(reply["job"]);
        var output = As<JobOutputSnapshot>(reply["output"]);
        if (job is null || output is null) return null;
        return (job, output with { Output = output.Output.Select(PlainJson.ToPlain).ToList() });
    }

    public (string InstanceId, bool Success)? StopJob(Guid? instanceId, int? id) => JobAction("jobs.stop", JobRef(instanceId, id));

    public (string InstanceId, bool Success)? MarkJobSeen(Guid? instanceId, int? id) => JobAction("jobs.seen", JobRef(instanceId, id));

    public (string InstanceId, bool Success)? RemoveJob(Guid? instanceId, int? id, bool force)
    {
        var args = JobRef(instanceId, id);
        args["force"] = force;
        return JobAction("jobs.remove", args);
    }

    private (string, bool)? JobAction(string method, JsonObject args)
    {
        var reply = Call(method, args);
        return reply is null ? null : (reply["instanceId"]?.GetValue<string>() ?? "", reply["success"]?.GetValue<bool>() == true);
    }

    // ---- lifetime ------------------------------------------------------------------------------

    /// <summary>
    /// Stops handing events on (a live upgrade's freeze): the timeline ends at <see cref="NextSeq"/>, and
    /// a running command's output waits in the host for whoever resumes.
    /// </summary>
    public void Freeze() => _client.Freeze();

    /// <summary>
    /// A handover failed: take the session back from wherever it went, resuming at the seq this side
    /// froze at. Events the adopter may have applied meanwhile die with its timeline.
    /// </summary>
    public async Task ThawAsync(CancellationToken ct)
    {
        var from = _client.NextSeq;
        var old = _client;
        old.OnClosed = null;
        var fresh = await RunspaceHostClient.ConnectAsync(old.PipeName, from, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        await old.DisposeAsync().ConfigureAwait(false);
        if (fresh is null)
        {
            ReportLost("the PowerShell host did not answer after a failed upgrade");
            return;
        }
        lock (_lock) _client = fresh;
        Bind(fresh);
    }

    /// <summary>Lets go of the host without ending it: its session now belongs to a successor.</summary>
    public async Task DetachAsync()
    {
        Interlocked.Exchange(ref _detached, 1);
        _client.OnClosed = null;
        await _client.DisposeAsync().ConfigureAwait(false);
        Ended();
    }

    /// <summary>Ends the session: the host answers, stops its runspace and exits. Killed if it does not.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _detached, 1) == 1) return;
        _client.OnClosed = null;
        try { await _client.CallAsync("stop", null, StopDeadline, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is RunspaceHostLostException or RunspaceHostCallException) { }
        await _client.DisposeAsync().ConfigureAwait(false);
        await EnsureExitedAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        BeagleTerm.Utilities.HostPipeEndpoint.Remove(PipeName);
        FailOpenExecutions("the PowerShell session was stopped");
        Ended();
    }

    /// <summary>
    /// Ends the host process at once (a stop that could not take the runspace back): its executions
    /// fail with the reason, and the session is finished.
    /// </summary>
    public void Kill()
    {
        if (Interlocked.Exchange(ref _detached, 1) == 1) return;
        _client.OnClosed = null;
        var process = _process ?? TryGetProcess(HostPid);
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        BeagleTerm.Utilities.HostPipeEndpoint.Remove(PipeName);
        _ = _client.DisposeAsync().AsTask();
        FailOpenExecutions("the PowerShell session was stopped while a command would not stop");
        Ended();
    }

    private async Task EnsureExitedAsync(TimeSpan grace)
    {
        var process = _process ?? TryGetProcess(HostPid);
        if (process is null) return;
        try
        {
            using var wait = new CancellationTokenSource(grace);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ServerLog.Log($"ps-host: pid {HostPid} did not exit after stop; killing it", "ps-host");
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        catch (InvalidOperationException) { }
    }

    private static Process? TryGetProcess(int pid)
    {
        if (pid <= 0) return null;
        try { return Process.GetProcessById(pid); } catch { return null; }
    }

    private void OnClosed(RunspaceHostClient client)
    {
        if (Volatile.Read(ref _detached) == 1 || !ReferenceEquals(client, _client)) return;
        // Taken by another daemon is not death: a live upgrade's successor, or a second daemon on
        // this instance. Either way this one no longer has the runspace.
        if (client.WasTaken) ReportLost("the PowerShell session was taken over by another session server", kill: false);
        else ReportLost(ExitDescription());
    }

    private string ExitDescription()
    {
        var process = _process ?? TryGetProcess(HostPid);
        try
        {
            if (process is not null && process.WaitForExit(500))
                return $"the PowerShell host process for this session ended (exit code {process.ExitCode})";
        }
        catch { }
        return "the PowerShell host process for this session stopped answering";
    }

    private void ReportLost(string reason, bool kill = true)
    {
        if (Interlocked.Exchange(ref _lost, 1) == 1) return;
        ServerLog.Log($"ps-host: session {SessionId[..Math.Min(8, SessionId.Length)]} lost its runspace host (pid {HostPid}): {reason}", "ps-host");
        FailOpenExecutions(reason);
        Ended();
        try { Lost?.Invoke(this, reason); }
        catch (Exception ex) { ServerLog.Log($"ps-host: a Lost handler threw: {ex.GetType().Name}", "ps-host"); }
        if (!kill) return;
        if (_process is null && TryGetProcess(HostPid) is { } p)
        {
            // It may still run (it stopped answering): it must not keep the runspace it no longer serves.
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
        else if (_process is { HasExited: false } own)
        {
            try { own.Kill(entireProcessTree: true); } catch { }
        }
        BeagleTerm.Utilities.HostPipeEndpoint.Remove(PipeName);
    }

    private void FailOpenExecutions(string reason)
    {
        foreach (var (_, sink) in _executions)
            sink.Done.TrySetException(new RunspaceHostLostException(reason));
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _detached) == 1) return;
        await StopAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// A read whose answer is larger than the runspace link carries (<see cref="RunspaceHostProtocol.Errors.TooLarge"/>:
/// over <see cref="RunspaceHostProtocol.MaxReplyBytes"/>, which this daemon takes in parts). Its message is safe to
/// show a client and names the limit: callers answer with it rather than letting the dispatcher scrub it to
/// "Internal error", which said nothing about why a folder did not open.
/// </summary>
internal sealed class RunspaceAnswerTooLargeException : InvalidOperationException
{
    public static readonly string UserMessage =
        $"The answer is too large to send from the session's runspace host: {RunspaceHostProtocol.MaxReplyBytes / (1024 * 1024)} MB is the most one answer can carry";
    public RunspaceAnswerTooLargeException() : base(UserMessage) { }
}
