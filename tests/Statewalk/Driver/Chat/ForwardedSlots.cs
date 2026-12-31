using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.Statewalk;

/// <summary>The backlog's own count of slots, for a driver that holds a start at one of its questions: that one it overrides.</summary>
abstract class ForwardedSlots(BacklogService backlog) : IThreadSlots
{
    private readonly IThreadSlots _slots = backlog;

    public virtual string? TryTake(string key) => _slots.TryTake(key);
    public virtual Task<IBacklogGrant?> BookAsync(CancellationToken ct) => _slots.BookAsync(ct);

    public string? NothingStarts => _slots.NothingStarts;
    public void Hold(string processId) => _slots.Hold(processId);
    public void HandOver(string key, string processId) => _slots.HandOver(key, processId);
    public void Free(string key) => _slots.Free(key);
    public void KeepLive(Func<string, bool> lives) => _slots.KeepLive(lives);
    public BacklogSlot? RestOf(string processId) => _slots.RestOf(processId);
    public void KeepRest(string processId, BacklogSlot? slot) => _slots.KeepRest(processId, slot);
    public bool KeepsRest(string processId) => _slots.KeepsRest(processId);
    public Task ServingAsync(CancellationToken ct) => _slots.ServingAsync(ct);
}
