namespace BeagleTerm.SessionServer;

/// <summary>
/// Holds what the user sent to a terminal this daemon has yet to take over (after a crash or an upgrade), instead of refusing it
/// as <c>starting</c>. The request waits, unanswered, and is tried again until the terminal is here or is known to have ended.
///
/// <para>
/// Nothing is kept outside the request: a try that came too early did nothing, each try judges everything anew, and the first
/// one that is not too early is the last. So what is held is given once, and is gone with the connection that asked.
/// </para>
///
/// <para>
/// The user may send it again while the first is still held: a phone that lost its link cannot say whether it went in, and the
/// daemon does not see that link. So a place holds one thing: the same again takes over from the one that is held, which is then
/// refused, and something else is refused at once.
/// </para>
/// </summary>
internal sealed class TakeOverHold
{
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(200);

    /// <summary>After this the user is told <c>starting</c>: a terminal's host may not answer for hours. As long as bctl asks again.</summary>
    internal TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>This daemon is handing over or stopping, which waits for the requests under way: none is held for it.</summary>
    internal Func<bool> Leaving { get; set; } = () => false;

    private readonly Dictionary<string, (string What, object Ticket)> _held = new(StringComparer.Ordinal);

    /// <param name="client">Who asked. Once its connection has ended, nothing more is tried.</param>
    /// <param name="at">Where it goes and what it is, or null when giving it twice is refused by itself.</param>
    /// <param name="attempt">One try; it is told whether the request was held before it. With <paramref name="at"/> it only looks: the caller gives it afterwards.</param>
    /// <param name="tooEarly">The try did nothing, because the terminal may still be taken over.</param>
    internal async Task<T> TryAsync<T>(ServerClient client, (string Place, string What)? at, Func<bool, Task<T>> attempt, Func<T, bool> tooEarly, CancellationToken ct)
    {
        var began = Time.GetTimestamp();
        var ticket = new object();
        // The same is held already: from here on this is the one that counts.
        if (at is { } again) TakeOver(again, ticket);
        try
        {
            var result = await attempt(false).ConfigureAwait(false);
            if (!tooEarly(result) || !Take(at, ticket)) return result;
            while (!Leaving() && client.IsLiveHolder && Time.GetElapsedTime(began) < Limit)
            {
                await Task.Delay(Every, Time, ct).ConfigureAwait(false);
                if (!client.IsLiveHolder || !IsMine(at, ticket)) return result;
                var next = await attempt(true).ConfigureAwait(false);
                // Only the one that still has the place gives it: sent again while this one looked, that one does.
                if (!tooEarly(next)) return Release(at, ticket) ? next : result;
                result = next;
            }
            return result;
        }
        finally
        {
            Release(at, ticket);
        }
    }

    private void TakeOver((string Place, string What) at, object ticket)
    {
        lock (_held)
            if (_held.TryGetValue(at.Place, out var held) && held.What == at.What) _held[at.Place] = (at.What, ticket);
    }

    /// <summary>Whether this may wait at its place: nothing else does.</summary>
    private bool Take((string Place, string What)? at, object ticket)
    {
        if (at is not { } a) return true;
        lock (_held)
        {
            if (_held.TryGetValue(a.Place, out var held) && held.Ticket != ticket && held.What != a.What) return false;
            _held[a.Place] = (a.What, ticket);
            return true;
        }
    }

    private bool IsMine((string Place, string What)? at, object ticket)
    {
        if (at is not { } a) return true;
        lock (_held) return _held.TryGetValue(a.Place, out var held) && held.Ticket == ticket;
    }

    /// <returns>Whether it was this one's until now.</returns>
    private bool Release((string Place, string What)? at, object ticket)
    {
        if (at is not { } a) return true;
        lock (_held) return _held.TryGetValue(a.Place, out var held) && held.Ticket == ticket && _held.Remove(a.Place);
    }
}
