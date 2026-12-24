using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// The daemon's own re-run of the operations a replace cut off (<c>bctl op start</c>, <c>run_command</c>).
///
/// <para>
/// An operation is daemon-owned work that no desktop may show: nobody's window would restart it, so the daemon that
/// comes next does, under the same ledger and the same rule as every terminal (<see cref="ShutdownLedger"/>) — a test
/// run or a build starts over, <c>--once</c> and the not-re-runnable patterns do not, and <c>BEAGLE_AUTO_RESTART=off</c>
/// stops it all. One a desktop records is left to that desktop's window, which restarts it as it restarts any
/// terminal: never both.
/// </para>
/// <para>
/// The re-run is the spawn as it was asked (<see cref="SpecOf"/>), sent through the daemon's own <c>process.spawn</c> so
/// every check a spawn gets (templates, secrets resolved from this host's leases, the fleet's admission) applies again.
/// Its operation record says which run it is (<c>attempt</c>, <c>restartedFrom</c>), and the ids of the runs before it
/// redirect to it (<see cref="OperationStore.Redirect"/>), so a waiter on the old id gets the new run's result.
/// </para>
/// </summary>
internal static class OperationRelaunch
{
    /// <summary>The spawn params a re-run keeps: what was asked, never who asked or which request it was.</summary>
    private static readonly HashSet<string> KeptParams = new(StringComparer.Ordinal)
    {
        "command", "args", "template", "task", "title", "cwd", "env", "secrets", "tags", "once", "jobControl",
        "launch", "kind", "usePty", "cols", "rows", "endWithParent",
    };

    /// <summary>
    /// The spawn as it was asked, for a re-run: the kept params, with the parent link dropped (the parent was a
    /// terminal of the daemon that went). Never a secret's value: <c>secrets</c> are names, resolved again at the re-run.
    /// </summary>
    internal static JsonElement? SpecOf(JsonElement? requestParams)
    {
        if (requestParams is not { ValueKind: JsonValueKind.Object } p) return null;
        var spec = new JsonObject();
        foreach (var prop in p.EnumerateObject())
        {
            if (!KeptParams.Contains(prop.Name)) continue;
            if (prop.Name == "env" && prop.Value.ValueKind == JsonValueKind.Object)
            {
                var env = new JsonObject();
                foreach (var e in prop.Value.EnumerateObject())
                    if (e.Name != ProcessRpcHandler.ReportToEnvVar) env[e.Name] = JsonNode.Parse(e.Value.GetRawText());
                if (env.Count > 0) spec["env"] = env;
                continue;
            }
            spec[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }
        return JsonSerializer.SerializeToElement(spec);
    }

    /// <summary>What happens to one recorded operation.</summary>
    internal sealed record Step(LedgerDecision Decision, bool Relaunch, string Why);

    /// <summary>
    /// The rule for each recorded operation, in one place: re-run it when the ledger says restart and no desktop records
    /// it (that desktop's window restarts it). <paramref name="recordedOnDesktops"/> null (the desktops could not be read)
    /// re-runs nothing: a re-run beside the window's restart is the one outcome worse than none.
    /// </summary>
    internal static IReadOnlyList<Step> Plan(IReadOnlyList<LedgerDecision> recorded, IReadOnlySet<string>? recordedOnDesktops) =>
        recorded.Select(d =>
            recordedOnDesktops is null ? new Step(d, false, "desktops-unreadable")
            : recordedOnDesktops.Contains(d.ProcessId) ? new Step(d, false, "shown-on-a-desktop")
            : !d.Restart ? new Step(d, false, d.Why)
            : new Step(d, true, d.Why)).ToList();

    /// <summary>The words an operation record carries for a re-run.</summary>
    internal static string Note(int attempt) => $"restarted after server replace (attempt {attempt})";

    /// <summary>
    /// Re-runs what <see cref="Plan"/> says. <paramref name="call"/> sends one request as the daemon itself and returns its
    /// result (or throws); <paramref name="adopt"/> stamps the new run with what it continues. Each item is logged with
    /// its reason. A failed re-run takes its record anyway: an operation that cannot start must not be retried by every
    /// daemon that comes after.
    /// </summary>
    internal static async Task RunAsync(ShutdownLedger ledger, IReadOnlySet<string>? recordedOnDesktops,
        Func<string, object, Task<JsonElement>> call, Action<string, LedgerDecision> adopt, CancellationToken ct)
    {
        var steps = Plan(ledger.PendingRelaunches(), recordedOnDesktops);
        if (steps.Count == 0) return;
        string? sessionManagerId = null;
        foreach (var step in steps)
        {
            var d = step.Decision;
            if (!step.Relaunch)
            {
                ServerLog.Log($"operationRelaunch: {d.ProcessId} not re-run: {step.Why}");
                // Left for the window (shown on a desktop) or for the tombstone; a not-re-runnable one is done with.
                if (step.Why != "shown-on-a-desktop" && step.Why != "desktops-unreadable") ledger.Take(d.ProcessId);
                continue;
            }
            try
            {
                if (sessionManagerId is null)
                {
                    var connected = await call("sm.connect", new { connectionKind = "local", sessionKey = CliSessionKey }).ConfigureAwait(false);
                    sessionManagerId = connected.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
                    if (string.IsNullOrEmpty(sessionManagerId)) throw new InvalidOperationException("no session manager");
                }
                var spawn = SpawnParams(d, sessionManagerId);
                var result = await call("process.spawn", spawn).ConfigureAwait(false);
                var newId = result.TryGetProperty("processId", out var pid) ? pid.GetString() : null;
                if (string.IsNullOrEmpty(newId)) throw new InvalidOperationException("no process id");
                adopt(newId, d);
                ServerLog.Log($"operationRelaunch: {d.ProcessId} re-run as {newId} ({Note(d.NextAttempt)}; {d.Why})");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (StartUnsureException)
            {
                ServerLog.Log($"operationRelaunch: {d.ProcessId} may have been re-run: the PTY host did not say; not tried again");
                ledger.Take(d.ProcessId);
            }
            catch (Exception ex)
            {
                ServerLog.Log($"operationRelaunch: {d.ProcessId} could not be re-run: {ex.GetType().Name}: {ex.Message}");
                ledger.Take(d.ProcessId);
            }
        }
    }

    /// <summary>The one session manager every <c>bctl op start</c> shares (bctl's <c>cliSessionKey</c>).</summary>
    internal const string CliSessionKey = "bctl-cli";

    /// <summary>The re-run's <c>process.spawn</c>: the kept spawn, on this daemon's manager, naming the run it continues.</summary>
    internal static Dictionary<string, object?> SpawnParams(LedgerDecision d, string sessionManagerId)
    {
        var spawn = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (d.Relaunch is { ValueKind: JsonValueKind.Object } spec)
            foreach (var prop in spec.EnumerateObject())
                if (KeptParams.Contains(prop.Name) && prop.Name != "endWithParent") spawn[prop.Name] = prop.Value.Clone();
        spawn["sessionManagerId"] = sessionManagerId;
        // The record is taken by the spawn (and an agent operation is continued once it is back at its prompt).
        spawn["continueOf"] = d.ProcessId;
        return spawn;
    }
}

/// <summary>The daemon's own request to start a program ended with nobody knowing whether it runs: it is not asked for again by itself.</summary>
internal sealed class StartUnsureException(string? message) : InvalidOperationException(message);

/// <summary>
/// A client that is the daemon itself, for requests the daemon sends to its own handlers (<see cref="OperationRelaunch"/>).
/// Its replies are kept (bounded); everything else written to it — the output of a process it spawned, until it lets
/// go — is dropped.
/// </summary>
internal sealed class DaemonSelfClient : IAsyncDisposable
{
    private readonly ReplyCapture _capture = new();
    private long _nextId;

    public ServerClient Client { get; }

    public DaemonSelfClient(CallerDirectory? callers)
    {
        Client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(_capture) { AutoFlush = true }) { Callers = callers, IsDaemonSelf = true };
        Client.SetAuthenticated();
    }

    /// <summary>The request to dispatch, and how to read its reply once dispatch returns.</summary>
    public (JsonRpcRequest Request, Func<JsonElement> Reply) Make(string method, object @params)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(@params));
        return (request, () => _capture.Take(id) ?? throw new InvalidOperationException($"{method}: no reply"));
    }

    public ValueTask DisposeAsync() => Client.DisposeAsync();

    /// <summary>Keeps reply lines (an id, no method), at most <see cref="MaxBytes"/>; drops notifications.</summary>
    private sealed class ReplyCapture : Stream
    {
        private const int MaxBytes = 1024 * 1024;
        private readonly object _gate = new();
        private readonly MemoryStream _line = new();
        private readonly Dictionary<long, JsonElement> _replies = new();
        private bool _skipping;

        public JsonElement? Take(long id)
        {
            lock (_gate)
            {
                if (!_replies.Remove(id, out var reply)) return null;
                if (reply.TryGetProperty("error", out var error))
                {
                    var message = error.TryGetProperty("message", out var m) ? m.GetString() : "error";
                    if (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                        && reason.GetString() == PtyHost.PtyHostSpawnUnsureException.Reason)
                        throw new StartUnsureException(message);
                    throw new InvalidOperationException(message);
                }
                return reply.TryGetProperty("result", out var result) ? result.Clone() : null;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_gate)
            {
                foreach (var b in buffer)
                {
                    if (b == (byte)'\n')
                    {
                        if (!_skipping) Keep(_line.ToArray());
                        _line.SetLength(0);
                        _skipping = false;
                        continue;
                    }
                    if (_skipping) continue;
                    if (_line.Length >= MaxBytes) { _skipping = true; _line.SetLength(0); continue; }
                    _line.WriteByte(b);
                }
            }
        }

        private void Keep(byte[] line)
        {
            // A notification names a method; only replies are kept. Cheap test first: output floods are notifications.
            if (line.Length == 0 || Encoding.UTF8.GetString(line, 0, Math.Min(line.Length, 64)).Contains("\"method\"")) return;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("method", out _)) return;
                if (root.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) && _replies.Count < 64)
                    _replies[n] = root.Clone();
            }
            catch (JsonException) { }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
