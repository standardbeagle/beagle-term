namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What a capacity provider says about starting one more item now.</summary>
/// <param name="State"><c>free</c>, <c>full</c>, or <c>unknown</c> (the provider cannot tell: the core's own cap decides).</param>
/// <param name="Text">A sentence for the window ("2 of 2 agent slots busy on buildhost3").</param>
internal sealed record BacklogRoom(string State, string? Text)
{
    public const string Free = "free";
    public const string Full = "full";
    public const string Unknown = "unknown";

    public static readonly BacklogRoom Unlimited = new(Unknown, null);
}

/// <summary>A booking a provider made for one start; bound to the terminal once it runs, released if the start fails.</summary>
internal interface IBacklogGrant
{
    void Bind(string processId);
    void Release(string why);
}

/// <summary>
/// The admission seam (DESIGN.md §4): who says whether the machine has room for one more agent session. The core owns
/// the mechanism — the loop, the order, the pause, the running cap, re-queueing a failed start — and a provider owns
/// the decision about resources. A provider registers itself from its own code (the core never names one); with none,
/// the core's running cap (<see cref="BacklogService.MaxRunning"/>) is the only gate.
/// </summary>
internal interface IBacklogCapacity
{
    /// <summary>Shown beside the capacity text ("tman", …).</summary>
    string Name { get; }

    /// <summary>Room for <paramref name="item"/> now. Cheap and non-blocking: it is read on every tick.</summary>
    BacklogRoom Check(BacklogItem item);

    /// <summary>
    /// Books room for <paramref name="item"/> before its terminal starts. Null when the provider books nothing (the
    /// start goes ahead). Throwing, or a cancelled token, fails this start; the item goes back to the queue.
    /// </summary>
    Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct);
}
