using System.Text.Json;
using BeagleTerm.App.Capabilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// A paired phone's terminal view and input (docs/design/web-client/DESIGN.md, W5; W3-contract.md §3.6). Every
/// message here is a DEVICE's: the desktop page never sends one, and the web host's gate decides which scope may
/// send which (<c>DeviceGate</c>). Each is routed like every read — to the daemon that owns the terminal, named by
/// the request's <c>sessionManagerId</c>, else this computer's (<see cref="SessionManagerBridgeResolver.RouteFor"/>)
/// — and the daemon decides everything that matters.
///
/// <list type="bullet">
/// <item><c>screen:watch {processId}</c> → <c>process.watch {styles: true}</c>: a snapshot, then row deltas with
/// styled runs, as <c>screen:event {watchId, event}</c> pushes. Read-only by construction: a watch reads the
/// daemon's redacted screen, never claims the terminal, never touches flow control and never resizes it — a
/// phone NEVER changes a desktop terminal's cols×rows. <c>screen:unwatch {watchId}</c> ends one.</item>
/// <item><c>screen:input {processId, data, force?}</c> (respond) and <c>screen:inputAny</c> (the Full terminal
/// scope) → <c>process.input {device: true, fullTerminal?}</c>: the key bar and quick answers, as raw bytes. The
/// daemon's device policy (<c>InputPolicy.RemoteUserKeys</c>) holds them to an agent's terminal unless Full
/// terminal, refuses a secret prompt, refuses while someone has an unsent line at the computer, and writes a
/// terminal another client holds only with that holder named in <c>force</c>.</item>
/// <item><c>msg:send {processId, text, force?}</c> (respond) → <c>msg.send {mode: typed, interrupt: true, device:
/// true}</c>: the compose box. Typed into the terminal NOW as the user's own words, whatever it is doing, its Enter
/// confirmed; the reply says sent or not submitted. A terminal is never queued by BeagleTerm: a TUI that is busy
/// (Claude Code mid-turn) queues typed input itself. BeagleTerm's prompt queue is the chat surfaces' (<c>/acp</c>,
/// <c>/claude</c>), never a terminal's. An unsent line at the computer refuses it (<c>draft-present</c>).</item>
/// </list>
///
/// <para>
/// <c>typeWhileHeld: true</c> is the WEB HOST's word, never a device's (the hub strips it from every frame and
/// sets it only where the device's session already said "Type anyway" for this terminal — <c>HeldTerminalGrants</c>):
/// a request that carries it and is refused because another window holds the terminal is sent once more naming that
/// holder, exactly as "Type anyway" would. The holder keeps the terminal and shows every key; nothing else is lifted —
/// the daemon still judges the secret prompt, the desktop draft and the agent rule on the resend.
/// </para>
/// <para>
/// <c>device: true</c> only narrows: a window that relays a phone asks to be held to the device rules, which every
/// remote window already is. Refusals pass on the daemon's fixed words and its <c>reason</c> as the code.
/// </para>
/// <para>
/// A daemon that does not declare <c>input.device</c> in <c>server.capabilities</c> (one older than W5 — a WSL/SSH
/// host <c>RemoteHostWatch</c> attached, addressed <c>host:&lt;connection key&gt;</c>) would ignore the flag and apply
/// the W1 rules, which let a remote window type into a plain shell or a password prompt. Typing is refused there
/// (<c>too-old</c>); watching is not, it only reads.
/// </para>
/// </summary>
internal sealed class ScreenHandler : IMessageHandler, IDisposable
{
    private const int MaxIdChars = 128;
    /// <summary>Raw key bytes, base64: a key bar press or a quick answer is a few bytes.</summary>
    private const int MaxInputBase64Chars = 4096;
    /// <summary>The compose box's line (the daemon's own bound on a typed message, <c>MessageRpcHandler.MaxTypedChars</c>).</summary>
    private const int MaxTextChars = 4096;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly BridgeNotificationRouter _notifications;
    private readonly Func<string?> _defaultSessionManagerId;
    /// <summary>Routes whose daemon declared <c>input.device</c>, until when that answer is trusted, and whether it checks for a prompt.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Until, bool AtPrompt)> _deviceInput = new(StringComparer.Ordinal);
    private static readonly TimeSpan CapabilityTrust = TimeSpan.FromMinutes(1);

    /// <summary>The daemon feature that says it applies the device input rules (<c>ProcessRpcHandler.DeviceInputFeature</c>).</summary>
    internal const string DeviceInputFeature = "input.device";

    /// <summary>The daemon feature that says it types a line only at a shell's prompt when asked to (<c>ProcessRpcHandler.AtPromptInputFeature</c>).</summary>
    internal const string AtPromptInputFeature = "input.atPrompt";

    /// <summary>
    /// The web host's mark on a device's typing request: this device session already allowed typing into this
    /// terminal while another window holds it. Set only by the web host's hub (<c>HeldTerminalGrants</c>).
    /// </summary>
    internal const string TypeWhileHeldField = "typeWhileHeld";

    /// <summary>The daemon's refusal reason for a terminal another client holds (<c>InputOutcome.Held</c>).</summary>
    private const string HeldReason = "held";

    private static bool TypeWhileHeld(JsonElement payload) =>
        payload.TryGetProperty(TypeWhileHeldField, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>The holder a refusal names when it is "another window holds it", else null.</summary>
    private static string? HeldBy(BridgeReply reply)
    {
        if (!reply.IsRefused) return null;
        var reason = BridgeRefusals.DataString(reply.Refusal, "reason") ?? BridgeRefusals.DataString(reply.Refusal, "code");
        return reason == HeldReason ? BridgeRefusals.HolderClientId(reply.Refusal) : null;
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public ScreenHandler(MessageSender sender, SessionManagerBridgeResolver routes, SessionTransportRegistry registry,
        Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _defaultSessionManagerId = defaultSessionManagerId;
        // The daemon's watch lines, to this backend's page(s) — on the web host, the hub sends each to the one
        // socket that holds the watch.
        _notifications = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["process.watchEvent"] = "screen:event",
        }, registry: registry);
        _pipeline = new BridgeRequestPipeline(routes,
            (bridge, sessionManagerId) => _notifications.WireIfNeeded(bridge, sessionManagerId), nameof(ScreenHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("screen:watch", HandleWatchAsync);
        register("screen:unwatch", HandleUnwatchAsync);
        register("screen:input", p => HandleInputAsync("screen:input", p, fullTerminal: false));
        register("screen:inputAny", p => HandleInputAsync("screen:inputAny", p, fullTerminal: true));
        register("screen:resume", HandleResumeAsync);
        register("msg:send", HandleSendAsync);
        register("screen:commands", HandleCommandsAsync);
        register("prompt:get", HandlePromptGetAsync);
        register("prompt:answer", HandlePromptAnswerAsync);
    }

    /// <summary>The fields one console prompt asks at most (<c>Get-Credential</c> is two; a mandatory-parameter prompt a few).</summary>
    private const int MaxPromptFields = 32;
    private const int MaxPromptChoices = 64;

    /// <summary>
    /// <c>prompt:get {promptId}</c> → <c>sm.promptGet</c>: what a console prompt asks (its message, fields, choices,
    /// whether its answer is a secret), for the phone to draw beside the host notice that names it. Never an answer.
    /// </summary>
    private async Task HandlePromptGetAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("prompt:get", payload);
        if (Id(payload, "promptId") is not { } promptId)
        {
            scope.Error("Missing 'promptId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.promptGet",
            Window.Into(new Dictionary<string, object?> { ["promptId"] = promptId }), scope);
        if (Refused(reply, scope, "sm.promptGet")) return;
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.promptGet"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["promptId"] = promptId,
            ["sessionManagerId"] = sessionManagerId,
            ["prompt"] = result.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : null,
            ["ended"] = result.TryGetProperty("ended", out var e) && e.ValueKind == JsonValueKind.Object ? e.Clone() : null,
        });
    }

    /// <summary>
    /// <c>prompt:answer {promptId, values? | choices? | cancel?}</c> (the Full terminal scope: answering a shell's
    /// prompt is typing into it) → <c>sm.promptAnswer</c> as the remote window. The daemon takes a plain answer or a
    /// cancel; an answer that is a secret (a masked field, a credential) it refuses here (<c>verification-required</c>)
    /// — that one comes through <c>/api/prompt/answer</c>, with a fresh WebAuthn assertion. Values are relayed as sent
    /// and never logged; the reply carries none. A lost race is refused with where the prompt was answered
    /// (<c>answered</c>, <c>on</c>).
    /// </summary>
    private async Task HandlePromptAnswerAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("prompt:answer", payload);
        if (Id(payload, "promptId") is not { } promptId)
        {
            scope.Error("Missing 'promptId'", "bad-request");
            return;
        }
        var args = Window.Into(new Dictionary<string, object?> { ["promptId"] = promptId, ["device"] = true });
        if (payload.TryGetProperty("cancel", out var c) && c.ValueKind == JsonValueKind.True) args["cancel"] = true;
        else if (PromptValues(payload) is not { } answer)
        {
            scope.Error("The answer is not one the prompt can take", "invalid");
            return;
        }
        else
        {
            if (answer.Values is { } v) args["values"] = v;
            if (answer.Choices is { } ch) args["choices"] = ch;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.promptAnswer", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            var data = new Dictionary<string, object?>(StringComparer.Ordinal) { ["promptId"] = promptId };
            if (BridgeRefusals.DataString(refusal, "on") is { } on) data["on"] = on;
            scope.Error(refusal.Message ?? "sm.promptAnswer failed", BridgeRefusals.DataString(refusal, "reason"), data);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["promptId"] = promptId, ["answered"] = true });
    }

    /// <summary>
    /// A console prompt answer's parts, as a device sent them: string values by field name, or choice indexes. Null when
    /// either is malformed or over its bound (the daemon checks the answer against what was asked).
    /// </summary>
    internal static (Dictionary<string, string>? Values, List<int>? Choices)? PromptValues(JsonElement payload)
    {
        Dictionary<string, string>? values = null;
        List<int>? choices = null;
        if (payload.TryGetProperty("values", out var v) && v.ValueKind != JsonValueKind.Null)
        {
            if (v.ValueKind != JsonValueKind.Object) return null;
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in v.EnumerateObject())
            {
                if (values.Count >= MaxPromptFields || p.Name.Length is 0 or > MaxIdChars || p.Value.ValueKind != JsonValueKind.String) return null;
                values[p.Name] = p.Value.GetString()!;
            }
        }
        if (payload.TryGetProperty("choices", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() > MaxPromptChoices) return null;
            choices = [];
            foreach (var e in c.EnumerateArray())
            {
                if (!e.TryGetInt32(out var i)) return null;
                choices.Add(i);
            }
        }
        return values is null && choices is null ? null : (values, choices);
    }

    private (string? SessionManagerId, ReplyScope Scope) Begin(string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        return (sessionManagerId, ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId));
    }

    private static string? Id(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
        && el.GetString() is { Length: > 0 and <= MaxIdChars } s ? s : null;

    private async Task HandleWatchAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("screen:watch", payload);
        if (Id(payload, "processId") is not { } processId)
        {
            scope.Error("Missing 'processId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.watch",
            Window.Into(new Dictionary<string, object?> { ["processId"] = processId, ["styles"] = true }), scope);
        if (Refused(reply, scope, "process.watch")) return;
        if (!reply.TryGetResult(out var result) || Str(result, "watchId") is not { } watchId)
        {
            scope.Error(BridgeRefusals.NoResult("process.watch"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["watchId"] = watchId,
            ["processId"] = processId,
            ["sessionManagerId"] = sessionManagerId,
            ["intervalMs"] = result.TryGetProperty("intervalMs", out var i) ? i.Clone() : null,
            ["daemonInstanceId"] = Str(result, "daemonInstanceId"),
        });
    }

    /// <summary>
    /// <c>screen:commands {processId}</c> → the slash commands the agent in that terminal offers, read on the
    /// terminal's host (the daemon's <c>agentcmd.list</c>: its common built-ins, then its command and skill files'
    /// names and one-line descriptions). The phone names the terminal only; the agent and the directory are the
    /// daemon's records.
    /// </summary>
    private async Task HandleCommandsAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("screen:commands", payload);
        if (Id(payload, "processId") is not { } processId)
        {
            scope.Error("Missing 'processId'", "bad-request");
            return;
        }
        if (await _pipeline.AcquireAsync(sessionManagerId, scope) is not { } bridge) return;
        AgentCommandsOutcome outcome;
        try
        {
            outcome = await new AgentCommandsProxy(bridge).ListAsync(processId);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ScreenHandler] agentcmd.list failed on the bridge: {ex}");
            scope.Error($"The session server did not answer: {ErrorSanitizer.ForClient(ex)}");
            return;
        }
        if (outcome.Result is not { } listing)
        {
            scope.Error(outcome.Error ?? "The host could not list the commands", outcome.Code);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            ["agent"] = listing.Agent,
            ["common"] = listing.Common,
            ["available"] = listing.Available,
            ["truncated"] = listing.Truncated,
        });
    }

    private async Task HandleUnwatchAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("screen:unwatch", payload);
        if (Id(payload, "watchId") is not { } watchId)
        {
            scope.Error("Missing 'watchId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.unwatch",
            new Dictionary<string, object?> { ["watchId"] = watchId }, scope);
        if (Refused(reply, scope, "process.unwatch")) return;
        var unwatched = reply.TryGetResult(out var r) && r.TryGetProperty("unwatched", out var u) && u.ValueKind == JsonValueKind.True;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["watchId"] = watchId, ["unwatched"] = unwatched });
    }

    /// <summary>
    /// <c>screen:resume {processId}</c> → <c>process.resume</c>: continues a program Ctrl+Z stopped. The watch's
    /// <c>state</c> says when one is (<c>suspended</c>) and when it runs again.
    /// </summary>
    private async Task HandleResumeAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("screen:resume", payload);
        if (Id(payload, "processId") is not { } processId)
        {
            scope.Error("Missing 'processId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.resume",
            Window.Into(new Dictionary<string, object?> { ["processId"] = processId }), scope);
        if (Refused(reply, scope, "process.resume", processId)) return;
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("process.resume"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            ["suspended"] = result.TryGetProperty("suspended", out var s) && s.ValueKind == JsonValueKind.True,
        });
    }

    private async Task HandleInputAsync(string method, JsonElement payload, bool fullTerminal)
    {
        var (sessionManagerId, scope) = Begin(method, payload);
        var processId = Id(payload, "processId");
        var data = payload.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String
            && d.GetString() is { Length: > 0 and <= MaxInputBase64Chars } s ? s : null;
        if (processId is null || data is null)
        {
            scope.Error("Missing 'processId' or 'data'", "bad-request");
            return;
        }
        var args = Window.Into(new Dictionary<string, object?>
        {
            ["processId"] = processId,
            ["data"] = data,
            ["device"] = true,
        });
        if (fullTerminal) args["fullTerminal"] = true;
        var atPrompt = fullTerminal && payload.TryGetProperty("atPrompt", out var ap) && ap.ValueKind == JsonValueKind.True;
        if (atPrompt) args["atPrompt"] = true;
        if (Id(payload, "force") is { } force) args["force"] = force;
        // The key's number, so the phone may send it again when no answer came (TypedKeys).
        var numbered = Id(payload, "typist") is { } && payload.TryGetProperty("typed", out var typed) && typed.ValueKind == JsonValueKind.Object;
        if (numbered) (args["typist"], args["typed"]) = (Id(payload, "typist"), payload.GetProperty("typed"));

        if (!await DaemonAppliesDeviceRulesAsync(sessionManagerId, scope, atPrompt)) return;
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.input", args, scope);
        var whileHeld = false;
        if (!args.ContainsKey("force") && TypeWhileHeld(payload) && HeldBy(reply) is { } holder)
        {
            args["force"] = holder;
            reply = await _pipeline.SendAsync(sessionManagerId, "process.input", args, scope);
            whileHeld = true;
        }
        if (Refused(reply, scope, "process.input", processId, numbered)) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId, ["written"] = true, ["typedWhileHeld"] = whileHeld,
            ["typed"] = reply.TryGetResult(out var result) && result.TryGetProperty("typed", out var taken)
                && taken.ValueKind == JsonValueKind.Object ? (object)taken : null,
        });
    }

    private async Task HandleSendAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("msg:send", payload);
        var processId = Id(payload, "processId");
        var text = payload.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (processId is null || string.IsNullOrWhiteSpace(text) || text.Length > MaxTextChars)
        {
            scope.Error("Missing 'processId' or 'text'", "bad-request");
            return;
        }
        var args = Window.Into(new Dictionary<string, object?>
        {
            ["to"] = processId,
            ["text"] = text,
            ["mode"] = "typed",
            // Now, never when ready: the terminal's own program decides what a line typed mid-turn does.
            ["interrupt"] = true,
            ["device"] = true,
            ["label"] = "phone",
        });
        if (Id(payload, "force") is { } force) args["force"] = force;

        if (!await DaemonAppliesDeviceRulesAsync(sessionManagerId, scope)) return;
        var reply = await _pipeline.SendAsync(sessionManagerId, "msg.send", args, scope);
        var whileHeld = false;
        if (!args.ContainsKey("force") && TypeWhileHeld(payload)
            && (HeldBy(reply) ?? HeldDelivery(reply)) is { } holder)
        {
            args["force"] = holder;
            reply = await _pipeline.SendAsync(sessionManagerId, "msg.send", args, scope);
            whileHeld = true;
        }
        if (Refused(reply, scope, "msg.send", processId)) return;
        if (FirstDelivery(reply) is not { } delivery || !reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("msg.send"));
            return;
        }
        // Only the outcome, in the daemon's own words: what became of it, and why not.
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            ["messageId"] = Str(result, "messageId"),
            ["status"] = Str(delivery, "status"),
            ["reason"] = Str(delivery, "reason"),
            ["state"] = Str(delivery, "state"),
            ["holderClientId"] = Str(delivery, "holderClientId"),
            ["queued"] = delivery.TryGetProperty("queued", out var q) && q.ValueKind == JsonValueKind.True,
            ["submitted"] = delivery.TryGetProperty("submitted", out var sub) && sub.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? sub.GetBoolean() : null,
            ["typedWhileHeld"] = whileHeld,
        };
        scope.Result(fields);
    }

    /// <summary>A <c>msg.send</c> reply's first delivery, or null.</summary>
    private static JsonElement? FirstDelivery(BridgeReply reply) =>
        reply.TryGetResult(out var result) && result.TryGetProperty("results", out var results)
        && results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0 ? results[0] : null;

    /// <summary>The holder a <c>msg.send</c> delivery names when it was refused as held, else null.</summary>
    private static string? HeldDelivery(BridgeReply reply) =>
        FirstDelivery(reply) is { } d && Str(d, "reason") == HeldReason ? Str(d, "holderClientId") : null;

    /// <summary>
    /// Whether the daemon this request routes to applies the device input rules; when not, the request is answered
    /// (refused <c>too-old</c>, or the pipeline's own failure) and false returned. A yes is trusted for a minute.
    /// One that would ignore <paramref name="atPrompt"/> and type into whatever is there is refused <c>cannot-check</c>.
    /// </summary>
    private async Task<bool> DaemonAppliesDeviceRulesAsync(string? sessionManagerId, ReplyScope scope, bool atPrompt = false)
    {
        var key = sessionManagerId ?? "";
        if (_deviceInput.TryGetValue(key, out var known) && known.Until > DateTime.UtcNow && (known.AtPrompt || !atPrompt)) return true;
        var reply = await _pipeline.SendAsync(sessionManagerId, "server.capabilities", null, scope);
        if (reply.Answered) return false;
        if (reply.TryGetResult(out var result) && result.TryGetProperty("features", out var features)
            && features.ValueKind == JsonValueKind.Array
            && features.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == DeviceInputFeature))
        {
            var checks = features.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == AtPromptInputFeature);
            _deviceInput[key] = (DateTime.UtcNow + CapabilityTrust, checks);
            if (checks || !atPrompt) return true;
            scope.Error("That computer's BeagleTerm is too old to tell a shell's prompt. Nothing was typed.", "cannot-check");
            return false;
        }
        scope.Error("That computer's BeagleTerm is too old to take typing from a phone. Update it, then try again.", "too-old");
        return false;
    }

    /// <summary>A daemon refusal answered with its words and reason (and the holder a takeover names); true when refused.</summary>
    private static bool Refused(BridgeReply reply, ReplyScope scope, string rpcMethod, string? processId = null, bool numbered = false)
    {
        if (reply.Answered) return true;
        if (!reply.IsRefused) return false;
        var refusal = reply.Refusal!;
        var reason = BridgeRefusals.DataString(refusal, "reason") ?? BridgeRefusals.DataString(refusal, "code")
            // Without a code the phone takes it for a lost link and sends the key again.
            ?? (numbered ? BridgeRefusals.RefusedCode : null);
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (processId is not null) data["processId"] = processId;
        if (BridgeRefusals.HolderClientId(refusal) is { } holder) data["holderClientId"] = holder;
        if (BridgeRefusals.DataString(refusal, "heldBy") is { } heldBy) data["heldBy"] = heldBy;
        if (BridgeRefusals.TypedThrough(refusal) is { } through) data["typedThrough"] = through;
        if (BridgeRefusals.DataString(refusal, "state") is { } state) data["state"] = state;
        scope.Error(refusal.Message ?? $"{rpcMethod} failed", reason, data);
        return true;
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public void Dispose() => _notifications.Dispose();
}
