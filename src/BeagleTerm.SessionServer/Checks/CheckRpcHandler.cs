using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// <c>check.*</c> (docs/features/checks.md): the build/test/lint runs this host's daemon recognised or was told
/// about.
///
/// <list type="bullet">
/// <item><c>check.list {repoRoot? | cwd?, history?, subscribe?}</c> — running runs and the latest finished run per
/// (repoRoot, kind, tool); <c>subscribe</c> also sends this client every later change as <c>check.changed</c>
/// for as long as it is connected (windows do; <c>beaglectl</c> does not).</item>
/// <item><c>check.get {id}</c> — one run, with its diagnostics and failed tests.</item>
/// <item><c>check.report {...}</c> — a tool or agent says what a run found, with counts, an optional report
/// file the daemon parses itself, or explicit diagnostics.</item>
/// </list>
///
/// Every change is also an event (<c>check.started</c>, <c>check.updated</c>, <c>check.finished</c>), whose
/// data carries counts and identity, never the command line (events are logged; a command can carry a token).
/// </summary>
internal sealed class CheckRpcHandler : RpcHandlerBase
{
    internal const int MaxReportedDiagnostics = CheckLimits.MaxDiagnostics;

    private readonly CheckTracker _tracker;
    private readonly Func<string?, string?>? _repoRootOf;
    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();

    public CheckRpcHandler(CheckTracker tracker, Func<string?, string?>? repoRootOf = null)
    {
        _tracker = tracker;
        _repoRootOf = repoRootOf;
        Store.Changed = OnChanged;
        Register("check.list", RpcWork.Plumbing, HandleList);
        Register("check.get", RpcWork.Plumbing, HandleGet);
        Register("check.report", RpcWork.Plumbing, HandleReport);
    }

    public CheckStore Store => _tracker.Store;

    /// <summary>The daemon's event bus, once wired; null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    internal int SubscriberCountForTest => _subscribers.Count;

    public void CleanupClient(string clientId) => _subscribers.TryRemove(clientId, out _);

    private void OnChanged(CheckRun run, CheckStore.Phase phase)
    {
        var type = phase switch
        {
            CheckStore.Phase.Started => Events.EventTypes.CheckStarted,
            CheckStore.Phase.Finished => Events.EventTypes.CheckFinished,
            _ => Events.EventTypes.CheckUpdated,
        };
        Bus?.Emit(type, new Events.EventSubject(ProcessId: run.ProcessId, SessionManagerId: run.SessionManagerId), new
        {
            checkId = run.Id,
            kind = run.Kind,
            tool = Events.EventTypes.Bound(run.Tool, 64),
            state = run.State,
            repoRoot = Events.EventTypes.Bound(run.RepoRoot, 512),
            errors = run.Counts.Errors,
            warnings = run.Counts.Warnings,
            passed = run.Counts.Passed,
            failed = run.Counts.Failed,
            skipped = run.Counts.Skipped,
            durationMs = run.DurationMs,
            outcome = run.Outcome?.Wire(),
        });
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification("check.changed", new
        {
            phase = phase.ToString().ToLowerInvariant(),
            run = run.Wire(),
        });
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var repo = request.GetStringParam("repoRoot");
        // A directory instead of a root (beaglectl check list --repo .): the daemon decides which repository holds it.
        if (string.IsNullOrWhiteSpace(repo) && request.GetStringParam("cwd") is { Length: > 0 } cwd && Path.IsPathRooted(cwd))
        {
            try { repo = _repoRootOf?.Invoke(cwd); }
            catch (Exception ex) { ServerLog.Log($"check.list: repo of cwd not read: {ex.GetType().Name}"); }
            repo ??= cwd;
        }
        var history = request.GetParam("history") is { ValueKind: JsonValueKind.True };
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _subscribers[client.Id] = client;
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
        }
        if (request.IsNotification) return;
        await client.WriteResponseAsync(request.Id, new
        {
            runs = Store.List(string.IsNullOrWhiteSpace(repo) ? null : repo, history).Select(r => r.Wire()).ToArray(),
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("id");
        if (string.IsNullOrEmpty(id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'id' parameter", ct);
            return;
        }
        if (Store.Get(id) is not { } run)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Check not found", new { id, reason = "not-found" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { run = run.Wire() }, ct);
    }

    private async Task HandleReport(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (ValidateReport(request.Params) is { } bad)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message,
                new { reason = bad.Reason, field = bad.Field }, ct);
            return;
        }
        var id = request.GetStringParam("id");
        var state = request.GetStringParam("state") ?? CheckStates.Passed;
        if (!CheckStates.IsValid(state))
        {
            await Refuse(client, request, "state must be running, passed, failed or cancelled", "bad-state", ct);
            return;
        }

        // Findings: a report file the daemon parses, explicit counts, explicit lists — later ones win per field.
        CheckReportParser.Parsed? parsed = null;
        if (request.GetStringParam("file") is { Length: > 0 } file)
        {
            if (!Path.IsPathRooted(file))
            {
                await Refuse(client, request, "file must be an absolute path", "bad-file", ct);
                return;
            }
            parsed = CheckReportParser.TryParseFile(file);
            if (parsed is null)
            {
                await Refuse(client, request, "The report file could not be read as TRX, JUnit XML, vitest/jest JSON or eslint JSON", "bad-report", ct);
                return;
            }
        }
        var (counts, diagnostics, failedTests, truncated) = ReadFindings(request.Params!.Value, parsed);
        var source = parsed is not null ? CheckSources.Report : CheckSources.Reported;

        // Continuing a run reported as running.
        if (!string.IsNullOrEmpty(id))
        {
            if (Store.GetRunning(id) is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Check not found or already finished",
                    new { id, reason = "not-found" }, ct);
                return;
            }
            if (state == CheckStates.Running) Store.Update(id, counts, diagnostics, failedTests, truncated, source);
            else Store.Finish(id, state, Count(request, "exitCode"), counts, diagnostics, failedTests, truncated, source);
            await client.ReplyAsync(request, new { id, run = Store.Get(id)?.Wire() }, ct);
            return;
        }

        var kind = request.GetStringParam("kind");
        var tool = CheckLimits.Clip(request.GetStringParam("tool"), CheckLimits.MaxToolChars);
        if (!CheckKinds.IsValid(kind) || tool is null)
        {
            await Refuse(client, request, "kind (build, test or lint) and tool are required", "bad-request", ct);
            return;
        }
        var cwd = request.GetStringParam("cwd") is { Length: > 0 } c && Path.IsPathRooted(c) ? CheckLimits.Clip(c, CheckLimits.MaxPathChars) : null;
        var repo = request.GetStringParam("repoRoot") is { Length: > 0 } r && Path.IsPathRooted(r) ? CheckLimits.Clip(r, CheckLimits.MaxPathChars) : null;
        if (repo is null && cwd is not null)
        {
            try { repo = _repoRootOf?.Invoke(cwd); }
            catch (Exception ex) { ServerLog.Log($"check.report: repo of cwd not read: {ex.GetType().Name}"); }
        }
        var caller = CallerIdentity.Of(client, request);
        var run = new CheckRun
        {
            Id = CheckStore.NewId(),
            Kind = kind!,
            Tool = tool,
            Command = CheckLimits.Clip(request.GetStringParam("command") is { } cmd ? Secrets.SecretText.Redact(cmd) : null, CheckLimits.MaxCommandChars),
            Cwd = cwd,
            RepoRoot = repo ?? cwd,
            ProcessId = caller.ProcessId,
            StartedAt = Store.Now,
            Source = source,
        };
        Store.Begin(run);
        if (state == CheckStates.Running) Store.Update(run.Id, counts, diagnostics, failedTests, truncated, source);
        else Store.Finish(run.Id, state, Count(request, "exitCode"), counts, diagnostics, failedTests, truncated, source);
        await client.ReplyAsync(request, new { id = run.Id, run = Store.Get(run.Id)?.Wire() }, ct);
    }

    /// <summary><c>failedTests</c>, or its MCP spelling <c>failed_tests</c> when that is all there is.</summary>
    private static JsonElement? FailedTestsParam(JsonElement p) => Param(p, "failedTests") ?? Param(p, "failed_tests");

    private static int SeverityCount(JsonElement diagnostics, string severity)
        => diagnostics.EnumerateArray().Count(d =>
            CheckSeverities.TryParse(Str(d, "severity") ?? CheckSeverities.Error, out var s) && s == severity);

    private static int ArrayLength(JsonElement? e) => e is { ValueKind: JsonValueKind.Array } a ? a.GetArrayLength() : 0;

    internal sealed record ReportProblem(string Field, string Reason, string Message);

    private static readonly string[] CountFields = ["errors", "warnings", "passed", "failed", "skipped"];
    private static readonly string[] StringFields = ["kind", "tool", "state", "id", "file", "cwd", "repoRoot", "command"];

    /// <summary>
    /// Everything about a <c>check.report</c> that is wrong in itself, named by field (<c>diagnostics[3].severity</c>),
    /// before anything is recorded: a report is the reporter's word, and a word the daemon would have to
    /// reinterpret — a negative count, an unknown severity, a list of the wrong shape — is refused, not guessed at.
    /// The size bounds are <see cref="CheckLimits.MaxReportParamsBytes"/> and <see cref="CheckLimits.MaxReportedItems"/>;
    /// within them, what is kept past <see cref="CheckLimits.MaxDiagnostics"/> / <see cref="CheckLimits.MaxFailedTests"/>
    /// is dropped and the run marked truncated.
    /// </summary>
    internal static ReportProblem? ValidateReport(JsonElement? parameters)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } p)
            return new("params", "bad-field", "check.report params must be a JSON object");
        var bytes = System.Text.Encoding.UTF8.GetByteCount(p.GetRawText());
        if (bytes > CheckLimits.MaxReportParamsBytes)
            return new("params", "too-large",
                $"check.report is {bytes} bytes; the limit is 1 MB ({CheckLimits.MaxReportParamsBytes} bytes)");

        foreach (var name in StringFields)
            if (p.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return new(name, "bad-field", $"{name} must be a string");
        foreach (var name in CountFields)
            if (p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
                && !(v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0))
                return new(name, "bad-count", $"{name} must be a whole number, 0 or more");
        if (p.TryGetProperty("exitCode", out var exit) && exit.ValueKind != JsonValueKind.Null
            && !(exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out _)))
            return new("exitCode", "bad-field", "exitCode must be a whole number");

        if (p.TryGetProperty("diagnostics", out var diags) && diags.ValueKind != JsonValueKind.Null)
        {
            if (diags.ValueKind != JsonValueKind.Array)
                return new("diagnostics", "bad-field", "diagnostics must be an array");
            if (diags.GetArrayLength() > CheckLimits.MaxReportedItems)
                return new("diagnostics", "too-many",
                    $"diagnostics has {diags.GetArrayLength()} entries; the limit is {CheckLimits.MaxReportedItems} " +
                    $"(the first {CheckLimits.MaxDiagnostics} are kept)");
            var i = 0;
            foreach (var d in diags.EnumerateArray())
            {
                var at = $"diagnostics[{i++}]";
                if (d.ValueKind != JsonValueKind.Object)
                    return new(at, "bad-field", $"{at} must be an object");
                if (!d.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(m.GetString()))
                    return new($"{at}.message", "bad-field", $"{at}.message is required");
                if (d.TryGetProperty("severity", out var sev) && sev.ValueKind != JsonValueKind.Null
                    && (sev.ValueKind != JsonValueKind.String || !CheckSeverities.TryParse(sev.GetString(), out _)))
                    return new($"{at}.severity", "bad-severity", $"{at}.severity must be error, warning or info, got {Shown(sev)}");
                foreach (var pos in (string[])["line", "col"])
                    if (d.TryGetProperty(pos, out var v) && v.ValueKind != JsonValueKind.Null
                        && !(v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0))
                        return new($"{at}.{pos}", "bad-field", $"{at}.{pos} must be a whole number, 0 or more");
                foreach (var s in (string[])["file", "code"])
                    if (d.TryGetProperty(s, out var v) && v.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        return new($"{at}.{s}", "bad-field", $"{at}.{s} must be a string");
            }
        }

        var failedName = p.TryGetProperty("failedTests", out var ft) && ft.ValueKind != JsonValueKind.Null ? "failedTests" : "failed_tests";
        if (p.TryGetProperty(failedName, out var tests) && tests.ValueKind != JsonValueKind.Null)
        {
            if (tests.ValueKind != JsonValueKind.Array)
                return new(failedName, "bad-field", $"{failedName} must be an array");
            if (tests.GetArrayLength() > CheckLimits.MaxReportedItems)
                return new(failedName, "too-many",
                    $"{failedName} has {tests.GetArrayLength()} entries; the limit is {CheckLimits.MaxReportedItems} " +
                    $"(the first {CheckLimits.MaxFailedTests} are kept)");
            var i = 0;
            foreach (var t in tests.EnumerateArray())
            {
                var at = $"{failedName}[{i++}]";
                var ok = t.ValueKind == JsonValueKind.String ? !string.IsNullOrWhiteSpace(t.GetString())
                    : t.ValueKind == JsonValueKind.Object && t.TryGetProperty("name", out var nm)
                      && nm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nm.GetString());
                if (!ok) return new($"{at}.name", "bad-field", $"{at} must be a test name or an object with a name");
            }
        }
        return null;
    }

    private static string Shown(JsonElement e)
    {
        var raw = e.GetRawText();
        return raw.Length <= 40 ? raw : raw[..39] + "…";
    }

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);

    /// <summary>
    /// What a <c>check.report</c> record says it found, read from params that passed <see cref="ValidateReport"/>:
    /// counts (explicit ones win over <paramref name="parsed"/>'s, a report file the daemon read), diagnostics and
    /// failed tests (kept to the caps, the run marked truncated past them). The one reader of the record — the
    /// RPC and a config recognizer's exec adapter (<see cref="CheckAdapter"/>) both come through here.
    /// </summary>
    internal static (CheckCounts Counts, List<CheckDiagnostic> Diagnostics, List<CheckFailedTest> FailedTests, bool Truncated)
        ReadFindings(JsonElement p, CheckReportParser.Parsed? parsed = null)
    {
        var counts = parsed?.Counts ?? CheckCounts.Zero;
        counts = new CheckCounts(
            Count(p, "errors") ?? counts.Errors, Count(p, "warnings") ?? counts.Warnings,
            Count(p, "passed") ?? counts.Passed, Count(p, "failed") ?? counts.Failed, Count(p, "skipped") ?? counts.Skipped);
        var diagnostics = ReadDiagnostics(p) ?? parsed?.Diagnostics ?? [];
        var failedTests = ReadFailedTests(p) ?? parsed?.FailedTests ?? [];
        // Counted over every diagnostic SENT, not only those kept, so a truncated run's counts include the rest.
        if (Param(p, "diagnostics") is { ValueKind: JsonValueKind.Array } sent && Count(p, "errors") is null && parsed is null)
            counts = counts with
            {
                Errors = SeverityCount(sent, CheckSeverities.Error),
                Warnings = SeverityCount(sent, CheckSeverities.Warning),
            };
        var truncated = (parsed?.Truncated ?? false)
            || ArrayLength(Param(p, "diagnostics")) > CheckLimits.MaxDiagnostics
            || ArrayLength(FailedTestsParam(p)) > CheckLimits.MaxFailedTests;
        return (counts, diagnostics, failedTests, truncated);
    }

    private static JsonElement? Param(JsonElement p, string name)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static int? Count(JsonRpcRequest request, string name)
        => request.Params is { } p ? Count(p, name) : null;

    private static int? Count(JsonElement p, string name)
        => Param(p, name) is { ValueKind: JsonValueKind.Number } el && el.TryGetInt32(out var n) && n >= 0 ? n : null;

    private static List<CheckDiagnostic>? ReadDiagnostics(JsonElement p)
    {
        if (Param(p, "diagnostics") is not { ValueKind: JsonValueKind.Array } arr) return null;
        var list = new List<CheckDiagnostic>();
        foreach (var d in arr.EnumerateArray().Take(MaxReportedDiagnostics))
        {
            if (d.ValueKind != JsonValueKind.Object || CheckLimits.Clip(Str(d, "message"), CheckLimits.MaxMessageChars) is not { } msg) continue;
            CheckSeverities.TryParse(Str(d, "severity") ?? CheckSeverities.Error, out var severity);
            list.Add(new CheckDiagnostic(CheckLimits.Clip(Str(d, "file"), CheckLimits.MaxPathChars), Int(d, "line"), Int(d, "col"),
                severity, CheckLimits.Clip(Str(d, "code"), CheckLimits.MaxCodeChars), msg));
        }
        return list;
    }

    private static List<CheckFailedTest>? ReadFailedTests(JsonElement p)
    {
        if (FailedTestsParam(p) is not { ValueKind: JsonValueKind.Array } arr) return null;
        var list = new List<CheckFailedTest>();
        foreach (var t in arr.EnumerateArray().Take(CheckLimits.MaxFailedTests))
        {
            var name = t.ValueKind == JsonValueKind.String ? t.GetString() : t.ValueKind == JsonValueKind.Object ? Str(t, "name") : null;
            if (CheckLimits.Clip(name, CheckLimits.MaxNameChars) is not { } n) continue;
            list.Add(t.ValueKind == JsonValueKind.Object
                ? new CheckFailedTest(n, CheckLimits.Clip(Str(t, "message"), CheckLimits.MaxMessageChars), CheckLimits.Clip(Str(t, "file"), CheckLimits.MaxPathChars), Int(t, "line"))
                : new CheckFailedTest(n));
        }
        return list;
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : null;
}
