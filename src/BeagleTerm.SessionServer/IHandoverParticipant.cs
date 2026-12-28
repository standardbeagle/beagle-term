namespace BeagleTerm.SessionServer;

/// <summary>
/// A request handler with a part in a live upgrade: it writes a file the next daemon reads, or holds something for a
/// terminal that the next daemon must know of. A handler takes part by implementing this; <see cref="SessionServer"/> asks
/// each of its handlers that does, and names none. <see cref="UnsavedChoices"/>, which is no handler, takes part for the files of several.
/// </summary>
internal interface IHandoverParticipant
{
    /// <summary>
    /// Writes its file down and leaves it alone from here on: the next daemon reads it now. Null when that is done, else what
    /// could not be saved, which ends the upgrade; this daemon then carries on.
    /// </summary>
    string? HoldWrites();

    /// <summary>
    /// What it could not save so far, in words for the user, or null: an upgrade is not started over it. With a
    /// <paramref name="tryFor"/>, tried once more first; the terminals still run then.
    /// </summary>
    string? NotSaved(TimeSpan tryFor) => null;

    /// <summary>The upgrade failed and this daemon carries on, writing again. Called whether or not its writes were held.</summary>
    void ResumeWrites();

    /// <summary>
    /// Another daemon that is not this one's successor serves this one's path, for good: a file both read is that one's. This daemon
    /// stays for its terminals. Whoever calls may have terminals waiting, so nothing slow belongs here.
    /// </summary>
    void OnPathTaken() { }

    /// <summary>On the next daemon: these terminals are its own now.</summary>
    void OnProcessesAdopted(IEnumerable<string> processIds);

    /// <summary>On the daemon that ends: these terminals are about to leave it, which is not their exit.</summary>
    void OnProcessesHandedOver(IEnumerable<string> processIds);
}
