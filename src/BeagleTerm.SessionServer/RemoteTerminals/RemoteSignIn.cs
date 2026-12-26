using System.Management.Automation;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// What a connection signs in with. A password given while the present one works is kept aside until the present one is refused:
/// a mistyped one must not take the place of one that works. Each is tried once: more could lock the account.
/// </summary>
internal sealed class RemoteSignIn(PSCredential? first)
{
    private readonly object _lock = new();
    private PSCredential? _current = first;
    private PSCredential? _next;
    private bool _refused;

    public PSCredential? Current { get { lock (_lock) return _current; } }

    /// <summary>What the user gave last. False when it is what is used already.</summary>
    public bool Give(PSCredential? credential)
    {
        lock (_lock)
        {
            // One kept aside stays: a second tab may still have the present one, after the password was changed there.
            if (Same(credential, _current)) return false;
            if (_refused) (_current, _next, _refused) = (credential, null, false);
            else _next = credential;
            return true;
        }
    }

    /// <summary>The other computer refused <paramref name="tried"/>. True when there is another one to try.</summary>
    public bool Refused(PSCredential? tried)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(tried, _current)) return true; // replaced meanwhile
            if (_next is null)
            {
                _refused = true;
                return false;
            }
            (_current, _next) = (_next, null);
            return true;
        }
    }

    private static bool Same(PSCredential? a, PSCredential? b) =>
        a?.UserName == b?.UserName && a?.GetNetworkCredential().Password == b?.GetNetworkCredential().Password;
}
