namespace BeagleTerm.SessionServer.Cleanup;

internal enum CleanupVerdict
{
    /// <summary>A pass takes it.</summary>
    Due,
    /// <summary>Not old enough yet.</summary>
    Early,
    /// <summary>Somebody uses it, or a person said that it stays.</summary>
    Stays,
    /// <summary>It stays because something about it can't be told, which is a fault of ours and not a question to the user.</summary>
    Unproven,
}

/// <summary>What a pass makes of one thing, as the RPC, <c>bctl</c> and the Fleet panel show it.</summary>
/// <param name="Bytes">What it would free; 0 where that was not worth finding out.</param>
/// <param name="ByAge">It goes by its age alone, since nothing says whose it is. Whoever made it should have said so, or removed it.</param>
internal sealed record CleanupItem(CleanupKind Kind, string Path, CleanupVerdict Verdict, string Why, long Bytes = 0, bool ByAge = false);

/// <param name="Unread">How many things were not looked at for want of time: the next look goes on with them.</param>
internal sealed record CleanupLook(DateTimeOffset At, string? Problem, IReadOnlyList<CleanupItem> Items, int Unread);

/// <summary>What is true of the host at one moment, for every item judged by it.</summary>
/// <param name="Threads">The threads in use; null when that is not known, and <paramref name="ThreadsUnknown"/> says why.</param>
internal sealed record CleanupSurroundings(DateTimeOffset Now, CleanupSettings Settings, OpenFiles Open, IReadOnlyList<ClaudeProcess> Claudes,
    ThreadsInUse? Threads, string? ThreadsUnknown)
{
    /// <exception cref="IOException">The process table can't be read.</exception>
    public static CleanupSurroundings Of(ICleanupHost host, OpenThreads threads, CleanupSettings settings, DateTimeOffset now)
    {
        settings = settings.OnRealPaths();
        // What runs is looked at last: a thread that was opened while the records were read is seen by its process.
        try
        {
            var use = threads.Read(host.Claudes());
            return new(now, settings, host.Open(), OpenThreads.Named(host.Claudes(), threads.Sessions()), use, null);
        }
        catch (ThreadsUnknownException ex) { return new(now, settings, host.Open(), host.Claudes(), null, ex.Message); }
    }
}
