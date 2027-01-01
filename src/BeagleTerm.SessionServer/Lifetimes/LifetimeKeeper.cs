using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Lifetimes;

/// <summary>
/// What the records of whose things are say to whoever clears up (docs/features/lifetimes.md): whether something still there needs a thing,
/// and which records are of things that are gone. Without a record a thing is handled as it always was.
/// </summary>
internal sealed class LifetimeKeeper(LifetimeStore store, TimeProvider? time = null)
{
    /// <summary>
    /// A record comes before its thing. One younger than this whose thing is not there may be of a thing that is being made, and counts as
    /// there: longer than any creation takes, the checkout of a large repository too.
    /// </summary>
    internal static readonly TimeSpan Making = TimeSpan.FromMinutes(10);
    /// <summary>When a record goes that says nothing: of a folder whose disk has been away this long, or from a version this one does not understand.</summary>
    internal static readonly TimeSpan GivenUp = TimeSpan.FromDays(30);
    internal static readonly TimeSpan SweepEvery = TimeSpan.FromHours(6);

    internal const string Unread = "what still needs it could not be read";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public LifetimeStore Store => store;

    /// <summary>The temporary directory: nothing outside it is deleted for its record.</summary>
    public string Temporary { get; init; } = Path.GetTempPath();

    /// <summary>Whether a terminal on record runs; null when this server can't tell, as of one that is being started.</summary>
    public Func<LifetimeRecord, bool?> TerminalRuns { get; init; } = static _ => null;

    /// <summary>Told of each terminal that was on record and is gone, before its record goes.</summary>
    public Action<string>? TerminalFound { get; init; }

    /// <summary>Why a thing may not be ended now, in words that follow "kept: "; null when no record stands against it.</summary>
    public string? WhyKept(Thing thing)
    {
        try
        {
            var own = store.Get(thing);
            return WhyKept(thing, own, store.List());
        }
        catch (IOException) { return Unread; }
    }

    /// <summary>As <see cref="WhyKept(Thing)"/>, for one who asks about many things: from records that were read once.</summary>
    internal string? WhyKept(Thing thing, LifetimeRecord? own, IReadOnlyList<LifetimeRecord> all)
    {
        if (own?.End is { Kind: EndKind.AtTime, At: { } at } && at > _time.GetUtcNow()) return "it was made for a time that is not over";
        return NeededBy(thing, own, all) is [var holder, ..] ? $"{holder} still needs it" : null;
    }

    /// <summary>Whether the terminal a thing was made for has ended; null when that can't be told, or its owner is no terminal.</summary>
    public bool? OwnerIsOver(LifetimeRecord record) =>
        record.Owner is { Kind: OwnerKind.Terminal, Id: { } id } && TerminalRuns(record with { Thing = Thing.Terminal(id) }) is { } runs ? !runs : null;

    /// <summary>What is still there and can't do without the thing, or without what goes with it.</summary>
    /// <exception cref="IOException">The disk did not answer.</exception>
    public IReadOnlyList<Thing> NeededBy(Thing thing, LifetimeRecord? own) => NeededBy(thing, own, store.List());

    private IReadOnlyList<Thing> NeededBy(Thing thing, LifetimeRecord? own, IReadOnlyList<LifetimeRecord> all)
    {
        Thing[] going = [thing, .. own?.With ?? []];
        return [.. all.Where(r => !going.Contains(r.Thing) && r.Needs.Any(going.Contains) && MayBeThere(r)).Select(r => r.Thing)];
    }

    /// <summary>
    /// Reads the records once, and answers from them why the processes a terminal left may not be ended, or null: something still needs the
    /// terminal, or one of them is a host that is needed or was made to go on without its owner.
    /// </summary>
    public Func<string?, IReadOnlyCollection<int>, string?> WhyKeptNow()
    {
        IReadOnlyList<LifetimeRecord> all;
        try { all = store.List(); }
        catch (IOException) { return static (_, _) => Unread; }
        var hosts = all.Where(r => r.Process is { Runs: true }).ToLookup(r => r.Process!.Pid);
        return (terminal, processes) =>
        {
            foreach (var host in processes.SelectMany(pid => hosts[pid]))
            {
                if (host.End.Kind == EndKind.Outlives) return $"{host.Thing} is in it, which outlives its owner";
                if (WhyKept(host.Thing, host, all) is { } needed) return needed;
            }
            return terminal is null ? null : Thing.Terminal(terminal) is var thing ? WhyKept(thing, all.FirstOrDefault(r => r.Thing == thing), all) : null;
        };
    }

    /// <summary>What can't be told counts as there, and so does what a server that runs may be making now.</summary>
    private bool MayBeThere(LifetimeRecord record) =>
        IsThere(record) is not false || (record.Thing.Kind != ThingKind.Terminal && IsBeingMade(record));

    /// <summary>It may be on its way: whoever asks for a thing that is not there leaves the record alone.</summary>
    public bool IsBeingMade(LifetimeRecord record) => record.By.Runs && _time.GetUtcNow() - record.Made < Making;

    /// <summary>Whether the thing is there; null when that can't be told. A branch is asked of git (<see cref="SweepAsync"/>).</summary>
    private bool? IsThere(LifetimeRecord record) => record.Thing.Kind switch
    {
        ThingKind.Worktree or ThingKind.Folder => FolderIsThere(record.Thing.Name),
        ThingKind.Terminal => TerminalRuns(record),
        // One that never got as far as its process number goes with the server that was starting it.
        ThingKind.Host => (record.Process ?? record.By).Runs,
        _ => null,
    };

    /// <summary>A folder whose parent is gone too may be on a disk that is not mounted.</summary>
    private static bool? FolderIsThere(string path) =>
        Directory.Exists(path) ? true : Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent) ? false : null;

    /// <summary>
    /// Removes the records of what is gone, and the temporary folders whose server is. Ends nothing else. For a server that knows its
    /// terminals: one that is taking them over would find none of them running.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var (gone, folders) = (store.RemoveDamaged(Making, GivenUp), 0);
        foreach (var record in store.Readable())
        {
            ct.ThrowIfCancellationRequested();
            if (_time.GetUtcNow() - record.Made < Making) continue;
            if (record.Thing.Kind == ThingKind.Folder && !record.By.Runs && TempFolder.IsOne(record.Thing.Name, Temporary) && Directory.Exists(record.Thing.Name))
            {
                if (!TempFolder.Delete(record.Thing.Name)) continue;
                folders++;
            }
            else
            {
                var there = record.Thing.Kind == ThingKind.Branch ? await BranchIsThereAsync(record.Thing, ct).ConfigureAwait(false) : IsThere(record);
                if (there is true || (there is null && !IsGivenUp(record))) continue;
            }
            if (record.Thing.Kind == ThingKind.Terminal) TerminalFound?.Invoke(record.Thing.Name);
            store.Forget(record.Thing);
            gone++;
        }
        if (gone > 0) ServerLog.Log($"lifetimes: {gone} records of things that are gone were removed, {folders} temporary folders of a server that ended with them");
    }

    private bool IsGivenUp(LifetimeRecord record) => record.Thing.Kind is ThingKind.Worktree or ThingKind.Folder or ThingKind.Branch
        && _time.GetUtcNow() - record.Made >= GivenUp && !Directory.Exists(record.Thing.In ?? record.Thing.Name);

    private static async Task<bool?> BranchIsThereAsync(Thing branch, CancellationToken ct)
    {
        if (FolderIsThere(branch.In!) is var repository and not true) return repository;
        var (tip, told) = await RepositoryGit.CommitAsync(branch.In!, "refs/heads/" + branch.Name, ct).ConfigureAwait(false);
        return told ? tip is not null : null;
    }

    /// <summary>Sweeps once the server is <paramref name="settled"/>, and every <see cref="SweepEvery"/> after it, until the token ends it.</summary>
    public async Task RunAsync(Func<bool> settled, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var swept = false;
            try
            {
                if (settled())
                {
                    await SweepAsync(ct).ConfigureAwait(false);
                    swept = true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"lifetimes: the records could not be gone through ({ex.GetType().Name})"); }
            try { await Task.Delay(swept ? SweepEvery : TimeSpan.FromMinutes(1), _time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }
}
