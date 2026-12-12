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

    /// <summary>The open prompts of every console command on this daemon.</summary>
    internal ConsolePromptBroker Prompts { get; } = new();

    private void RegisterPrompts()
    {
        Register(PromptAnswerMethod, RpcWork.Plumbing, HandleSmPromptAnswer);
        Register(PromptsMethod, RpcWork.Plumbing, HandleSmPrompts);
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
                record.CancelReason = reason;
                _ = StopRunningAsync(sm, record, sessionId, executionId);
            }));

    /// <summary>
    /// <c>sm.promptAnswer { sessionId, promptId, values?: { name: value }, choices?: [int], cancel?: true }</c> →
    /// <c>{ answered: true }</c>. Refused (<c>data.reason</c>): <c>prompt-gone</c> — not open any more (answered elsewhere,
    /// cancelled, timed out); <c>not-owner</c> — the caller is not the client the manager's commands run for;
    /// <c>invalid</c> — the answer does not fit what was asked. The reply never carries a value.
    /// </summary>
    private async Task HandleSmPromptAnswer(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var promptId = request.GetStringParam("promptId");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(promptId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "sessionId and promptId are required", new { reason = "invalid" }, cancellationToken);
            return;
        }
        if (!Prompts.TryGet(promptId, out var open) || open.SessionId != sessionId)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "That prompt is no longer waiting for an answer", new { reason = "prompt-gone" }, cancellationToken);
            return;
        }
        if (!_registry.TryGet(sessionId, out var sm) || !sm.IsOwnedBy(client.Id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidRequest,
                "Only the window running this command can answer its prompt", new { reason = "not-owner" }, cancellationToken);
            return;
        }

        ConsolePromptAnswer? answer = null;
        if (request.GetParam("cancel")?.ValueKind != JsonValueKind.True)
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

        if (!Prompts.TryAnswer(promptId, answer))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "That prompt is no longer waiting for an answer", new { reason = "prompt-gone" }, cancellationToken);
            return;
        }
        await client.ReplyAsync(request, new { answered = true, promptId }, cancellationToken);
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
