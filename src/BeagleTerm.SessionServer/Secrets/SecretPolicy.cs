using BeagleTerm.Pty.Transport;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The one decision of where a secret may go (SPEC §5.1, §6.1). Nothing else decides — not the GUI,
/// not a remote daemon, not the frontend. It is keyed on a session's connection key, the transport
/// identity the GUI's <c>TransportConfig.ConnectionKey</c> owns (<c>"local"</c> for this computer),
/// and never re-derives a host from a URI.
/// </summary>
/// <remarks>
/// A scope is one of:
/// <list type="bullet">
/// <item><c>local</c> — this computer's own daemon.</item>
/// <item><c>host:&lt;connectionKey&gt;</c> — exactly one host, e.g. <c>host:beagle@buildhost3:22</c>.</item>
/// <item><c>hosts:*</c> — every remote host the user connects to (not <c>local</c>; say both to mean both).</item>
/// </list>
/// Connection keys are compared case-insensitively: a host name is, and the key's other parts
/// (user, distro) come from the GUI already normalised.
/// </remarks>
internal static class SecretPolicy
{
    public const string Local = "local";
    public const string AllHosts = "hosts:*";
    public const string HostPrefix = "host:";

    /// <summary>The connection key the GUI uses for this computer's own daemon.</summary>
    public const string LocalConnectionKey = "local";

    private const string MoshKeyPrefix = MoshTransportConfig.Scheme + ":";

    /// <summary>
    /// Whether <paramref name="connectionKey"/> has the shape of a key a host is lent secrets under: <c>local</c>, a WSL
    /// distro's name, <c>user@host:port</c>, or that behind <c>mosh:</c>. Any other prefix (<c>ssh-login:</c>,
    /// <c>psremote:</c>) names a credential's own scope, which no session server connects as: such a secret is read through
    /// <see cref="SecretVault.CredentialValue"/> alone.
    /// </summary>
    public static bool IsHostKey(string connectionKey)
    {
        var key = connectionKey.StartsWith(MoshKeyPrefix, StringComparison.OrdinalIgnoreCase)
            ? connectionKey[MoshKeyPrefix.Length..]
            : connectionKey;
        // Neither a user name nor a distro's name has a colon; a host behind the @ may (a port, an IPv6 address).
        var at = key.LastIndexOf('@');
        return key.Length > 0 && !(at < 0 ? key : key[..at]).Contains(':');
    }

    public static bool IsValidScope(string? scope) =>
        scope is Local or AllHosts
        || (scope is not null && scope.StartsWith(HostPrefix, StringComparison.Ordinal)
            && scope.Length > HostPrefix.Length && scope.Length <= 512 && !scope.Contains('\0'));

    /// <summary>Whether a secret with <paramref name="scopes"/> may be delivered to <paramref name="connectionKey"/>.</summary>
    public static bool Allows(IEnumerable<string> scopes, string? connectionKey)
    {
        if (string.IsNullOrEmpty(connectionKey)) return false;
        var isLocal = string.Equals(connectionKey, LocalConnectionKey, StringComparison.OrdinalIgnoreCase);
        foreach (var scope in scopes)
        {
            if (scope == Local) { if (isLocal) return true; continue; }
            if (scope == AllHosts) { if (!isLocal) return true; continue; }
            if (scope.StartsWith(HostPrefix, StringComparison.Ordinal)
                && string.Equals(scope[HostPrefix.Length..], connectionKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the user named <paramref name="connectionKey"/> itself — <c>local</c>, or its own
    /// <c>host:</c> scope — rather than reaching it only through <c>hosts:*</c>. A secret that reaches
    /// a host only by the wildcard is lent there after the user is asked (SPEC §6.2); one the user
    /// named a host for is already their decision.
    /// </summary>
    public static bool AllowsExplicitly(IEnumerable<string> scopes, string? connectionKey) =>
        Allows(scopes.Where(s => s != AllHosts), connectionKey);

    /// <summary>
    /// Whether some host could be given a secret with <paramref name="a"/> AND one with <paramref name="b"/>
    /// — where two secrets setting the same variable would collide (<see cref="SecretVariables"/>).
    /// <c>hosts:*</c> meets every remote host, so it overlaps <c>hosts:*</c> and any <c>host:</c> scope.
    /// </summary>
    public static bool Overlaps(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b)
    {
        if (a.Contains(Local) && b.Contains(Local)) return true;
        var aAll = a.Contains(AllHosts);
        var bAll = b.Contains(AllHosts);
        if (aAll && bAll) return true;
        static IEnumerable<string> Hosts(IEnumerable<string> scopes) =>
            scopes.Where(s => s.StartsWith(HostPrefix, StringComparison.Ordinal)).Select(s => s[HostPrefix.Length..]);
        var aHosts = Hosts(a).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bHosts = Hosts(b).ToList();
        if (aAll && bHosts.Count > 0) return true;
        if (bAll && aHosts.Count > 0) return true;
        return bHosts.Any(aHosts.Contains);
    }

    /// <summary>The scope that names exactly one host.</summary>
    public static string ForHost(string connectionKey) =>
        string.Equals(connectionKey, LocalConnectionKey, StringComparison.OrdinalIgnoreCase)
            ? Local
            : HostPrefix + connectionKey;
}
