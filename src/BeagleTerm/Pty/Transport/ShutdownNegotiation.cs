using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The window's half of replacing a running session server: ask the daemon to warn what runs under it, then wait for
/// ITS go-ahead. The daemon owns the decision (<c>server.announceShutdown</c>: a reason, a deadline, when-idle); this
/// only passes the facts and reads the verdict — the user's Replace now / Replace when all idle / Cancel arrive at the
/// daemon as further announces and a cancel (<c>shutdown:announce</c>, <c>shutdown:cancel</c>), never here.
///
/// <para>
/// <b>When there is nothing to wait on, it says go.</b> A daemon that does not know the method (an older build — which
/// is the case this exists for, once there is one that does), a bridge that broke, a status that stops answering: the
/// replacement the user asked for goes ahead as it always did. Only a cancelled plan stops it.
/// </para>
/// </summary>
internal static class ShutdownNegotiation
{
    /// <summary>How long past the daemon's own deadline the wait goes on, for a daemon that proceeds a moment late.</summary>
    internal static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    /// <summary>True: go ahead and replace. False: the user cancelled the shutdown, so the old server stays.</summary>
    public static Task<bool> WaitForGoAheadAsync(ISessionBridge bridge, string reason, TimeSpan? pollEvery,
        Action<string>? log, CancellationToken ct, TimeProvider? time = null)
        => WaitForGoAheadAsync((method, args, token) => bridge.SendRequestAsync(method, args, token), reason, pollEvery, log, ct, time);

    /// <summary>The same, over any way of asking the daemon a question (the seam the tests use).</summary>
    internal static async Task<bool> WaitForGoAheadAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        string reason, TimeSpan? pollEvery, Action<string>? log, CancellationToken ct, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        JsonRpcResponse announce;
        try
        {
            announce = await send("server.announceShutdown",
                new { action = "replace", reason }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"shutdown announce failed ({ex.GetType().Name}); replacing without a warning");
            return true;
        }
        if (announce.IsError || announce.Result is not { } result)
        {
            log?.Invoke("the session server does not take a shutdown announcement (an older build); replacing without a warning");
            return true;
        }
        if (!IsPending(result, out var remaining)) return true;

        var giveUp = time.GetUtcNow() + remaining + Slack;
        var every = pollEvery ?? PollEvery;
        while (time.GetUtcNow() < giveUp)
        {
            await Task.Delay(every, time, ct).ConfigureAwait(false);
            JsonRpcResponse status;
            try { status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return true; }
            if (status.IsError || status.Result is not { } s) return true;
            // No plan any more: it was cancelled (or never took). Anything else that is not pending is the go-ahead.
            // (The wire omits nulls, so "no plan" is a missing property as often as a null one.)
            var hasPlan = s.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object;
            if (!hasPlan && !(s.TryGetProperty("proceeding", out var p) && p.ValueKind == JsonValueKind.True))
            {
                log?.Invoke("the shutdown was cancelled; the session server stays");
                return false;
            }
            if (!IsPending(s, out _)) return true;
        }
        return true;
    }

    private static bool IsPending(JsonElement result, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (!(result.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.True)) return false;
        if (result.TryGetProperty("remainingMs", out var ms) && ms.TryGetInt64(out var value))
            remaining = TimeSpan.FromMilliseconds(Math.Max(0, value));
        else if (result.TryGetProperty("plan", out var plan) && plan.TryGetProperty("remainingMs", out var pms) && pms.TryGetInt64(out var pv))
            remaining = TimeSpan.FromMilliseconds(Math.Max(0, pv));
        return true;
    }
}
