using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.setAttention {processId, clear}</c> or <c>{processId, ignored}</c>: the user cleared the ask they were shown
/// (its id, from the <c>attention</c> of a row or a push), or ignores this terminal's asks until they turn them back on.
/// What an ask is, and what a late clear does, is <see cref="WaitAttention"/>'s. The terminal is not touched: nothing is
/// answered, typed or ended, and a question card its agent posted stays open.
///
/// <para>Only a window may say it: an agent that could would hide its own question, or another's, from the user.</para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>What a terminal's wait raises (<see cref="WaitAttention.Of"/>), once wired.</summary>
    internal Func<string, WaitAttention.View?>? AttentionOf { get; set; }
    /// <summary>Clears one ask by its id (<see cref="WaitAttention.Clear"/>), once wired.</summary>
    internal Func<string, long, bool>? ClearAsk { get; set; }
    /// <summary>Ignores a terminal's asks, or stops (<see cref="WaitAttention.Ignore"/>), once wired.</summary>
    internal Action<string, bool>? IgnoreWaits { get; set; }

    /// <summary>The user put something away or took it back: done when it is written down, so a crash after the answer does not undo it.</summary>
    internal Func<Task>? AttentionChanged { get; set; }

    /// <summary>How long the answer waits for that. A terminal host that hangs must not keep the user's press open.</summary>
    internal static readonly TimeSpan WriteDownWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// What to SHOW for a terminal whose wait the user put away: an idle one, as every window draws it
    /// (<c>ask-attention.ts</c>). For counts and labels only. What acts on a wait (the backlog's slot rule, auto-continue,
    /// the shutdown planner) reads the true verdict: the program is still waiting.
    /// </summary>
    internal (string? State, ActivityWhy.Why? Why) Shown(string processId, string? state, ActivityWhy.Why? why)
    {
        if (AttentionOf?.Invoke(processId) is not { } a || !(a.Ignored || a.Cleared)) return (state, why);
        if (why?.Level == ActivityWhy.NeedsYou)
            why = why with { Level = ActivityWhy.Idle, Headline = a.Ignored ? "Waiting on you (ignored)" : "Waiting on you (cleared)", QuietAfterMs = null };
        return (state == ActivityClassifier.NeedsInput ? ActivityClassifier.Idle : state, why);
    }

    /// <summary>How many keys that can answer a question this terminal's program has read; 0 for one not here.</summary>
    internal long AnswersReadBy(string processId) => _processIndex.TryGetValue(processId, out var managed) ? managed.AnswersRead : 0;

    private void RegisterWaitAttentionMethods() => Register("process.setAttention", RpcWork.Plumbing, HandleSetAttention);

    private async Task HandleSetAttention(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        client.TryDeclareWindow(request);
        if (!client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only the user's window can do that",
                new { reason = "window-only" }, cancellationToken);
            return;
        }
        var processId = request.GetStringParam("processId");
        long? clear = request.GetParam("clear") is { ValueKind: JsonValueKind.Number } c && c.TryGetInt64(out var ask) ? ask : null;
        bool? ignored = request.GetParam("ignored") is { ValueKind: JsonValueKind.True or JsonValueKind.False } i ? i.GetBoolean() : null;
        if (string.IsNullOrEmpty(processId) || clear is null == ignored is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "processId and either clear or ignored are required",
                new { reason = "bad-request" }, cancellationToken);
            return;
        }
        if (!_processIndex.ContainsKey(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That terminal is not running any more",
                new { reason = "not-found" }, cancellationToken);
            return;
        }
        var cleared = clear is { } id && (ClearAsk?.Invoke(processId, id) ?? false);
        if (ignored is { } on) IgnoreWaits?.Invoke(processId, on);
        if ((cleared || ignored is not null) && AttentionChanged?.Invoke() is { } written)
            await Task.WhenAny(written, Task.Delay(WriteDownWait, cancellationToken));
        // `attention` is what holds now: a clear that named an ask already over leaves the next one showing, and says so.
        await client.ReplyAsync(request, new { processId, cleared, attention = AttentionOf?.Invoke(processId)?.Wire() }, cancellationToken);
    }
}
