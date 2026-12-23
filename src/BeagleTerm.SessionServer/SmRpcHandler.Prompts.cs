using System.Text.Json;
using BeagleTerm.PowerShell.Prompts;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Console prompts over the wire (<see cref="ConsolePromptBroker"/>): <c>sm.promptAnswer</c> and <c>sm.prompts</c>.
/// </summary>
internal sealed partial class SmRpcHandler
{
    internal const string PromptAnswerMethod = "sm.promptAnswer";
    internal const string PromptsMethod = "sm.prompts";
    internal const string PromptGetMethod = "sm.promptGet";

    /// <summary>The open prompts of every console command on this daemon.</summary>
    internal ConsolePromptBroker Prompts { get; } = new();

    /// <summary>
    /// Sends a running command its stop. Tests hold it up, so that the command is over first — which otherwise happens
    /// now and then, as a prompt ends its command without waiting for the stop.
    /// </summary>
    internal Func<CancellationTokenSource, Task> SendStop { get; set; } = static cts => cts.CancelAsync();

    private void RegisterPrompts()
    {
        Register(PromptAnswerMethod, RpcWork.Plumbing, HandleSmPromptAnswer);
        Register(PromptsMethod, RpcWork.Plumbing, HandleSmPrompts);
        Register(PromptGetMethod, RpcWork.Plumbing, HandleSmPromptGet);
    }

    /// <summary>
    /// The answerer for one execution's prompts: everything it reports goes the execution's own way — the transcript
    /// under the report lock, the notifications to the manager's client, a stop through the cancel path with the reason
    /// its cancelled completion carries.
    /// </summary>
    private IConsolePromptHandler PromptsFor(SessionManagerInstance sm, string sessionId, string executionId,
        SmExecutionRecord record) =>
        Prompts.For(sessionId, executionId, new ConsolePromptBroker.Reporter(
            Notify: sm.SendNotificationAsync,
            RecordTranscript: display => record.TryReport((sm, executionId, record, display), static s =>
            {
                s.record.FlushHeldLocked();
                s.sm.Console.AppendOutput(new BeagleTerm.PowerShell.Types.OutputBlock
                {
                    Content = Secrets.SecretText.Redact(s.display),
                    Stream = BeagleTerm.PowerShell.Types.OutputStream.Stdout,
                }, s.executionId);
            }),
            StopExecution: reason =>
            {
                record.RecordCancelReason(reason);
                _ = StopRunningAsync(record);
                // The prompt's stop is a cancel like sm.cancel's, with the same backstop: the command's cleanup may hang.
                _ = AbandonIfStillRunningAsync(sm, record, executionId);
            }));

    /// <summary>
    /// <c>sm.promptAnswer { sessionId?, promptId, values?: { name: value }, choices?: [int], cancel?: true }</c> →
    /// <c>{ answered: true }</c>. Who may answer:
    /// <list type="bullet">
    /// <item>the client the manager's commands run for (the window's bridge), and any window of this computer;</item>
    /// <item>a remote window (the paired phone, through the web host, whose gate holds it to the device's typing
    /// scope) — and for a prompt whose answer carries a secret (<see cref="ConsolePromptBroker.Sensitive"/>) only with
    /// <c>approvedBy {deviceId, method: "webauthn"}</c>, which the web host adds after verifying a fresh assertion
    /// bound to this prompt. A cancel carries no value and needs no verification.</item>
    /// </list>
    /// The first answer wins, from whichever client. Refused (<c>data.reason</c>): <c>answered</c> — another client
    /// answered first (<c>data.on</c> says which: <c>desktop</c> / <c>web</c>); <c>prompt-gone</c> — not open any
    /// more (cancelled, timed out, stopped, or unknown); <c>not-owner</c>; <c>verification-required</c>;
    /// <c>invalid</c>. The reply never carries a value, and neither does any log line.
    /// </summary>
    private async Task HandleSmPromptAnswer(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        client.TryDeclareWindow(request);
        var sessionId = request.GetStringParam("sessionId");
        var promptId = request.GetStringParam("promptId");
        if (string.IsNullOrEmpty(promptId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "promptId is required", new { reason = "invalid" }, cancellationToken);
            return;
        }
        if (!Prompts.TryGet(promptId, out var open) || (!string.IsNullOrEmpty(sessionId) && open.SessionId != sessionId))
        {
            await RefuseEndedAsync(client, request, promptId, cancellationToken);
            return;
        }
        var owner = _registry.TryGet(open.SessionId, out var sm) && sm.IsOwnedBy(client.Id);
        if (!owner && !client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidRequest,
                "Only the window running this command can answer its prompt", new { reason = "not-owner" }, cancellationToken);
            return;
        }
        var cancel = request.GetParam("cancel")?.ValueKind == JsonValueKind.True;
        if (!client.IsLocalWindow && !owner && !cancel && ConsolePromptBroker.Sensitive(open.Request)
            && VerifiedPromptDevice(request) is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidRequest,
                "Verify on the phone to answer this, or answer it on the computer", new { reason = "verification-required" },
                cancellationToken);
            return;
        }

        ConsolePromptAnswer? answer = null;
        if (!cancel)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request.GetParam("values") is { ValueKind: JsonValueKind.Object } v)
            {
                foreach (var p in v.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String)
                    {
                        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                            "Every answered value is a string", new { reason = "invalid" }, cancellationToken);
                        return;
                    }
                    values[p.Name] = p.Value.GetString()!;
                }
            }
            List<int>? choices = null;
            if (request.GetParam("choices") is { ValueKind: JsonValueKind.Array } c)
            {
                choices = [];
                foreach (var e in c.EnumerateArray())
                {
                    if (!e.TryGetInt32(out var i))
                    {
                        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                            "Choices are indexes", new { reason = "invalid" }, cancellationToken);
                        return;
                    }
                    choices.Add(i);
                }
            }
            if (ConsolePromptBroker.Validate(open.Request, values, choices) is { } refusal)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal,
                    new { reason = "invalid" }, cancellationToken);
                return;
            }
            answer = new ConsolePromptAnswer(values, choices);
        }

        if (!Prompts.TryAnswer(promptId, answer, ClientKinds.Of(client)))
        {
            await RefuseEndedAsync(client, request, promptId, cancellationToken);
            return;
        }
        await client.ReplyAsync(request, new { answered = true, promptId }, cancellationToken);
    }

    /// <summary>
    /// The refusal an answer to a prompt that is not open gets: where it was answered when it was (<c>answered</c>,
    /// with <c>on</c>), else <c>prompt-gone</c>. The answer that lost a race lands here too, and hears who won.
    /// </summary>
    private async Task RefuseEndedAsync(ServerClient client, JsonRpcRequest request, string promptId, CancellationToken ct)
    {
        // The answer that won may still be closing the prompt: the ending is recorded as it leaves the open set.
        var ended = Prompts.Ended(promptId);
        if (ended is null && Prompts.TryGet(promptId, out var still) && still.Answer.Task.IsCompleted)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Already answered {ClientKinds.Where(still.AnsweredOn)}", new { reason = "answered", on = still.AnsweredOn }, ct);
            return;
        }
        if (ended is { Outcome: ConsolePromptBroker.Outcome.Answered or ConsolePromptBroker.Outcome.Cancelled } e)
        {
            var did = e.Outcome == ConsolePromptBroker.Outcome.Answered ? "answered" : "cancelled";
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Already {did} {ClientKinds.Where(e.On)}", new { reason = "answered", on = e.On }, ct);
            return;
        }
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "That prompt is no longer waiting for an answer", new { reason = "prompt-gone" }, ct);
    }

    /// <summary>
    /// The paired device a remote window's answer names as verified (<c>approvedBy: {deviceId, method: "webauthn"}</c>,
    /// which the web host adds only after checking a fresh assertion bound to the prompt), or null.
    /// </summary>
    private static string? VerifiedPromptDevice(JsonRpcRequest request)
    {
        if (request.GetParam("approvedBy") is not { ValueKind: JsonValueKind.Object } by) return null;
        var method = by.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        var device = by.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return method == "webauthn" && device is { Length: > 2 and <= 64 } && device.StartsWith("d_", StringComparison.Ordinal)
               && device.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? device : null;
    }

    /// <summary>
    /// <c>sm.promptGet { promptId }</c> → <c>{ prompt }</c> (the <c>sm.promptOpened</c> shape: what is asked, never an
    /// answer, a masked field's default never) for any window — the phone draws the prompt its host notice names — or
    /// <c>{ prompt: null, ended: { outcome, on } }</c> once it has closed.
    /// </summary>
    private async Task HandleSmPromptGet(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        var promptId = request.GetStringParam("promptId");
        if (string.IsNullOrEmpty(promptId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "promptId is required", cancellationToken);
            return;
        }
        if (Prompts.TryGet(promptId, out var open)
            && (client.IsWindow || (_registry.TryGet(open.SessionId, out var sm) && sm.IsOwnedBy(client.Id))))
        {
            await client.ReplyAsync(request, new { prompt = ConsolePromptBroker.Wire(open) }, cancellationToken);
            return;
        }
        var ended = Prompts.Ended(promptId);
        await client.ReplyAsync(request, new
        {
            prompt = (object?)null,
            ended = ended is null ? null : new
            {
                outcome = ConsolePromptBroker.OutcomeWord(ended.Outcome),
                on = ended.On,
            },
        }, cancellationToken);
    }

    /// <summary>
    /// <c>sm.prompts { sessionId }</c> → <c>{ prompts: [...] }</c>: the prompts still open on the manager's commands, in
    /// the <c>sm.promptOpened</c> shape — what a window that reloaded draws again.
    /// </summary>
    private async Task HandleSmPrompts(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "sessionId is required", cancellationToken);
            return;
        }
        var open = _registry.TryGet(sessionId, out var sm) && sm.IsOwnedBy(client.Id)
            ? Prompts.OpenFor(sessionId).Select(ConsolePromptBroker.Wire).ToArray()
            : [];
        await client.ReplyAsync(request, new { sessionId, prompts = open }, cancellationToken);
    }
}
