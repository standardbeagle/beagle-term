using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web;

/// <summary>
/// "Type anyway", remembered: the terminals a signed-in device SESSION has said it may type into while another window
/// (the computer's own, usually) holds them. The phone asks once per terminal per session instead of before every
/// key and line (docs/design/web-client/DESIGN.md, "Terminal view").
///
/// <para>
/// Why here and not on the phone: the grant has to outlive a page reload and die with the device's rights, and the
/// web host is where those rights live. A grant is keyed by the session (the cookie, <see cref="DeviceSession.SessionId"/>),
/// the terminal's route and its process id, and ends with the first of: the session's own expiry, signing out
/// (<see cref="ForgetSession"/>), the device's revocation or any change of its scopes (<see cref="ForgetDevice"/>). A
/// second phone, or the same phone after signing in again, is asked again.
/// </para>
/// <para>
/// What a grant does is narrow: the hub marks that device's later typing into that terminal
/// (<c>ScreenHandler.TypeWhileHeldField</c>), and a send refused only because another window holds the terminal is
/// repeated naming that holder — exactly the "Type anyway" resend. The holder keeps the terminal and shows every key;
/// every other device rule (scopes, a secret prompt, the desktop's unsent line, agent-only) is judged again by the
/// session server on each send. Bounded: <see cref="MaxPerSession"/> per session, <see cref="MaxTotal"/> in all,
/// oldest first.
/// </para>
/// </summary>
internal sealed class HeldTerminalGrants(TimeProvider time)
{
    public const int MaxPerSession = 64;
    public const int MaxTotal = 1024;

    private readonly record struct Key(string SessionId, string Route, string ProcessId);
    private readonly record struct Grant(string DeviceId, DateTimeOffset ExpiresAt, DateTimeOffset GrantedAt);

    private readonly object _lock = new();
    private readonly Dictionary<Key, Grant> _grants = new();

    /// <summary>Records that <paramref name="session"/> said "Type anyway" for this terminal. False when it cannot be kept.</summary>
    public bool Allow(DeviceSession session, string? route, string processId)
    {
        if (string.IsNullOrEmpty(session.SessionId) || string.IsNullOrEmpty(processId)) return false;
        var now = time.GetUtcNow();
        if (session.ExpiresAt <= now) return false;
        var key = new Key(session.SessionId, route ?? "", processId);
        lock (_lock)
        {
            Prune(now);
            if (!_grants.ContainsKey(key))
            {
                var mine = _grants.Where(g => g.Key.SessionId == session.SessionId).OrderBy(g => g.Value.GrantedAt).ToList();
                for (var i = 0; i <= mine.Count - MaxPerSession; i++) _grants.Remove(mine[i].Key);
                if (_grants.Count >= MaxTotal)
                    _grants.Remove(_grants.OrderBy(g => g.Value.GrantedAt).First().Key);
            }
            _grants[key] = new Grant(session.DeviceId, session.ExpiresAt, now);
        }
        return true;
    }

    /// <summary>Whether <paramref name="session"/> has said "Type anyway" for this terminal, and that still stands.</summary>
    public bool IsAllowed(DeviceSession session, string? route, string processId)
    {
        if (string.IsNullOrEmpty(session.SessionId) || string.IsNullOrEmpty(processId)) return false;
        var key = new Key(session.SessionId, route ?? "", processId);
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_grants.TryGetValue(key, out var g)) return false;
            // The session's own end, or a grant made for another device's session id (never, but never trusted).
            if (g.ExpiresAt <= now || session.ExpiresAt <= now || g.DeviceId != session.DeviceId)
            {
                _grants.Remove(key);
                return false;
            }
            return true;
        }
    }

    /// <summary>Every grant of a device: revoked, or its scopes changed. Returns how many went.</summary>
    public int ForgetDevice(string deviceId) => RemoveWhere(g => g.Value.DeviceId == deviceId);

    /// <summary>Every grant of one session: signed out.</summary>
    public int ForgetSession(string sessionId) => RemoveWhere(g => g.Key.SessionId == sessionId);

    /// <summary>A terminal that ended: nothing can type into it again.</summary>
    public int ForgetProcess(string processId) => RemoveWhere(g => g.Key.ProcessId == processId);

    public int Count { get { lock (_lock) return _grants.Count; } }

    private int RemoveWhere(Func<KeyValuePair<Key, Grant>, bool> match)
    {
        lock (_lock)
        {
            var gone = _grants.Where(match).Select(g => g.Key).ToList();
            foreach (var k in gone) _grants.Remove(k);
            return gone.Count;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (k, g) in _grants.ToList())
            if (g.ExpiresAt <= now) _grants.Remove(k);
    }
}
