namespace BeagleTerm.SessionServer;

/// <summary>
/// The terminals a server that is gone left running and this one does not hold yet (<see cref="SessionServer.LeftRunning"/>).
/// Those of this computer and those on other ones apart: each remote connection has a holder of its own, and one that does not
/// answer makes nothing unsure about a terminal here.
/// </summary>
/// <param name="StillRunning">All that can be named, on whichever computer.</param>
/// <param name="Unnamed">There may be more on this computer.</param>
/// <param name="Remote">Those of <paramref name="StillRunning"/> that are on another computer.</param>
/// <param name="UnnamedRemote">There may be more on another computer.</param>
internal readonly record struct LeftTerminals(IReadOnlyList<string> StillRunning, bool Unnamed, IReadOnlyList<string> Remote, bool UnnamedRemote)
{
    internal static readonly LeftTerminals None = new([], false, [], false);

    internal bool Any => Unnamed || UnnamedRemote || StillRunning.Count > 0;
}
