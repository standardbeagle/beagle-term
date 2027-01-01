using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// What becomes of the operations a stop or replace cut off (<c>bctl op start</c>, <c>run_command</c>), decided by the
/// rule every terminal has (<see cref="ShutdownLedger"/>, <see cref="ComesBack"/>).
///
/// <para>
/// A command is not run again by itself: its operation ends as <see cref="OperationStore.States.CutOff"/>, with why and
/// how to start it again, so whoever waits for it can decide. One whose starter asked for it (<c>--rerun</c>, and not
/// <c>--once</c> or a push, publish or deploy) runs again, and an agent resumes its conversation. A window does that for
/// what its desktop shows; nobody's window would for the others, so the daemon that comes next does: never both.
/// </para>
/// <para>
/// The re-run is the spawn as it was asked (<see cref="SpecOf"/>), sent through the daemon's own <c>process.spawn</c> so
/// every check a spawn gets (templates, secrets resolved from this host's leases, the fleet's admission) applies again.
/// That spawn takes the ledger record, and with it the operation counts on: its record says which run it is
/// (<c>attempt</c>, <c>restartedFrom</c>), and the earlier ids answer with it (<see cref="OperationStore.Redirect"/>).
/// </para>
/// </summary>
internal static class OperationRelaunch
{
    /// <summary>The spawn params a re-run keeps: what was asked, never who asked or which request it was.</summary>
    private static readonly HashSet<string> KeptParams = new(StringComparer.Ordinal)
    {
        "command", "args", "template", "task", "title", "cwd", "env", "secrets", "tags", "once", "rerun", "longLived", "jobControl",
        "launch", "kind", "usePty", "cols", "rows", "endWithParent", "keep", "remove",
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

    /// <summary>What is kept of a spawn too large to keep whole: what an operation's record shows. It cannot be run from this.</summary>
    internal static JsonElement NameOnly(JsonElement spec)
    {
        var command = spec.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        return JsonSerializer.SerializeToElement(new { command = command is { Length: > 300 } ? command[..300] : command });
    }

    /// <summary>Why it was not run again, when the start itself failed or nobody can say whether it happened.</summary>
    internal const string StartFailed = "start-failed", StartUnsure = "start-unsure";
    private const string DesktopsUnreadable = "desktops-unreadable", NotRunAgain = "not-run-again", ConversationUnknown = "conversation-unknown";
    internal const string NoWindow = "no-window", NotReached = "not-reached";

    /// <summary>
    /// What happens to one recorded operation: it comes back (<paramref name="Back"/>), from this server or from the window
    /// that shows it, or it is said to be cut off.
    /// </summary>
    /// <param name="Shown">A desktop records it, or nobody can say (its window may still start it again): its record stays.</param>
    /// <param name="Unsettled">Nobody knows yet whether it still runs: nothing is said, nothing is started, and it is asked again.</param>
    internal sealed record Step(LedgerDecision Decision, bool Back, bool Shown, string Why, bool Unsettled = false)
    {
        public bool ByServer => Back && !Shown && !Unsettled;
    }

    /// <summary>
    /// The rule for each recorded operation, in one place. <paramref name="recordedOnDesktops"/> null (the desktops could
    /// not be read) starts nothing: a second run beside the window's is the one outcome worse than none.
    /// <paramref name="mayRun"/> says which of them may still run in a terminal that has not answered yet.
    /// </summary>
    internal static IReadOnlyList<Step> Plan(IReadOnlyList<LedgerDecision> recorded, IReadOnlySet<string>? recordedOnDesktops,
        Func<LedgerDecision, bool>? mayRun = null) =>
        recorded.Select(d =>
        {
            var shown = recordedOnDesktops is null || recordedOnDesktops.Contains(d.ProcessId);
            if (mayRun?.Invoke(d) == true) return new Step(d, false, shown, d.Why, Unsettled: true);
            if (!d.Restart) return new Step(d, false, shown, d.Why);
            if (recordedOnDesktops is null) return new Step(d, false, true, DesktopsUnreadable);
            // Whoever waited has been told that nothing brought it back: only its window, or the user, starts it now.
            if (d.Told) return new Step(d, false, shown, NoWindow);
            // A shell nobody is shown has no use: only its window opens it again.
            return shown || d.Back is ComesBack.Asked or ComesBack.Conversation
                ? new Step(d, true, shown, d.Why) : new Step(d, false, false, NotRunAgain);
        }).ToList();

    /// <summary>The words an operation record carries for a re-run.</summary>
    internal static string Note(int attempt) => $"restarted after server replace (attempt {attempt})";

    /// <summary>What an operation that was cut off says: that it was, why it did not run again, and what to do.</summary>
    internal static string CutOffNote(string action, string why)
    {
        var server = action == ShutdownPlanner.ActionReplace ? "BeagleTerm's session server was replaced by a newer build" : "BeagleTerm's session server stopped";
        if (why == StartUnsure)
            return $"{server} while this ran. Running it again was asked for, but BeagleTerm could not tell whether it started: check before you start it again.";
        if (why == NoWindow)
            return $"{server} while this ran. It has not been started again yet: the BeagleTerm window that shows it does that when it opens.";
        if (why == NotReached)
            return $"{server} while this ran. It may still be running: BeagleTerm could not look at every terminal that was left running. Check before you start it again.";
        var reason = why switch
        {
            "run-once" => " (it was started with --once)",
            "not-rerunnable" => " (a command that pushes, publishes or deploys never does so by itself)",
            "ends-with-parent" => " (the terminal it belonged to is gone)",
            "auto-restart-off" => " (restarting by itself is switched off)",
            "computer-restarted" => " (the computer was restarted)",
            ConversationUnknown => " (its agent's conversation is not known)",
            ShutdownLedger.TooLargeReason => " (its command is too long to keep)",
            StartFailed => " (it could not be started)",
            _ => "",
        };
        return $"{server} while this ran. It was not run again{reason}. Start it again yourself if it is safe to run twice; " +
               "bctl op start --rerun asks for that to happen by itself.";
    }

    /// <summary>
    /// Answers for every operation of <paramref name="steps"/>, before any client is let in: one that comes back, or that may
    /// still run, is awaited (<see cref="OperationStore.States.Pending"/>), every other one was cut off. One no window can
    /// start again is done with: its record goes. Each is announced once, however many servers come after.
    /// </summary>
    internal static void SayCutOff(ShutdownLedger ledger, IReadOnlyList<Step> steps, OperationStore operations)
    {
        var told = new List<string>();
        foreach (var step in steps)
        {
            var d = step.Decision;
            if (step.Unsettled || step.Back)
            {
                operations.Await(d.ProcessId, Text(d, "command"), d.Cwd ?? Text(d, "cwd"), d.At, step.Unsettled ? MayRunNote : ComingBackNote);
                operations.Redirect(d.PriorOperationIds, OperationStore.IdForProcess(d.ProcessId), d.Attempt);
                continue;
            }
            ServerLog.Log($"operationRelaunch: {d.ProcessId} cut off, not run again: {step.Why}");
            CutOff(operations, d, step.Why, quietly: d.Told);
            if (step.Shown) told.Add(d.ProcessId);
            else ledger.Take(d.ProcessId);
        }
        if (told.Count > 0) ledger.Told(told);
    }

    internal const string ComingBackNote = "BeagleTerm's session server was restarted while this ran, and it is being started again.";
    internal const string MayRunNote = "BeagleTerm's session server was restarted while this ran. It may still be running; BeagleTerm is reconnecting to it.";

    /// <summary>
    /// <see cref="ShutdownLedger.UntakenReportAfter"/> is over: whoever still waits for an operation that nothing is about to
    /// bring back is told so. No window came for it, its tile was closed before one did, its start never came about, or nobody
    /// could look whether it runs. One known to run, or being started (<paramref name="runs"/>), is waited for. A record a
    /// desktop shows stays, for the window that opens later. Returns the awaited ones that no record is left of.
    /// </summary>
    internal static IReadOnlyList<string> GiveUp(ShutdownLedger ledger, IReadOnlyList<Step> steps, OperationStore operations, Func<string, bool> runs)
    {
        var recorded = steps.ToDictionary(s => s.Decision.ProcessId, StringComparer.Ordinal);
        var waiting = operations.AwaitedProcesses();
        SayCutOff(ledger, [.. waiting.Where(id => !runs(id)).Select(id => recorded.GetValueOrDefault(id)).OfType<Step>()
            .Select(s => s with { Back = false, Unsettled = false, Why = s.Unsettled ? NotReached : s.Shown ? NoWindow : NotRunAgain })], operations);
        return [.. waiting.Where(id => !recorded.ContainsKey(id) && !runs(id))];
    }

    /// <summary>An operation that no record is left of without anything having come of it: the user dismissed it, the ledger was full, or its server crashed.</summary>
    internal static void SayForgotten(OperationStore operations, string processId, DateTimeOffset at, string? command = null, string? cwd = null) =>
        operations.CutOff(processId, command, cwd, new OperationStore.Cut(ShutdownPlanner.ActionStop, NotRunAgain, at, CutOffNote(ShutdownPlanner.ActionStop, NotRunAgain)));

    private static void CutOff(OperationStore operations, LedgerDecision d, string why, bool quietly = false)
    {
        operations.CutOff(d.ProcessId, Text(d, "command"), d.Cwd ?? Text(d, "cwd"),
            new OperationStore.Cut(d.Action, why, d.At, CutOffNote(d.Action, why)), quietly, d.ReportTo);
        operations.Redirect(d.PriorOperationIds, OperationStore.IdForProcess(d.ProcessId), d.Attempt);
    }

    private static string? Text(LedgerDecision d, string name) =>
        d.Relaunch is { ValueKind: JsonValueKind.Object } spec && spec.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Starts what this server brings back (<see cref="Step.ByServer"/>). <paramref name="call"/> sends one request as the
    /// daemon itself and returns its result (or throws); <paramref name="conversationOf"/> reads how an agent's conversation
    /// is resumed: its own command line is not run, it may hold the first prompt. One that cannot be started is said to be cut
    /// off and its record goes: it must not be tried by every daemon that comes after.
    /// </summary>
    internal static async Task RunAsync(ShutdownLedger ledger, IReadOnlyList<Step> steps, Func<string, object, Task<JsonElement>> call,
        Func<string, Task<ResumeCommand?>> conversationOf, OperationStore operations, CancellationToken ct)
    {
        string? sessionManagerId = null;
        foreach (var d in steps.Where(s => s.ByServer).Select(s => s.Decision))
        {
            string failed;
            if (ledger.Peek(d.ProcessId) is null) continue; // taken since: a window started it, or its terminal answered
            try
            {
                ResumeCommand? conversation = null;
                if (d.Back == ComesBack.Conversation)
                {
                    conversation = await conversationOf(d.ProcessId).ConfigureAwait(false);
                    if (conversation is not { Kind: ResumeKinds.Argv })
                    {
                        ServerLog.Log($"operationRelaunch: {d.ProcessId} cut off, not run again: no record of its conversation");
                        GiveUp(d, ConversationUnknown);
                        continue;
                    }
                }
                if (sessionManagerId is null)
                {
                    var connected = await call("sm.connect", new { connectionKind = "local", sessionKey = CliSessionKey }).ConfigureAwait(false);
                    sessionManagerId = connected.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
                    if (string.IsNullOrEmpty(sessionManagerId)) throw new InvalidOperationException("no session manager");
                }
                var result = await call("process.spawn", SpawnParams(d, sessionManagerId, conversation)).ConfigureAwait(false);
                var newId = result.TryGetProperty("processId", out var pid) ? pid.GetString() : null;
                if (string.IsNullOrEmpty(newId)) throw new InvalidOperationException("no process id");
                ServerLog.Log($"operationRelaunch: {d.ProcessId} runs again as {newId} ({d.Back}, attempt {d.NextAttempt}; {d.Why})");
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (StartUnsureException)
            {
                ServerLog.Log($"operationRelaunch: {d.ProcessId} may have been run again: the PTY host did not say; not tried again");
                failed = StartUnsure;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"operationRelaunch: {d.ProcessId} could not be run again: {ex.GetType().Name}: {ex.Message}");
                failed = StartFailed;
            }
            GiveUp(d, failed);
        }

        void GiveUp(LedgerDecision d, string why)
        {
            ledger.Take(d.ProcessId);
            CutOff(operations, d, why);
        }
    }

    /// <summary>The one session manager every <c>bctl op start</c> shares (bctl's <c>cliSessionKey</c>).</summary>
    internal const string CliSessionKey = "bctl-cli";

    /// <summary>
    /// The re-run's <c>process.spawn</c>: the kept spawn, on this daemon's manager, naming the run it continues. For an agent,
    /// the command that resumes <paramref name="conversation"/> stands in for the one it was started with.
    /// </summary>
    internal static Dictionary<string, object?> SpawnParams(LedgerDecision d, string sessionManagerId, ResumeCommand? conversation = null)
    {
        var spawn = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (d.Relaunch is { ValueKind: JsonValueKind.Object } spec)
            foreach (var prop in spec.EnumerateObject())
                if (KeptParams.Contains(prop.Name) && prop.Name != "endWithParent") spawn[prop.Name] = prop.Value.Clone();
        if (conversation is not null)
        {
            spawn.Remove("template");
            spawn.Remove("task");
            spawn["command"] = conversation.Argv[0];
            spawn["args"] = conversation.Argv.Skip(1).ToArray();
            if ((conversation.Cwd ?? d.Cwd) is { } cwd) spawn["cwd"] = cwd;
        }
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
