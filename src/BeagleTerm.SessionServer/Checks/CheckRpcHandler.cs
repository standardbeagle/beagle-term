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
        Register("check.list", HandleList);
        Register("check.get", HandleGet);
        Register("check.report", HandleReport);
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
        var counts = parsed?.Counts ?? CheckCounts.Zero;
        counts = new CheckCounts(
            Count(request, "errors") ?? counts.Errors, Count(request, "warnings") ?? counts.Warnings,
            Count(request, "passed") ?? counts.Passed, Count(request, "failed") ?? counts.Failed, Count(request, "skipped") ?? counts.Skipped);
        var diagnostics = ReadDiagnostics(request) ?? parsed?.Diagnostics ?? [];
        var failedTests = ReadFailedTests(request) ?? parsed?.FailedTests ?? [];
        if (ReadDiagnostics(request) is not null && Count(request, "errors") is null && parsed is null)
            counts = counts with
            {
                Errors = diagnostics.Count(d => d.Severity == CheckSeverities.Error),
                Warnings = diagnostics.Count(d => d.Severity == CheckSeverities.Warning),
            };
        var truncated = parsed?.Truncated ?? false;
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
            await client.ReplyAsync(request, new { run = Store.Get(id)?.Wire() }, ct);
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
        await client.ReplyAsync(request, new { run = Store.Get(run.Id)?.Wire() }, ct);
    }

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);

    private static int? Count(JsonRpcRequest request, string name)
        => request.GetParam(name) is { ValueKind: JsonValueKind.Number } el && el.TryGetInt32(out var n) && n >= 0 ? n : null;

    private static List<CheckDiagnostic>? ReadDiagnostics(JsonRpcRequest request)
    {
        if (request.GetParam("diagnostics") is not { ValueKind: JsonValueKind.Array } arr) return null;
        var list = new List<CheckDiagnostic>();
        foreach (var d in arr.EnumerateArray().Take(MaxReportedDiagnostics))
        {
            if (d.ValueKind != JsonValueKind.Object || CheckLimits.Clip(Str(d, "message"), CheckLimits.MaxMessageChars) is not { } msg) continue;
            list.Add(new CheckDiagnostic(CheckLimits.Clip(Str(d, "file"), CheckLimits.MaxPathChars), Int(d, "line"), Int(d, "col"),
                CheckSeverities.Normalize(Str(d, "severity") ?? "error"), CheckLimits.Clip(Str(d, "code"), CheckLimits.MaxCodeChars), msg));
        }
        return list;
    }

    private static List<CheckFailedTest>? ReadFailedTests(JsonRpcRequest request)
    {
        if (request.GetParam("failedTests") is not { ValueKind: JsonValueKind.Array } arr) return null;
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
