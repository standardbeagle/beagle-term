namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// The wait of a program for the rows the user ticks in its table (<c>tbl -PassThru</c>, docs/features/tbl.md): part of the
/// table's record, so every window that shows the table knows whether it still takes ticks, and a live upgrade carries it.
/// The daemon alone decides whether it stands. It ends once, the first way to get there:
/// <list type="bullet">
/// <item><see cref="Returned"/>: the user pressed "Use ticked rows"; <see cref="Rows"/> are the row ids, in the table's order.</item>
/// <item><see cref="Cancelled"/>: the program gave up (Ctrl+C), or nobody has waited for <see cref="SurfaceStore.PickGrace"/>.</item>
/// <item>closed: the table or its desktop was closed, the table was published again, or its terminal ended. The table is no
/// longer one that waits, so only the store's memory of ended waits says it (<see cref="SurfaceStore.PickEnd"/>).</item>
/// </list>
/// It is no question to the user (<see cref="SurfaceReview"/>): the table stands beside the prompt that waits, nothing goes
/// to the Inbox, and the ticks are never written to disk.
/// </summary>
internal sealed record SurfacePick(string Id, string State, IReadOnlyList<string>? Rows = null)
{
    internal const string Waiting = "waiting";
    internal const string Returned = "returned";
    internal const string Cancelled = "cancelled";

    internal bool Stands => State == Waiting;
}
