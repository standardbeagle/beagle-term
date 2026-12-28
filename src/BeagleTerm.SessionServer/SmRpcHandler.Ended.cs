using System.Text.Json;
using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

internal sealed partial class SmRpcHandler
{
    /// <summary>How processes ended, from the event log (<see cref="Events.EventLog.EndsOfAsync"/>); null answers no <c>ended</c>.</summary>
    internal Func<IReadOnlySet<string>, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? EndsOf { get; set; }

    /// <summary>
    /// <c>ended</c> on a list or a reconcile: of the recorded processes a client asks about (<c>resumeFor</c>), those that were
    /// seen to end by themselves, by this server or one before it, with the exit code when it is known. A window that was away,
    /// or that never attached the terminal, still has an entry for it, and after a live upgrade "not listed" alone reads as a
    /// loss. Not one that a stop or a restart of the computer cut off (<paramref name="continuable"/>), or that went with the PTY
    /// host. Absent when there is none.
    /// </summary>
    private async Task<object?> EndedAsync(JsonElement? asked, SessionManagerInstance? sm, Dictionary<string, object>? continuable, CancellationToken ct)
    {
        if (EndsOf is null || Shutdown.ShutdownLedger.Asked(asked) is not { Count: > 0 } ids) return null;
        var gone = ids.ToHashSet(StringComparer.Ordinal);
        gone.ExceptWith(sm?.GetAllProcesses().Where(p => p.Model.State != ProcessModelState.Exited).Select(p => p.Model.Id) ?? []);
        gone.RemoveWhere(id => continuable?.ContainsKey(id) == true || PtyHost.LostWithHost.Contains(id));
        if (gone.Count == 0) return null;
        var ends = await EndsOf(gone, ct);
        return ends.Count == 0 ? null : ends.ToDictionary(e => e.Key, e => new { exitCode = e.Value }, StringComparer.Ordinal);
    }
}
