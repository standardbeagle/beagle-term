namespace BeagleTerm.PtyHost;

/// <summary>
/// How long the host has had neither a terminal nor a session server. It looks once a second, so what comes and goes
/// between two looks must say so itself (<see cref="Used"/>): by looking alone, session servers that each stayed a moment
/// were never seen, and the host exited under the next one as it connected.
/// </summary>
internal sealed class IdleTime(TimeProvider clock, TimeSpan longest)
{
    private readonly Lock _gate = new();
    private long _lastUsed = clock.GetTimestamp();

    /// <summary>A session server came or went. From any thread.</summary>
    public void Used()
    {
        lock (_gate) _lastUsed = clock.GetTimestamp();
    }

    /// <summary>One look: whether the host has been idle for so long that it exits. Never while it is in use.</summary>
    public bool IsOver(bool inUse)
    {
        lock (_gate)
        {
            if (inUse) _lastUsed = clock.GetTimestamp();
            return !inUse && clock.GetElapsedTime(_lastUsed) >= longest;
        }
    }
}
