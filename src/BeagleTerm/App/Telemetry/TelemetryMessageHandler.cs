using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Telemetry;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Telemetry;

/// <summary>
/// The page's side of usage statistics and feedback. The page asks; this decides (through
/// <see cref="TelemetryService"/>, which owns the rule) and answers. Requests carry their ids and are
/// answered <c>{type}:result</c> / <c>{type}:error</c> (<c>lib/stores/rpc.ts</c>):
/// <list type="bullet">
///   <item><c>telemetry:status</c> — the mode (ask / on / off / disabled) and what the card and Settings show.</item>
///   <item><c>telemetry:decide {allow}</c> — the first-run card's or Settings' answer.</item>
///   <item><c>telemetry:close</c> — the card's X: no answer, and not asked again.</item>
///   <item><c>telemetry:preview</c> — today's batch exactly as it would be sent.</item>
///   <item><c>telemetry:log</c> — the local log of what was sent.</item>
///   <item><c>telemetry:delete</c> — "Delete my data". <c>telemetry:resetId</c> — a new install id.</item>
///   <item><c>telemetry:note {key}</c> — fire-and-forget: the page saw a widget, a panel or a chat open.
///   Only keys from the schema's feature list with a page-reportable prefix are counted.</item>
///   <item><c>feedback:preview</c> / <c>feedback:send</c> — the feedback dialog.</item>
/// </list>
/// <c>telemetry:changed</c> is broadcast with the status whenever it changes.
///
/// <para>
/// A status carries <c>askNow</c>: whether the card shows. This side knows whether the question is open; whether it may
/// be asked yet is the session server's (<c>firstTask.get</c>). Until that server has said yes, nothing is asked; its yes
/// is for good, since a first task cannot stop having happened.
/// </para>
/// </summary>
internal sealed class TelemetryMessageHandler : IMessageHandler, IDisposable
{
    /// <summary>What a page may report: what only it can see. App start, crashes and sessions are the backend's.</summary>
    internal static readonly string[] PageReportablePrefixes = ["widget.", "panel.", "agent."];

    private readonly MessageSender _sender;
    private readonly Func<TelemetryService> _service;
    private readonly SessionStore? _store;
    private readonly Func<CancellationToken, Task<TallySnapshot?>>? _daemonSource;
    private readonly Func<FirstTaskQuestion, CancellationToken, Task<bool>>? _mayAsk;
    private readonly object _statusGate = new();
    private readonly EventSubscriptionTracker _tracker = new();
    private int _subscribed;
    /// <summary>The session server has said the question may be asked. Under <see cref="_statusGate"/>.</summary>
    private bool _mayBeAsked;
    /// <summary>How often the first task was forgotten (E2E only): a word asked for before that says nothing after it.</summary>
    private int _forgotten;

    public TelemetryMessageHandler(MessageSender sender, Func<TelemetryService> service, SessionStore? store,
        Func<CancellationToken, Task<TallySnapshot?>>? daemonSource, Func<FirstTaskQuestion, CancellationToken, Task<bool>>? mayAsk = null)
    {
        _mayAsk = mayAsk;
        _sender = sender;
        _service = service;
        _store = store;
        _daemonSource = daemonSource;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        // Disk and network work runs off the transport's read thread.
        register("telemetry:status", StatusAsync);
        Offered("telemetry:decide", p => { Decide(p); return Task.CompletedTask; });
        Offered("telemetry:close", p => { Close(p); return Task.CompletedTask; });
        Offered("telemetry:preview", PreviewAsync);
        Offered("telemetry:log", p => { Log(p); return Task.CompletedTask; });
        Offered("telemetry:delete", DeleteAsync);
        Offered("telemetry:resetId", p => { ResetId(p); return Task.CompletedTask; });
        register("telemetry:note", p => { Note(p); return Task.CompletedTask; });
        register("telemetry:e2eReset", p => Task.Run(() => E2eResetAsync(p)));
        register("feedback:preview", p => Task.Run(() => FeedbackPreview(p)));
        register("feedback:send", p => Task.Run(() => FeedbackSendAsync(p)));

        // A build that does not offer usage statistics refuses these outright; status and feedback still answer.
        void Offered(string type, Func<JsonElement, Task> handle) => register(type, p => Task.Run(() =>
        {
            if (!Service().Withheld) return handle(p);
            _sender.ReplyError(type, RequestIds.From(p), "Not available in this build.");
            return Task.CompletedTask;
        }));
    }

    /// <summary>The service, wired to this router on first use (the daemon source, the change broadcast).</summary>
    private TelemetryService Service()
    {
        var service = _service();
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            if (_daemonSource is not null) service.DaemonSource = _daemonSource;
            _tracker.Track(() => service.StatusChanged += OnChanged, () => service.StatusChanged -= OnChanged);
        }
        return service;
    }

    private void OnChanged()
    {
        _ = AnnounceAsync();
    }

    /// <summary>The status to every page, after it changed or the first task happened.</summary>
    internal async Task AnnounceAsync()
    {
        try { await SayStatusAsync(s => _sender.Send("telemetry:changed", s)).ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticLog.Log($"[Telemetry] status broadcast failed ({ex.GetType().Name})"); }
    }

    /// <summary>
    /// Says the status, with <c>askNow</c>. Read again after the session server answered, and said under a lock: a status
    /// from before an answer never follows the one from after it, which would bring an answered question back. Two words of
    /// the server may arrive in either order: a "no" from before the first task does not take back the "yes" from after it.
    /// </summary>
    private async Task SayStatusAsync(Action<Dictionary<string, object?>> say)
    {
        var service = Service();
        int forgotten;
        lock (_statusGate) forgotten = _forgotten;
        var may = Open(service.Status()) && _mayAsk is not null
            && await _mayAsk(new FirstTaskQuestion(Open: true), CancellationToken.None).ConfigureAwait(false);
        lock (_statusGate)
        {
            if (forgotten == _forgotten) _mayBeAsked |= may;
            var status = service.Status();
            status["askNow"] = _mayBeAsked && Open(status);
            say(status);
        }

        static bool Open(Dictionary<string, object?> status) => status["mode"] as string == "ask" && status["closed"] is not true;
    }

    private async Task StatusAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var service = Service();
        // The page asks for this as soon as it is up: process start to here is the startup time.
        try { service.RecordStartupOnce(DateTime.Now - Process.GetCurrentProcess().StartTime); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        await SayStatusAsync(s => _sender.Reply("telemetry:status", ids, s)).ConfigureAwait(false);
    }

    private void Decide(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (!payload.TryGetProperty("allow", out var a) || a.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            _sender.ReplyError("telemetry:decide", ids, "allow must be true or false");
            return;
        }
        var service = Service();
        // With the statuses that are read and said (SayStatusAsync): one read before this answer is not said after it.
        lock (_statusGate)
        {
            service.Decide(a.GetBoolean());
            _sender.Reply("telemetry:decide", ids, service.Status());
        }
    }

    private void Close(JsonElement payload)
    {
        var service = Service();
        // As for an answer: a status read before this is not said after it.
        lock (_statusGate)
        {
            service.Close();
            _sender.Reply("telemetry:close", RequestIds.From(payload), service.Status());
        }
    }

    private async Task PreviewAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var batch = await Service().PreviewAsync(CancellationToken.None).ConfigureAwait(false);
            _sender.Reply("telemetry:preview", ids, new Dictionary<string, object?>
            {
                ["payload"] = batch,
                ["json"] = batch.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[Telemetry] preview failed ({ex.GetType().Name})");
            _sender.ReplyError("telemetry:preview", ids, "Could not build the preview.");
        }
    }

    private void Log(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        _sender.Reply("telemetry:log", ids, new Dictionary<string, object?> { ["entries"] = new JsonArray(Service().Log().Select(e => (JsonNode)e).ToArray()) });
    }

    private async Task DeleteAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var r = await Service().DeleteMyDataAsync(CancellationToken.None).ConfigureAwait(false);
            _sender.Reply("telemetry:delete", ids, new Dictionary<string, object?>
            {
                ["ids"] = r.Ids, ["deleted"] = r.Deleted, ["failed"] = r.Failed, ["collectorContacted"] = r.CollectorContacted,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[Telemetry] delete failed ({ex.GetType().Name})");
            _sender.ReplyError("telemetry:delete", ids, "Could not delete the data.");
        }
    }

    private void ResetId(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var service = Service();
        service.ResetInstallId();
        _sender.Reply("telemetry:resetId", ids, service.Status());
    }

    /// <summary>A fact from the page. Anything not on the list is dropped without a word: the page cannot widen what is counted.</summary>
    internal void Note(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String) return;
        var key = k.GetString();
        if (key is null || key.Length > 64 || !PageReportablePrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal))) return;
        Service().Count(key);   // the tally drops any key the schema does not list
    }

    private async Task E2eResetAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var service = Service();
        // The first task is forgotten before the answer is: the reset announces a status, which must find it gone.
        if (_mayAsk is not null) await _mayAsk(new FirstTaskQuestion(Open: false, StartOver: true), CancellationToken.None).ConfigureAwait(false);
        lock (_statusGate) { _forgotten++; _mayBeAsked = false; }
        if (!service.ResetForE2e())
        {
            _sender.ReplyError("telemetry:e2eReset", ids, "Not available in this build.");
            return;
        }
        await SayStatusAsync(s => _sender.Reply("telemetry:e2eReset", ids, s)).ConfigureAwait(false);
    }

    private FeedbackDraft BuildDraft(JsonElement payload)
    {
        string? Str(string name) => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var e)
            && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var diagnostics = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("includeDiagnostics", out var d)
            && d.ValueKind == JsonValueKind.True;
        var service = Service();
        var mode = service.Status()["mode"] as string ?? "disabled";
        // Bounded before anything is built from it: the text is cut to 4000 characters by the builder.
        var text = Str("text");
        if (text is { Length: > FeedbackBuilder.MaxTextChars * 4 }) text = text[..(FeedbackBuilder.MaxTextChars * 4)];
        return FeedbackBuilder.Build(Str("kind"), text, diagnostics, service.App,
            key => SafeSetting(key), mode, service.RecentErrors(), service.Schema);
    }

    private string? SafeSetting(string key)
    {
        try { return _store?.GetUiPreference(key); }
        catch (Exception ex) { DiagnosticLog.Log($"[Telemetry] setting unreadable ({ex.GetType().Name})"); return null; }
    }

    private void FeedbackPreview(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var draft = BuildDraft(payload);
            _sender.Reply("feedback:preview", ids, new Dictionary<string, object?>
            {
                ["payload"] = draft.Payload,
                ["json"] = draft.Payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                ["githubUrl"] = draft.GitHubUrl,
                ["valid"] = draft.Problems.Count == 0,
                ["collectorLive"] = Service().Collector is not null,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[Telemetry] feedback preview failed ({ex.GetType().Name})");
            _sender.ReplyError("feedback:preview", ids, "Could not build the feedback message.");
        }
    }

    private async Task FeedbackSendAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var draft = BuildDraft(payload);
            if (draft.Problems.Count > 0 || ((string?)draft.Payload["text"])?.Length is null or 0)
            {
                _sender.ReplyError("feedback:send", ids, "Write a few words first.");
                return;
            }
            var outcome = await Service().SendFeedbackAsync(draft.Payload, CancellationToken.None).ConfigureAwait(false);
            switch (outcome)
            {
                case TelemetryService.FeedbackOutcome.Sent:
                    _sender.Reply("feedback:send", ids, new Dictionary<string, object?> { ["sent"] = true });
                    break;
                case TelemetryService.FeedbackOutcome.NoCollector:
                    _sender.ReplyError("feedback:send", ids, "The feedback service is not running yet. Open a GitHub issue instead.");
                    break;
                case TelemetryService.FeedbackOutcome.Rejected:
                    _sender.ReplyError("feedback:send", ids, "The feedback service refused the message. Open a GitHub issue instead.");
                    break;
                default:
                    _sender.ReplyError("feedback:send", ids, "The feedback service could not be reached. Try again later, or open a GitHub issue.");
                    break;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[Telemetry] feedback send failed ({ex.GetType().Name})");
            _sender.ReplyError("feedback:send", ids, "Could not send the feedback.");
        }
    }

    public void Dispose() => _tracker.Dispose();
}

/// <summary>What the session server is asked before the question shows: is it open (neither answered nor closed), and (E2E only) forget the first task.</summary>
internal sealed record FirstTaskQuestion(bool Open, bool StartOver = false);
