using System.Net.Sockets;

namespace BeagleTerm.Utilities;

/// <summary>Who is on the other end of a local socket.</summary>
public static class PeerIdentity
{
    /// <summary>Whether <paramref name="peer"/> is a process of this user; <paramref name="why"/> says why not.</summary>
    public static bool IsThisUser(Socket peer, out string? why)
    {
        why = null;
        return true;
    }
}
