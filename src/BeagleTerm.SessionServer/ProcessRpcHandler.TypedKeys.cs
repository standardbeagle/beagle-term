using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A window's numbered keys (<c>process.input {typed: {run, seq, again, place}}</c>, <see cref="TypedKeys"/>): a key whose
/// answer never came can be sent again and is written once, in its place, or refused with a code that says why it was not.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>
    /// <c>process.typing {processId, typist}</c>: what a key typed now would show and go to, and how far that window's keys have
    /// been shown, for one that missed <see cref="TypedEchoWatch.Method"/>. It changes nothing.
    /// </summary>
    internal const string TypingMethod = "process.typing";

    private const int MaxPlaceLength = 64;

    /// <summary>One numbered key of a request; <see cref="None"/> for input without a number, which is written as it always was.</summary>
    private sealed class TypedTurn(TypedKeys.Turn? turn, TypedName name, ManagedProcess? terminal = null) : IDisposable
    {
        internal static readonly TypedTurn None = new(null, default);

        /// <summary>The request has its answer: nothing is written.</summary>
        public bool Answered { get; init; }

        /// <summary>The only place it may be typed into, for a key that waited.</summary>
        public string? Meant { get; init; }

        /// <summary>It is not typed, and is the next one still.</summary>
        public Task RefuseAsync(ServerClient client, JsonRpcRequest request, ManagedProcess managed, string code, CancellationToken ct) =>
            client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Not typed",
                new { processId = managed.Id, code, reason = code, typed = new { run = name.Run, through = turn?.Through ?? 0 } }, ct);

        /// <summary>
        /// A key that was written is spent, one that may have been too, and so is a signal key a stopped program is never given.
        /// So is one kept for its window because the program had ended (<see cref="ManagedProcess.Unread"/>): not counted, the keys right
        /// behind it would be refused as ahead of their turn, and kept nowhere.
        /// Any other refusal leaves it the next one.
        /// </summary>
        public void Settle(InputOutcome outcome)
        {
            if (turn is null) return;
            var uncertain = outcome.Reason == InputOutcome.DeliveryUncertain || outcome.Fault is IOException;
            // With the fault, the write itself found the program gone, and kept the key. Without it, a policy refused before any write.
            var kept = outcome is { Reason: InputOutcome.Exited, Fault: not null };
            if (outcome.Written || outcome.Reason == InputOutcome.ProgramStopped || uncertain || kept) turn.Take(uncertain);
            if (outcome.Reason == InputOutcome.ProgramStopped) terminal?.TypedEcho.Spent(name);
            else if (!outcome.Written) terminal?.TypedEcho.NotWritten(name);
            terminal?.TypedEcho.Settled(name);
        }

        /// <summary>Its request ended before anything was written: it is the next one still.</summary>
        public void Abandoned() => terminal?.TypedEcho.NotWritten(name);

        private string? _shows;

        public object? Said(ManagedProcess managed)
        {
            if (turn is null) return null;
            managed.TypedEcho.Answering(_shows = managed.AfterTypedKey(name.Typist));
            return new { run = name.Run, through = name.Seq, shows = _shows, place = managed.TypingPlace(name.Typist) };
        }

        /// <summary>The window has the answer.</summary>
        public Task HeardAsync(ManagedProcess managed) => _shows is null ? Task.CompletedTask : managed.TypedEcho.AnsweredAsync(_shows);

        public void Dispose()
        {
            // However its request ended, no write of it is still to come.
            terminal?.TypedEcho.Settled(name);
            turn?.Dispose();
        }
    }

    private static readonly TypedTurn AnsweredTurn = new(null, default) { Answered = true };

    private static async Task<TypedTurn> BeginTypedAsync(ServerClient client, JsonRpcRequest request, ManagedProcess managed,
        string? typist, CancellationToken ct)
    {
        if (typist is null || request.GetParam("typed") is not { ValueKind: JsonValueKind.Object } typed) return TypedTurn.None;
        if (!Positive(typed, "run", out var run) || !Positive(typed, "seq", out var seq))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'typed' needs a run and a seq of at least 1", ct);
            return AnsweredTurn;
        }
        var name = new TypedName(typist, run, seq, typed.TryGetProperty("again", out var a) && a.ValueKind == JsonValueKind.True);
        var turn = await managed.TypedKeys.BeginAsync(name, ct);
        var kept = false;
        try
        {
            // The record of what was taken may be on its way to the next session server (ForHandover, after the freeze): a key
            // that got past the gate before is not written, and its window sends it again.
            if (managed.TypedRecordMoves)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, SessionServer.UpgradingMessage,
                    new { reason = SessionServer.UpgradingReason }, ct);
                return AnsweredTurn;
            }
            var meant = typed.TryGetProperty("place", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var code = turn.Verdict switch
            {
                TypedVerdict.Gap => InputRefusalCodes.TypedGap,
                TypedVerdict.Closed => InputRefusalCodes.TypedClosed,
                TypedVerdict.Unknown => InputRefusalCodes.TypedUnknown,
                TypedVerdict.Taken when turn.Uncertain => InputRefusalCodes.DeliveryUncertain,
                // Asked once more right before the write (ManagedProcess.WriteInput).
                TypedVerdict.Write when meant is not null && (meant.Length > MaxPlaceLength || !managed.IsStillAt(meant, typist)) =>
                    InputRefusalCodes.TypedElsewhere,
                _ => null,
            };
            if (code is not null)
            {
                await new TypedTurn(turn, name).RefuseAsync(client, request, managed, code, ct);
                return AnsweredTurn;
            }
            if (turn.Verdict == TypedVerdict.Taken)
            {
                var shows = managed.AfterTypedKey(typist);
                managed.TypedEcho.Answering(shows);
                await client.WriteResponseAsync(request.Id, new
                {
                    processId = managed.Id, written = true, duplicate = true,
                    typed = new { run, through = turn.Through, shows, place = managed.TypingPlace(typist) },
                }, ct);
                await managed.TypedEcho.AnsweredAsync(shows);
                return AnsweredTurn;
            }
            var bytes = BytesOf(request.GetStringParam("data"));
            managed.BeforeTypedKey(name, bytes);
            kept = true;
            return new TypedTurn(turn, name, managed) { Meant = meant };
        }
        finally { if (!kept) turn.Dispose(); }
    }

    private static bool Positive(JsonElement of, string field, out long value)
    {
        value = 0;
        return of.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value) && value >= 1;
    }

    /// <summary>The keys, to tell letters from a key that acts. What is not base64 is refused by the write.</summary>
    private static byte[] BytesOf(string? base64)
    {
        try { return Convert.FromBase64String(base64 ?? ""); }
        catch (FormatException) { return []; }
    }

    private async Task HandleTyping(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId) || !_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such process", ProcessNotFoundData(processId ?? ""), cancellationToken);
            return;
        }
        var typist = TypistOf(client, request);
        var shown = typist is null ? null : managed.TypedEcho.ShownTo(typist);
        managed.TypedEcho.Follow();
        var shows = managed.TypingShowsNow(typist);
        managed.TypedEcho.Answering(shows);
        await client.WriteResponseAsync(request.Id, new
        {
            processId, shows, place = managed.TypingPlace(typist), at = managed.TypingPointNow(shows),
            shown = shown is { } s ? new { run = s.Run, through = s.Through } : null,
        }, cancellationToken);
        await managed.TypedEcho.AnsweredAsync(shows);
    }
}
