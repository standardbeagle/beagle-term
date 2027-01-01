using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Sessions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// The runspace host (docs/design/live-upgrade.md §11): one process, one PowerShell session. It holds an
/// ordinary in-process <see cref="SessionManagerInstance"/> — the same code that runs a runspace inside
/// the daemon, so the exec gate, the exit-code capture, <c>syncCwd</c>, grid selection and the forms cache
/// behave exactly as they always have — and serves its runspace methods to one daemon at a time over a
/// current-user-only pipe.
///
/// <para>A client that goes away only detaches: the session, and any command it is running, carry on.
/// The next client resumes the execution stream from the last <c>seq</c> it applied
/// (<see cref="RunspaceEventRing"/>). Only <c>stop</c> ends the session — or no client at all for
/// <see cref="OrphanTimeout"/>, which is a daemon that crashed and can never come back for it.</para>
/// </summary>
internal sealed class RunspaceHostServer
{
    /// <summary>The client id the host's own manager runs under (it has no clients of its own).</summary>
    internal const string ClientId = "ps-host";

    private readonly string _pipeName;
    private readonly string _sessionId;
    private readonly string? _defaultPsBashRc;
    private readonly int _protocol;
    private readonly string[] _features;
    private readonly RunspaceEventRing _ring;
    private readonly TaskCompletionSource<SessionManagerInstance> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _executions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _calls = new();
    private readonly EventSubscriptionTracker _jobEvents = new(m => ServerLog.Log(m, "ps-host"));
    private Connection? _current;
    private RunningExecution? _running;
    private DateTime _unheldSince = DateTime.UtcNow;
    private int _exitCode;

    public RunspaceHostServer(string pipeName, string sessionId, string? defaultPsBashRc, TimeSpan orphanTimeout,
        int? advertiseProtocol = null, string[]? advertiseFeatures = null, long ringBytes = RunspaceEventRing.DefaultMaxBytes)
    {
        _pipeName = pipeName;
        _sessionId = sessionId;
        _defaultPsBashRc = defaultPsBashRc;
        OrphanTimeout = orphanTimeout;
        _protocol = advertiseProtocol ?? RunspaceHostProtocol.Version;
        _features = advertiseFeatures ?? RunspaceHostProtocol.Features.All;
        _ring = new RunspaceEventRing(ringBytes);
    }

    public TimeSpan OrphanTimeout { get; }

    /// <summary>Builds the runspace, serves until <c>stop</c> or the orphan timeout, and returns the exit code.</summary>
    public async Task<int> RunAsync()
    {
        var build = new Thread(BuildSession) { IsBackground = true, Name = "ps-host-build" };
        build.Start();
        var accept = AcceptLoopAsync(_stop.Token);
        var orphan = OrphanWatchAsync(_stop.Token);
        try { await Task.Delay(Timeout.Infinite, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        try { await Task.WhenAll(accept, orphan).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        if (_ready.Task.IsCompletedSuccessfully)
        {
            var sm = _ready.Task.Result;
            try { await sm.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"ps-host: stop did not finish: {ex.GetType().Name}", "ps-host"); }
            try { sm.Dispose(); } catch { }
        }
        _jobEvents.Dispose();
        return _exitCode;
    }

    private void BuildSession()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var sm = new SessionManagerInstance(_sessionId, ClientId, ConnectionKind.Local, null, _defaultPsBashRc) { RecordsHistory = false };
            WireJobs(sm);
            ServerLog.Log($"ps-host {_sessionId[..8]}: runspace built in {sw.ElapsedMilliseconds}ms", "ps-host");
            WarmCompletions(sm);
            _ready.TrySetResult(sm);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"ps-host {_sessionId[..8]}: the runspace could not be built: {ex.GetType().Name}: {ex.Message}", "ps-host");
            _ready.TrySetException(ex);
            _exitCode = 4;
            _stop.Cancel();
            return;
        }
    }

    /// <summary>
    /// The first Tab's cost is per process (module analysis), paid BEFORE the host is ready: welcome
    /// waits for it, so no session ever meets it. It used to run after, on the session's own runspace under
    /// its gate, and a read in that window (CI: 4.2-5.6s) waited its 2s budget and was told "busy" by a
    /// session nobody had typed into. Stopping it does not help: <c>Stop</c> on a TabExpansion2 in module
    /// analysis returns only when the analysis does. This is the in-daemon rule too: the daemon warms a
    /// host before any session is given it (<see cref="PowerShellHost.WarmCompletions"/>). A failure costs
    /// the warm-up alone, never the session.
    /// </summary>
    private void WarmCompletions(SessionManagerInstance sm)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var warmed = sm.WarmCompletionsIfIdle(PowerShellWarmup.MaxWait);
            ServerLog.Log($"ps-host {_sessionId[..8]}: completion warm-up {(warmed is null ? "skipped (busy)" : $"done in {sw.ElapsedMilliseconds}ms ({warmed})")}", "ps-host");
            MemoryTrim.Schedule("ps-host built");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"ps-host {_sessionId[..8]}: completion warm-up failed: {ex.GetType().Name}", "ps-host");
        }
    }

    private void WireJobs(SessionManagerInstance sm)
    {
        var jobs = sm.JobManager;
        Action<BeagleJob> created = j => EmitJob("created", JobSnapshot.Of(j));
        Action<BeagleJob> changed = j => EmitJob("stateChanged", JobSnapshot.Of(j));
        Action<Guid> removed = id => EmitJob("removed", new JobSnapshot(0, id, "", "Removed", false, null, null, null));
        Action<int, Guid> output = (id, instance) => EmitJob("outputAvailable", new JobSnapshot(id, instance, "", "", true, null, null, null));
        _jobEvents.Track(() => jobs.JobCreated += created, () => jobs.JobCreated -= created);
        _jobEvents.Track(() => jobs.JobStateChanged += changed, () => jobs.JobStateChanged -= changed);
        _jobEvents.Track(() => jobs.JobRemoved += removed, () => jobs.JobRemoved -= removed);
        _jobEvents.Track(() => jobs.JobOutputAvailable += output, () => jobs.JobOutputAvailable -= output);
    }

    private void EmitJob(string what, JobSnapshot job) =>
        Emit(null, RunspaceHostProtocol.Events.Job, new { @event = what, job });

    /// <summary>Appends one event to the stream. The frame carries its own seq, so it is built under the ring's lock.</summary>
    private long Emit<T>(string? executionId, string kind, T data)
    {
        try { return _ring.Append(seq => RunspaceFrames.Event(seq, executionId, kind, data)); }
        catch (ArgumentException) when (kind != RunspaceHostProtocol.Events.Error)
        {
            // One row over the frame limit (8 MB of JSON) must not end the command that produced it.
            return _ring.Append(seq => RunspaceFrames.Event(seq, executionId, RunspaceHostProtocol.Events.Error,
                $"A {kind} too large to send ({RunspaceHostProtocol.MaxFrameBytes / (1024 * 1024)} MB or more) was left out"));
        }
    }

    // ---- connections -----------------------------------------------------------------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var server = Listen();
        while (server is not null)
        {
            try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch
            {
                var failed = server;
                server = ct.IsCancellationRequested ? null : Listen();
                await failed.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            // The next instance listens before this client is served, as in the PTY host (PtyHostServer.RunAsync): the
            // last instance to close takes the connects waiting on the socket along.
            var accepted = server;
            server = Listen();
            _ = new Connection(this, accepted).RunAsync(ct);
        }
    }

    /// <summary>The next pipe instance; null, with the host told to stop, when there can be none.</summary>
    private NamedPipeServerStream? Listen()
    {
        try
        {
            return new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"ps-host: cannot listen on {_pipeName}: {ex.GetType().Name}: {ex.Message}", "ps-host");
            _exitCode = 3;
            _stop.Cancel();
            return null;
        }
    }

    private async Task OrphanWatchAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(OrphanTimeout.TotalSeconds / 4, 0.2, 15)), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            DateTime since;
            lock (_lock)
            {
                if (_current is not null) continue;
                since = _unheldSince;
            }
            if (DateTime.UtcNow - since < OrphanTimeout) continue;
            ServerLog.Log($"ps-host {_sessionId[..8]}: no session server for {OrphanTimeout.TotalSeconds:0}s; ending the session", "ps-host");
            _stop.Cancel();
            return;
        }
    }

    /// <summary>Makes <paramref name="connection"/> the holder; the previous one is told it was taken.</summary>
    private void Take(Connection connection)
    {
        Connection? previous;
        lock (_lock)
        {
            previous = _current;
            _current = connection;
        }
        if (previous is not null && !ReferenceEquals(previous, connection)) previous.Displace();
    }

    private void Release(Connection connection)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_current, connection)) return;
            _current = null;
            _unheldSince = DateTime.UtcNow;
        }
    }

    private bool Holds(Connection connection)
    {
        lock (_lock) return ReferenceEquals(_current, connection);
    }

    /// <summary>One client's pipe: its reader, and one writer that sends replies first and then the stream from its cursor.</summary>
    private sealed class Connection(RunspaceHostServer host, NamedPipeServerStream pipe)
    {
        private readonly Channel<byte[]> _control = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        private static readonly byte[] Wake = [];
        private readonly CancellationTokenSource _closed = new();
        private long _cursor = -1; // < 0 until hello: nothing of the stream is sent before
        private int _displaced;
        private volatile bool _replyParts; // hello {accepts} listed reply-parts

        public async Task RunAsync(CancellationToken serverStop)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverStop, _closed.Token);
            var writer = WriteLoopAsync(linked.Token);
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var frame = await PtyHostFrames.ReadAsync(pipe, linked.Token).ConfigureAwait(false);
                    if (frame is null) break;
                    if (frame.Value.Kind != PtyHostProtocol.KindControl) continue;
                    JsonObject message;
                    try { message = frame.Value.Control(); }
                    catch (JsonException) { continue; }
                    await HandleAsync(message, linked.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException) { }
            finally
            {
                host.Release(this);
                _closed.Cancel();
                try { await writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                try { await pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        /// <summary>Another client said hello: tell this one, then close its pipe.</summary>
        public void Displace()
        {
            if (Interlocked.Exchange(ref _displaced, 1) == 1) return;
            Send(new JsonObject { ["op"] = RunspaceHostProtocol.Ops.Taken });
            _ = Task.Run(async () =>
            {
                await Task.Delay(200).ConfigureAwait(false);
                _closed.Cancel();
            });
        }

        public void Send(JsonObject message) => _control.Writer.TryWrite(RunspaceFrames.Control(message));

        private async Task HandleAsync(JsonObject message, CancellationToken ct)
        {
            var op = message["op"]?.GetValue<string>();
            switch (op)
            {
                case RunspaceHostProtocol.Ops.Hello:
                    await HelloAsync(message, ct).ConfigureAwait(false);
                    break;
                case RunspaceHostProtocol.Ops.Call:
                    if (!host.Holds(this)) break; // a displaced client's late calls go nowhere
                    var id = message["id"]?.GetValue<long>() ?? 0;
                    var method = message["method"]?.GetValue<string>() ?? "";
                    var args = message["args"] as JsonObject ?? new JsonObject();
                    var cts = new CancellationTokenSource();
                    host._calls[id] = cts;
                    _ = Task.Run(async () =>
                    {
                        JsonObject reply;
                        try
                        {
                            var result = await host.CallAsync(method, args, cts.Token).ConfigureAwait(false);
                            reply = new JsonObject { ["op"] = RunspaceHostProtocol.Ops.Reply, ["id"] = id, ["result"] = result };
                        }
                        catch (Exception ex)
                        {
                            var (code, text) = Describe(method, ex);
                            reply = ErrorReply(id, code, text);
                        }
                        finally
                        {
                            host._calls.TryRemove(id, out _);
                            cts.Dispose();
                        }
                        SendReply(id, method, reply);
                    }, CancellationToken.None);
                    break;
                case RunspaceHostProtocol.Ops.Cancel:
                    if (message["id"]?.GetValue<long>() is { } cancelId && host._calls.TryGetValue(cancelId, out var call))
                        try { call.Cancel(); } catch (ObjectDisposedException) { }
                    break;
            }
        }

        /// <summary>
        /// Every call is answered. A reply over one frame goes in <see cref="RunspaceHostProtocol.Ops.ReplyPart"/>
        /// frames to a daemon that takes them, else as <see cref="RunspaceHostProtocol.Errors.TooLarge"/>. It used
        /// to be framed by <see cref="Send"/>, whose "frame too large" threw out of the call's task: the reply
        /// was never sent, and the daemon waited out its deadline and took the host for lost. A directory of a
        /// few thousand entries is such a reply (CI's shared temp directory, ~4,500).
        /// </summary>
        private void SendReply(long id, string method, JsonObject reply)
        {
            byte[] json;
            try { json = Encoding.UTF8.GetBytes(reply.ToJsonString(RunspaceHostProtocol.Json)); }
            catch (Exception ex)
            {
                var (code, text) = Internal(method, ex);
                Send(ErrorReply(id, code, text));
                return;
            }
            if (RunspaceFrames.Fits(json.Length))
            {
                _control.Writer.TryWrite(RunspaceFrames.Wrap(json));
                return;
            }
            if (_replyParts && json.Length <= RunspaceHostProtocol.MaxReplyBytes)
            {
                // In order, from this one thread: parts of concurrent replies may interleave, each carries its id.
                for (var offset = 0; offset < json.Length; offset += RunspaceHostProtocol.ReplyPartBytes)
                {
                    var length = Math.Min(RunspaceHostProtocol.ReplyPartBytes, json.Length - offset);
                    Send(new JsonObject
                    {
                        ["op"] = RunspaceHostProtocol.Ops.ReplyPart, ["id"] = id,
                        ["data"] = Convert.ToBase64String(json, offset, length),
                        ["last"] = offset + length >= json.Length,
                    });
                }
                return;
            }
            ServerLog.Log($"ps-host: the answer to {method} is {json.Length} bytes, more than this link carries", "ps-host");
            Send(ErrorReply(id, RunspaceHostProtocol.Errors.TooLarge, "the answer is too large to send"));
        }

        private static JsonObject ErrorReply(long id, string code, string message) => new()
        {
            ["op"] = RunspaceHostProtocol.Ops.Reply, ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };

        private async Task HelloAsync(JsonObject hello, CancellationToken ct)
        {
            _replyParts = hello["accepts"] is JsonArray accepts
                && accepts.Any(a => a?.GetValueKind() == JsonValueKind.String && a.GetValue<string>() == RunspaceHostProtocol.Accepts.ReplyParts);
            var min = hello["minProtocol"]?.GetValue<int>() ?? 1;
            var max = hello["maxProtocol"]?.GetValue<int>() ?? 1;
            // Answered once the runspace exists: welcome is also "ready", and it carries what the
            // daemon reports about the session (its cwd, its PowerShell version).
            SessionManagerInstance sm;
            try { sm = await host._ready.Task.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Send(new JsonObject
                {
                    ["op"] = RunspaceHostProtocol.Ops.Welcome, ["protocol"] = host._protocol,
                    ["error"] = "the runspace could not be built",
                });
                return;
            }
            host.Take(this);
            var running = host._running;
            var nextSeq = host._ring.NextSeq;
            var info = HostInfo(sm);
            var welcome = new JsonObject
            {
                ["op"] = RunspaceHostProtocol.Ops.Welcome,
                ["protocol"] = host._protocol,
                ["features"] = new JsonArray(host._features.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
                ["pid"] = Environment.ProcessId,
                ["sessionId"] = host._sessionId,
                ["nextSeq"] = nextSeq,
                ["firstSeq"] = host._ring.FirstSeq,
                ["running"] = running is null ? null : RunspaceHostProtocol.ToNode(running),
                ["info"] = RunspaceHostProtocol.ToNode(info),
                ["acceptsProtocol"] = new JsonArray(min, max),
            };
            Send(welcome);
            // The stream starts after welcome: from where the client says it stopped, or from now.
            var from = hello["from"]?.GetValue<long>() is { } f && f > 0 ? f : nextSeq;
            Volatile.Write(ref _cursor, from);
            _control.Writer.TryWrite(Wake); // the writer may be parked on the control queue alone
        }

        private async Task WriteLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    while (_control.Reader.TryRead(out var frame))
                        if (frame.Length > 0) await pipe.WriteAsync(frame, ct).ConfigureAwait(false);

                    var cursor = Volatile.Read(ref _cursor);
                    if (cursor > 0 && Volatile.Read(ref _displaced) == 0)
                    {
                        var (frames, next, lost) = host._ring.Read(cursor);
                        if (lost is { } gap)
                        {
                            await pipe.WriteAsync(RunspaceFrames.Control(new JsonObject
                            {
                                ["op"] = RunspaceHostProtocol.Ops.Gap, ["from"] = gap.From, ["to"] = gap.To,
                            }), ct).ConfigureAwait(false);
                        }
                        foreach (var f in frames) await pipe.WriteAsync(f, ct).ConfigureAwait(false);
                        Interlocked.CompareExchange(ref _cursor, next, cursor);
                        if (frames.Count > 0) continue;
                    }

                    var events = cursor > 0 ? host._ring.WaitAsync(Volatile.Read(ref _cursor), ct) : Task.Delay(Timeout.Infinite, ct);
                    var control = _control.Reader.WaitToReadAsync(ct).AsTask();
                    await Task.WhenAny(events, control).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                // Flush what is left of the replies (a stop's reply is the last thing the host says).
                try
                {
                    while (_control.Reader.TryRead(out var frame))
                        if (frame.Length > 0) await pipe.WriteAsync(frame).AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    await pipe.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private static RunspaceHostInfo HostInfo(SessionManagerInstance sm)
    {
        var env = sm.GetEnvironmentInfo();
        return new RunspaceHostInfo
        {
            PsVersion = env.PsVersion,
            Cwd = sm.Cwd,
            HostName = sm.Host.Name,
            PsBashLoaded = sm.Host.PsBashModuleLoaded,
            PsBashError = sm.Host.PsBashLoadError,
            PsBashRcSource = sm.PsBashRcSource,
            LoginShell = sm.ShellConfig.LoginShell,
            ShellVersion = sm.ShellConfig.ShellVersion,
        };
    }

    /// <summary>The error code and text a failed call answers (the daemon maps the code back to the in-process exception).</summary>
    private static (string Code, string Message) Describe(string method, Exception ex) => ex switch
    {
        RunspaceBusyException => (RunspaceHostProtocol.Errors.Busy, RunspaceBusyException.UserMessage),
        CwdSyncException => (RunspaceHostProtocol.Errors.CwdSync, ex.Message),
        OperationCanceledException => (RunspaceHostProtocol.Errors.Cancelled, "cancelled"),
        InvalidOperationException when ex.Message == SessionManagerInstance.StoppingMessage => (RunspaceHostProtocol.Errors.Stopping, ex.Message),
        InvalidOperationException when ex.Message == SessionManagerInstance.RunspaceAbandonedMessage => (RunspaceHostProtocol.Errors.Abandoned, ex.Message),
        UnknownMethodException => (RunspaceHostProtocol.Errors.UnknownMethod, $"unknown method {method}"),
        ArgumentException or FormatException or JsonException or KeyNotFoundException => (RunspaceHostProtocol.Errors.BadRequest, "bad arguments"),
        _ => Internal(method, ex),
    };

    private static (string, string) Internal(string method, Exception ex)
    {
        ServerLog.Log($"ps-host: {method} failed: {ex.GetType().Name}: {ex.Message}", "ps-host");
        return (RunspaceHostProtocol.Errors.Internal, "internal error");
    }

    private sealed class UnknownMethodException : Exception;

    // ---- calls -----------------------------------------------------------------------------

    private async Task<JsonNode?> CallAsync(string method, JsonObject a, CancellationToken ct)
    {
        var sm = await _ready.Task.ConfigureAwait(false);
        static string S(JsonObject a, string name) => a[name]?.GetValue<string>() ?? throw new ArgumentException(name);
        static string? O(JsonObject a, string name) => a[name]?.GetValue<string>();
        static int I(JsonObject a, string name) => a[name]?.GetValue<int>() ?? 0;
        static List<string> L(JsonObject a, string name) =>
            (a[name] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").ToList() ?? [];
        JsonNode? N<T>(T value) => RunspaceHostProtocol.ToNode(value);

        switch (method)
        {
            case "exec":
                return StartExecution(sm, S(a, "executionId"), S(a, "command"), O(a, "syncCwd"), a["xray"]?.GetValue<bool>() == true,
                    a["bashMode"]?.GetValue<bool>() == true, O(a, "rows") == ListingRows.Listing);
            case "exec.cancel":
            {
                var running = _executions.TryGetValue(S(a, "executionId"), out var cts);
                if (running) try { cts!.Cancel(); } catch (ObjectDisposedException) { }
                return N(new { running });
            }
            case "cancel":
                sm.Cancel();
                return N(new { ok = true });
            case "internal":
            {
                var outputs = new List<OutputBlock>();
                var errors = new List<string>();
                await sm.RunInternalAsync(S(a, "script"), o => { lock (outputs) outputs.Add(o); }, e => { lock (errors) errors.Add(e); },
                    TimeSpan.FromMilliseconds(Math.Max(0, I(a, "waitMs"))), ct).ConfigureAwait(false);
                return N(new { outputs, errors });
            }
            case "completions":
                return N(sm.GetCompletions(S(a, "input"), I(a, "cursor"), ct) as TabCompletionResult);
            case "children":
                return N(sm.GetChildren(S(a, "path"), O(a, "rows")));
            case "help":
                return N(sm.GetCommandHelp(S(a, "input"), I(a, "cursor"), ct));
            case "explain":
                return N(sm.ExplainLine(S(a, "line"), ct));
            case "form.read":
                return N(sm.ReadCommandForm(S(a, "name"), a["positional"] is JsonArray ? L(a, "positional") : null, ct));
            case "form.forLine":
            {
                var (form, values, fromSelection) = sm.ReadCommandFormForLine(S(a, "line"), ct);
                return N(new { form, values, fromSelection });
            }
            case "form.build":
            {
                var values = (a["values"] as JsonObject)?.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value))
                    ?? new Dictionary<string, JsonElement>();
                return N(sm.BuildCommandLine(S(a, "name"), O(a, "setName"), values));
            }
            case "var.get":
            {
                var value = sm.GetVariableValue(S(a, "name"));
                return N(value is null ? new VariableWire(false, "null", null) : VariableWire.Of(SmRuntimeRpcHandler.ProjectVariable(value)));
            }
            case "screen.objects":
                return N(sm.GetScreenObjects());
            case "pty.resolve":
            {
                var d = sm.ResolveCommandForPty(S(a, "command"), ct);
                return N(new { usePty = d.UsePty, expandedCommand = d.ExpandedCommand, argv = d.Argv });
            }
            case "launch.resolve":
                return N(sm.ResolveLaunch(S(a, "command"), O(a, "cwd"), ct));
            case "aliases":
                return N(sm.CommandAliases(ct));
            case "transpile":
                return N(sm.TranspileBash(S(a, "command")));
            case "cwd.sync":
            {
                var failure = sm.SyncCwdFromClient(S(a, "path"));
                return N(new { failure, cwd = sm.Cwd });
            }
            case "env.snapshot":
                return N(sm.GetEnvironmentVariables());
            case "env.overlay":
                return N(sm.GetEnvironmentOverlay());
            case "env.launchOverlay":
                return N(sm.SnapshotEnvironmentOverlay());
            case "env.get":
                return N(sm.Env.Get(S(a, "name")));
            case "env.set":
                return N(sm.SetEnvironmentVariable(S(a, "name"), O(a, "value") ?? ""));
            case "env.delete":
                return N(sm.DeleteEnvironmentVariable(S(a, "name")));
            case "grid.select":
            {
                var (count, missing) = sm.SetSelection(L(a, "rowIds"));
                return N(new { count, missing });
            }
            case "grid.editable":
                return N(sm.GetEditableCells(L(a, "rowIds")));
            case "grid.render":
            {
                var sheet = BeagleTerm.PowerShell.Styling.ObjectStylesheet.Parse(O(a, "css"));
                // Rendered unredacted here: the daemon holds the secrets and redacts the HTML (SecretText.RedactHtml).
                var (render, missing) = sm.RenderStyled(L(a, "rowIds"), L(a, "columns"), sheet, static s => s);
                return N(new { render, missing });
            }
            case "grid.plan":
                return N(sm.PlanCellEdit(S(a, "rowId"), S(a, "property"), O(a, "value")));
            case "grid.details":
                return N(sm.GetRowDetails(S(a, "rowId"), O(a, "path")));
            case "jobs.list":
                return N(sm.JobManager.GetJobs().Select(JobSnapshot.Of).ToList());
            case "jobs.output":
            {
                var job = FindJob(sm.JobManager, a);
                if (job is null) return null;
                JobOutputCursor? after = a["after"] is JsonObject c
                    ? new JobOutputCursor(c["output"]?.GetValue<int>() ?? 0, c["errors"]?.GetValue<int>() ?? 0, c["warnings"]?.GetValue<int>() ?? 0)
                    : null;
                var output = after is { } cursor ? sm.JobManager.ReceiveJobAfter(job.Id, cursor) : sm.JobManager.ReceiveJob(job.Id, a["keep"]?.GetValue<bool>() == true);
                if (output is null) return null;
                return N(new
                {
                    job = JobSnapshot.Of(job),
                    output = new JobOutputSnapshot(
                        output.Output.Select(o => (object?)SmRuntimeRpcHandler.ProjectOutputItem(o)).ToList(),
                        output.Errors, output.Warnings, output.HasMoreData, output.DroppedCount,
                        output.Next is { } n ? new JobOutputCursorWire(n.Output, n.Errors, n.Warnings) : null),
                });
            }
            case "jobs.stop":
            {
                var job = FindJob(sm.JobManager, a);
                return job is null ? null : N(new { instanceId = job.InstanceId.ToString(), success = sm.JobManager.StopJob(job.Id) });
            }
            case "jobs.seen":
            {
                var job = FindJob(sm.JobManager, a);
                job?.MarkSeen();
                return job is null ? null : N(new { instanceId = job.InstanceId.ToString(), success = job.Seen });
            }
            case "jobs.remove":
            {
                var job = FindJob(sm.JobManager, a);
                return job is null ? null : N(new { instanceId = job.InstanceId.ToString(), success = sm.JobManager.RemoveJob(job.Id, a["force"]?.GetValue<bool>() == true) });
            }
            case "stop":
                // Answered first: the reply is the daemon's proof the session is ending, and the pipe
                // closes with this process.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    _stop.Cancel();
                });
                return N(new { stopping = true });
            default:
                throw new UnknownMethodException();
        }
    }

    private static BeagleJob? FindJob(BeagleJobManager jobs, JsonObject a)
    {
        if (a["instanceId"]?.GetValue<string>() is { } instance)
            return Guid.TryParse(instance, out var guid) ? jobs.GetJobByInstanceId(guid) : null;
        return a["id"]?.GetValue<int>() is { } id ? jobs.GetJob(id) : null;
    }

    /// <summary>
    /// Starts one execution and answers at once: its results are events, so a client that goes away
    /// mid-command — an upgrade — finds them in the ring when it, or its successor, comes back.
    /// </summary>
    private JsonNode? StartExecution(SessionManagerInstance sm, string executionId, string command, string? syncCwd, bool xray,
        bool bashMode = false, bool listingRows = false)
    {
        var cts = new CancellationTokenSource();
        if (!_executions.TryAdd(executionId, cts))
        {
            cts.Dispose();
            throw new ArgumentException("an execution with that id is already running");
        }
        lock (_lock) _running = new RunningExecution(executionId, command);
        _ = Task.Run(async () =>
        {
            try
            {
                // Programs that need a terminal keep their pipes in a host for now: the terminal is the
                // daemon's to show, and opening one across the pipe is a later step (§11.6).
                using var terminal = sm.HostTerminal.Begin(executionId, static _ => null);
                await sm.ExecuteAsync(command,
                    output => Emit(executionId, RunspaceHostProtocol.Events.Output, output),
                    obj => Emit(executionId, RunspaceHostProtocol.Events.Object, obj),
                    error => Emit(executionId, RunspaceHostProtocol.Events.Error, error),
                    cts.Token, syncCwd,
                    xray ? report => Emit(executionId, RunspaceHostProtocol.Events.Xray, report) : null,
                    bashMode: bashMode, listingRows: listingRows).ConfigureAwait(false);
                Emit(executionId, RunspaceHostProtocol.Events.Complete, new { exitCode = sm.LastExitCode, cwd = sm.Cwd });
            }
            catch (Exception ex)
            {
                var fault = Classify(ex);
                Emit(executionId, RunspaceHostProtocol.Events.Complete, new
                {
                    exitCode = fault.Kind == RunspaceHostProtocol.Errors.Cancelled ? -1 : 1,
                    cwd = SafeCwd(sm),
                    fault,
                });
            }
            finally
            {
                _executions.TryRemove(executionId, out _);
                lock (_lock) if (_running?.ExecutionId == executionId) _running = null;
                cts.Dispose();
            }
        });
        return RunspaceHostProtocol.ToNode(new { accepted = true });
    }

    private static string SafeCwd(SessionManagerInstance sm)
    {
        try { return sm.Cwd; } catch { return ""; }
    }

    /// <summary>
    /// How an execution failed, in the vocabulary the daemon turns back into the exception its
    /// in-process path would have thrown (so <c>PsRpcHandler.DescribeExecFault</c> answers the same).
    /// </summary>
    internal static ExecutionFault Classify(Exception ex) => ex switch
    {
        OperationCanceledException => new(RunspaceHostProtocol.Errors.Cancelled, "cancelled"),
        CwdSyncException c => new(RunspaceHostProtocol.Errors.CwdSync, c.Message, c.Path, c.Reason),
        RunspaceBusyException => new(RunspaceHostProtocol.Errors.Busy, RunspaceBusyException.UserMessage),
        InvalidOperationException when ex.Message == SessionManagerInstance.StoppingMessage => new(RunspaceHostProtocol.Errors.Stopping, ex.Message),
        InvalidOperationException when ex.Message == SessionManagerInstance.RunspaceAbandonedMessage => new(RunspaceHostProtocol.Errors.Abandoned, ex.Message),
        // A remoting transport fault is a RuntimeException too, but it is no user's command failing.
        System.Management.Automation.Remoting.PSRemotingTransportException => InternalFault(ex),
        System.Management.Automation.RuntimeException refused => new("user", Policy.PowerShellBlock.WithExplanation(ex.Message, refused.ErrorRecord)),
        _ => InternalFault(ex),
    };

    private static ExecutionFault InternalFault(Exception ex)
    {
        ServerLog.Log($"ps-host: an execution faulted: {ex.GetType().Name}: {ex.Message}", "ps-host");
        return new(RunspaceHostProtocol.Errors.Internal, "internal error");
    }
}

/// <summary>A variable's value as it crosses: the projection <c>SmRuntimeRpcHandler.ProjectVariable</c> makes, with its kind.</summary>
internal sealed record VariableWire(bool Found, string Kind, JsonNode? Value)
{
    public static VariableWire Of(object value) => value switch
    {
        string s => new(true, "string", JsonValue.Create(s)),
        bool b => new(true, "bool", JsonValue.Create(b)),
        int or long => new(true, "integer", JsonValue.Create(Convert.ToInt64(value))),
        double or float => new(true, "double", JsonValue.Create(Convert.ToDouble(value))),
        decimal m => new(true, "decimal", JsonValue.Create(m)),
        ObjectData d => new(true, "object", RunspaceHostProtocol.ToNode(d)),
        ObjectData[] all => new(true, "objects", RunspaceHostProtocol.ToNode(all)),
        _ => new(true, "string", JsonValue.Create(value.ToString() ?? "")),
    };

    public object? ToValue() => Kind switch
    {
        _ when !Found || Value is null => null,
        "string" => Value.GetValue<string>(),
        "bool" => Value.GetValue<bool>(),
        "integer" => Value.GetValue<long>(),
        "double" => Value.GetValue<double>(),
        "decimal" => Value.GetValue<decimal>(),
        "object" => RunspaceHostProtocol.FromNode<ObjectData>(Value) is { } d ? PlainJson.Normalize(d) : null,
        "objects" => RunspaceHostProtocol.FromNode<ObjectData[]>(Value)?.Select(PlainJson.Normalize).ToArray(),
        _ => Value.ToJsonString(),
    };
}

/// <summary>
/// Frames for the runspace link: the PTY host's <c>u32 length | u8 kind | payload</c>, always kind 1
/// (a JSON control object). Events are written straight to UTF-8 with the client options, so a row
/// costs one serialization, not a node tree and then a string.
/// </summary>
internal static class RunspaceFrames
{
    public static byte[] Control(JsonObject message) =>
        Wrap(Encoding.UTF8.GetBytes(message.ToJsonString(RunspaceHostProtocol.Json)));

    public static byte[] Event<T>(long seq, string? executionId, string kind, T data)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("op", RunspaceHostProtocol.Ops.Event);
            w.WriteNumber("seq", seq);
            if (executionId is not null) w.WriteString("executionId", executionId);
            w.WriteString("kind", kind);
            w.WritePropertyName("data");
            JsonSerializer.Serialize(w, data, RunspaceHostProtocol.Json);
            w.WriteEndObject();
        }
        return Wrap(buffer.WrittenSpan);
    }

    /// <summary>True when <paramref name="jsonBytes"/> of JSON fit one frame.</summary>
    public static bool Fits(int jsonBytes) => 1 + jsonBytes <= RunspaceHostProtocol.MaxFrameBytes;

    public static byte[] Wrap(ReadOnlySpan<byte> json)
    {
        var length = 1 + json.Length;
        if (length > RunspaceHostProtocol.MaxFrameBytes) throw new ArgumentException("frame too large");
        var frame = new byte[4 + length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)length);
        frame[4] = PtyHostProtocol.KindControl;
        json.CopyTo(frame.AsSpan(5));
        return frame;
    }
}
