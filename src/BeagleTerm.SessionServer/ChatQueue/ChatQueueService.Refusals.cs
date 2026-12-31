using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A message Claude refused because it is signed out or its limit is reached (<see cref="ChatRefusal"/>; models:
/// tests/Statewalk/models/chat-signed-out.kdl and chat-limit-wait.kdl). The message is at the front of the queue again, and the queue waits:
/// for a sign-in on the chat's host, which sends it, or for the end of the limit. At that end it is sent only when the user chose that; else
/// the queue says that the limit is over and waits for Continue. A queue the user had stopped before sends that one message and stays stopped.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>Sent this long after the end Claude named: the clocks of two computers differ.</summary>
    internal static readonly TimeSpan LimitMargin = TimeSpan.FromSeconds(30);
    /// <summary>The time is looked at again this often: a computer that slept wakes up late, and its timers with it.</summary>
    internal static readonly TimeSpan LimitLook = TimeSpan.FromMinutes(1);

    /// <summary>The turn <paramref name="completedOrdinal"/> ended in a refusal.</summary>
    public Task OnRefusedAsync(string chatId, long completedOrdinal, ChatRefusal refusal)
        => WithChat(chatId, create: true, async st =>
        {
            if (completedOrdinal <= st.LastCompletedOrdinal) return;
            st.LastCompletedOrdinal = completedOrdinal;
            ClearInterrupt(st);
            // Whatever a queue already waits for the user for is his to end, and is not ended by a sign-in.
            var before = st.Refused is { } earlier ? earlier.Before : st.Stopped;
            if (before == ChatQueuePauses.LimitOver) before = null;
            lock (st.Items)
            {
                // Behind one that was refused before it: the user's order is kept.
                var at = st.Items.TakeWhile(i => i.Refused).Count();
                st.Items.Insert(at, new ChatQueueItem
                {
                    Id = Guid.NewGuid().ToString("N"), Text = refusal.Text, CreatedAt = _time.GetUtcNow(), Judged = true, Refused = true,
                });
            }
            st.Paused = null;
            PauseIfAny(st, refusal.Reason);
            if (st.Stopped == refusal.Reason) st.Refused = new(refusal.Until, Before: before);
            ArmLimitLook(st);
            await PersistAsync(st);
            Publish(st);
        });

    /// <summary>Claude answered in the chat, whatever its queue waits for: it is signed in, and no limit holds it.</summary>
    public Task OnAnsweredAsync(string chatId)
        => WithChat(chatId, create: false, async st =>
        {
            if (st.Refused is not { } waits) return;
            if (st.Stopped == ChatQueuePauses.LimitReached && !waits.GoesOn) EndLimit(st);
            else await GoOnAsync(st);
            Publish(st);
        });

    /// <summary>A sign-in ended well: the chats <paramref name="runsThere"/> names, of those that wait for one, go on.</summary>
    public async Task OnSignedInAsync(Func<string, bool> runsThere)
    {
        foreach (var chatId in _chats.Where(kv => kv.Value.Stopped == ChatQueuePauses.SignedOut).Select(kv => kv.Key).ToList())
        {
            if (!runsThere(chatId)) continue;
            await WithChat(chatId, create: false, async st =>
            {
                if (st.Stopped != ChatQueuePauses.SignedOut) return;
                await GoOnAsync(st);
                Publish(st);
            });
        }
    }

    /// <summary>The user's choice that the queue goes on by itself when the limit ends, or their taking it back.</summary>
    private async Task ChooseLimitWaitAsync(ChatState st, string? text)
    {
        if (text is not ("on" or "off")) throw new ChatQueueRefusedException("Unknown choice for the limit.");
        if (st.Stopped != ChatQueuePauses.LimitReached || st.Refused is not { } waits)
        {
            if (text == "off") return; // over meanwhile
            throw new ChatQueueRefusedException("This chat does not wait for a limit any more.");
        }
        if (text == "on" && waits.Until is null) throw new ChatQueueRefusedException("Claude did not say when the limit ends, so BeagleTerm can't wait for it.");
        st.Refused = waits with { GoesOn = text == "on" };
        await PersistAsync(st);
    }

    /// <summary>What the queue waited for is there: the refused message goes, and the queue as it did before.</summary>
    private async Task GoOnAsync(ChatState st)
    {
        var before = st.Refused?.Before;
        // A chat whose agent has ended says that, and goes on when it is back.
        var shown = st.Paused == st.Stopped;
        st.Stopped = before;
        if (shown) st.Paused = before ?? (_agent.IsReady(st.ChatId) ? null : ChatQueuePauses.Restored);
        if (before is null) await TryDrainAsync(st);
        else if (_agent.IsReady(st.ChatId) && !_agent.IsTurnRunning(st.ChatId) && FirstRefused(st) is { } item)
            await TryDispatchAsync(st, item, explicitByUser: true);
    }

    private static ChatQueueItem? FirstRefused(ChatState st)
    {
        lock (st.Items) return st.Items.FirstOrDefault(i => i is { State: ChatQueueStates.Queued, Refused: true });
    }

    /// <summary>The limit is over and the user chose nothing: the queue says so and waits for them.</summary>
    private static void EndLimit(ChatState st)
    {
        var shown = st.Paused == st.Stopped;
        st.Stopped = ChatQueuePauses.LimitOver;
        if (shown) st.Paused = st.Stopped;
    }

    private void ArmLimitLook(ChatState st)
    {
        if (st.Refused is not { Until: { } until } || st.LimitTimer is not null || Volatile.Read(ref _disposed) == 1) return;
        var left = until + LimitMargin - _time.GetUtcNow();
        st.LimitTimer = _time.CreateTimer(CallbackGuard.ForTimer("the end of a limit", m => _log?.Invoke(m), () => Fire(() => LookAtLimitAsync(st))), null,
            left > LimitLook ? LimitLook : left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private async Task LookAtLimitAsync(ChatState st)
    {
        await st.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            st.LimitTimer?.Dispose();
            st.LimitTimer = null;
            if (st.Forgotten || st.Refused is not { Until: { } until } waits) return;
            if (_time.GetUtcNow() < until + LimitMargin)
            {
                ArmLimitLook(st);
                return;
            }
            if (waits.GoesOn) await GoOnAsync(st);
            else EndLimit(st);
            await RecordStopAsync(st);
            Publish(st);
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>What a queue read back waits for: nothing but its reason in a file that did not say more.</summary>
    private ChatRefusalWait? RefusedOnDisk(ChatState st, string fileId) =>
        st.Stopped is ChatQueuePauses.SignedOut or ChatQueuePauses.LimitReached ? _store!.RefusalOf(fileId) ?? new() : null;

    /// <summary>What the window shows of the wait; null when there is none.</summary>
    private static Dictionary<string, object?>? RefusalWire(ChatState st) => st.Refused is not { } waits ? null : new()
    {
        ["why"] = st.Stopped == ChatQueuePauses.SignedOut ? "signed-out" : "limit",
        ["until"] = waits.Until?.ToUnixTimeMilliseconds(),
        ["goesOn"] = waits.GoesOn,
    };
}
