namespace BeagleTerm.SessionServer;

/// <summary>
/// How a terminal ended: its last screen as one repaint, and the <c>process.exited</c> that was sent. The process leaves
/// the index with its exit, so a window that was away in that moment (its connection dropped, a reload) was told only
/// "not found" and kept whatever it had last drawn, the program's last lines missing without a word. Attaching to such a
/// process answers from here (<c>process.attach</c>): the reply, this repaint, the exit. A process someone closed or
/// killed, or whose session was stopped, leaves none.
/// </summary>
/// <param name="HolderId">The client that was told of the end itself; another one is refused while that one is there.</param>
internal sealed record EndedScreen(string? HolderId, byte[] Frame, string Exited, int Cols, int Rows);

/// <summary>The <see cref="EndedScreen"/>s of the last few minutes. In memory only, bounded in number, bytes and time.</summary>
internal sealed class EndedScreens(TimeProvider? time = null)
{
    internal const int MaxProcesses = 64;
    internal const long MaxBytes = 8 * 1024 * 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (EndedScreen Screen, long Since)> _held = new(StringComparer.Ordinal);
    private long _bytes;

    public void Hold(string processId, EndedScreen screen)
    {
        if (screen.Frame.Length > MaxBytes) return;
        lock (_held)
        {
            ExpireLocked();
            RemoveLocked(processId);
            while (_held.Count >= MaxProcesses || _bytes + screen.Frame.Length > MaxBytes)
                RemoveLocked(_held.MinBy(h => h.Value.Since).Key);
            _held[processId] = (screen, _time.GetTimestamp());
            _bytes += screen.Frame.Length;
        }
    }

    public EndedScreen? Find(string processId)
    {
        lock (_held)
        {
            ExpireLocked();
            return _held.TryGetValue(processId, out var held) ? held.Screen : null;
        }
    }

    public void Expire() { lock (_held) ExpireLocked(); }

    private void ExpireLocked()
    {
        foreach (var (processId, held) in _held.ToArray())
            if (_time.GetElapsedTime(held.Since) > Lifetime) RemoveLocked(processId);
    }

    private void RemoveLocked(string processId)
    {
        if (_held.Remove(processId, out var held)) _bytes -= held.Screen.Frame.Length;
    }
}
