using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>Where the folder of an item stands with the watch (statewalk model <c>backlog-folder-read</c>).</summary>
internal enum FolderPhase
{
    /// <summary>Its agent works: the folder is read at a rate.</summary>
    AtWork,
    /// <summary>Its turn is over, and may not be: read once at once, then at the same rate.</summary>
    Settling,
    /// <summary>It rests, and what was read of its folder before says nothing of it now: read at the next look.</summary>
    Stale,
    /// <summary>It rests, and its folder was read since: only what the repository's references say can be new.</summary>
    Read,
}

/// <summary>What was said of an item and what its agent did, as far as a reading of its folder depends on it. Another one makes the reading stale.</summary>
/// <param name="RestsSince">Since when its agent rests, in which way, and whether within a turn; null: it does not, or has ended.</param>
/// <param name="There">Its folder is there.</param>
internal readonly record struct FolderStanding(string State, string? ProcessId, string? Landing, string? Said, bool WentOn,
    (DateTime Since, BacklogSlotKind Kind, bool MidTurn)? RestsSince, bool There);

/// <summary>What a look finds before it reads an item's folder.</summary>
/// <param name="Settled">Its turn is over for good, or its agent is gone: nobody is known to write there.</param>
/// <param name="ActiveAt">When another terminal in the folder last did something; null: there is none.</param>
/// <param name="Moved">Its commit, its branch or its index is another one than when it was read.</param>
internal readonly record struct FolderSigns(bool AtWork, bool Settled, FolderStanding Standing, DateTime? ActiveAt, bool Moved);

/// <summary>The last reading of one item's folder.</summary>
/// <param name="At">When it was begun; null: what was read before does not count.</param>
/// <param name="Refs">What the references said of its work then (<see cref="BacklogMain.RefsOfAsync"/>); null: that is not known.</param>
/// <param name="Files">What the item was last told is in the folder. Others read it too (<see cref="WorktreeFiles"/>), and the item does not know of that yet.</param>
/// <param name="UntoldAt">When git last could not say what is there. It is the largest folders where it can't, so they are not asked about at every look.</param>
/// <param name="OpenElsewhere">All the work is on main, and files are open in another folder of its agent's: as known, until this is read again or a reference moves.</param>
internal sealed record FolderReading(FolderPhase Phase, FolderStanding Standing, DateTime? At, string? Refs = null, FolderFiles? Files = null, DateTime? UntoldAt = null, bool OpenElsewhere = false)
{
    /// <summary>How long a reading of a folder where nobody is known to work will do: a person can change files there by hand.</summary>
    internal static readonly TimeSpan GoodFor = TimeSpan.FromMinutes(10);

    /// <summary>The reading as it counts now. The only place where one changes its phase, but for <see cref="Taken"/>.</summary>
    /// <param name="every">A folder somebody works in is not read more often than this.</param>
    public static FolderReading Next(FolderReading? was, FolderSigns now, DateTime time, TimeSpan every)
    {
        var isNew = was is null || was.Standing != now.Standing && !now.AtWork;
        var (at, untold) = isNew ? (null, null) : (was!.At, was.UntoldAt);
        if (now.AtWork || !now.Settled) return new(now.AtWork ? FolderPhase.AtWork : FolderPhase.Settling, now.Standing, at, UntoldAt: untold);
        var holds = was is { Phase: FolderPhase.Read } && at is { } read && !now.Moved && IsWithin(read, GoodFor, time)
            && !(now.ActiveAt >= read && !IsWithin(read, every, time));
        return holds ? was! : new(FolderPhase.Stale, now.Standing, at, UntoldAt: untold);
    }

    /// <summary>Whether this look reads the folder.</summary>
    public bool IsDue(DateTime time, TimeSpan every) => Phase switch
    {
        _ when UntoldAt is { } untold && IsWithin(untold, every, time) => false,
        FolderPhase.Stale => true,
        FolderPhase.Read => false,
        _ => At is not { } at || !IsWithin(at, every, time),
    };

    /// <summary>The folder was read, and git said what is there.</summary>
    public FolderReading Taken(DateTime began, string? refs, FolderFiles? files) => this with { Phase = Phase == FolderPhase.Stale ? FolderPhase.Read : Phase, At = began, Refs = refs, Files = files, UntoldAt = null, OpenElsewhere = false };

    /// <summary>A clock set back since counts as over.</summary>
    private static bool IsWithin(DateTime since, TimeSpan time, DateTime now) => now - since is var past && past >= TimeSpan.Zero && past < time;
}
