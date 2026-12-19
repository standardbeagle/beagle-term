using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// How a host is named in a cross-host message address (<c>host/target</c>) and how such a name finds a
/// bridge (docs/features/process-messaging.md, "Across hosts"). The window is the only component that
/// reaches every host, so it owns both: a daemon never knows what the others call it.
///
/// <para>
/// A remote host is labelled by its <c>ConnectionKey</c> (<c>user@host:22</c>, a distro) — unique and stable
/// across reconnects, and what the page keys terminals by. This computer is labelled by its machine name. A
/// name resolves by, in order: the bridge key, the connection key, then the host name alone (<c>buildhost3</c>)
/// (the connection key's host, never an ssh-config resolution) or <c>local</c> / the machine name — all case-insensitive. Two hosts that answer to the same short name are
/// <c>ambiguous</c>, never "the first": a message to the wrong host is worse than none.
/// </para>
/// </summary>
internal static class MessageHosts
{
    internal enum Match { One, None, Many }

    /// <summary>The label a sender on <paramref name="host"/> (a bridge key, null for this computer) is given.</summary>
    internal static string Label(string? host, string machineName) =>
        IsLocal(host) ? machineName : DaemonDesktopBackend.WindowHostKey(host) ?? host!;

    private static bool IsLocal(string? host) =>
        string.IsNullOrEmpty(host) || host.Equals(TransportConfig.LocalConnectionKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every name <paramref name="host"/> answers to, most specific first.</summary>
    internal static IReadOnlyList<string> Names(string? host, string machineName)
    {
        if (IsLocal(host)) return [TransportConfig.LocalConnectionKey, machineName];
        var names = new List<string> { host! };
        TransportConfig? config = null;
        try { config = TransportConfig.Parse(host); }
        catch (Exception) { /* a key that is not a URI still answers to itself */ }
        if (config?.ConnectionKey is { Length: > 0 } key) names.Add(key);
        if (ShortName(config?.ConnectionKey) is { Length: > 0 } shortName) names.Add(shortName);
        return names;
    }

    /// <summary>
    /// The host part of a connection key (<c>me@buildhost3:22</c> → <c>buildhost3</c>; a distro key is itself), as the
    /// user wrote it. Never <c>HostLabel</c>: that resolves the alias through <c>~/.ssh/config</c>, so the name a
    /// user types would stop matching on a machine whose config maps it to an address.
    /// </summary>
    internal static string? ShortName(string? connectionKey)
    {
        if (string.IsNullOrEmpty(connectionKey)) return null;
        var host = connectionKey;
        var at = host.LastIndexOf('@');
        if (at >= 0) host = host[(at + 1)..];
        if (host.StartsWith('[') && host.IndexOf(']') is var close and > 0) return host[1..close];
        var colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon) host = host[..colon];
        return host;
    }

    /// <summary>The one host among <paramref name="hosts"/> that <paramref name="reference"/> names.</summary>
    internal static (Match Match, string? Host) Resolve(IEnumerable<string?> hosts, string reference, string machineName)
    {
        var all = hosts.Select(h => IsLocal(h) ? null : h).Distinct().ToList();
        // Exact first: a bridge key or connection key is unique, whatever short names collide.
        foreach (var exactOnly in new[] { true, false })
        {
            var hits = all.Where(h =>
            {
                var names = Names(h, machineName);
                // Exact: a remote's bridge key and connection key, this computer's "local". A machine name is a
                // short name like any host's, so one shared with a remote host is ambiguous, never this computer.
                var candidates = exactOnly ? names.Take(IsLocal(h) ? 1 : 2) : names;
                return candidates.Any(n => string.Equals(n, reference, StringComparison.OrdinalIgnoreCase));
            }).ToList();
            if (hits.Count == 1) return (Match.One, hits[0]);
            if (hits.Count > 1) return (Match.Many, null);
        }
        return (Match.None, null);
    }
}
