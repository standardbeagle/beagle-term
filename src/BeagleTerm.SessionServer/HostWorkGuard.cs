using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's own half of "never this computer's disk for another host's path". A session on another host whose
/// runspace this daemon holds (PowerShell remoting) has its files, repositories and agents THERE, and everything this
/// daemon could open is here. The window refuses such a request before it is sent; this refuses the one that arrives
/// anyway, from a backend that restarted and no longer knows which host the id is on. Only a request that names its
/// session can be judged: git, code and http requests name none, and the window answers those for a session it knows.
/// </summary>
internal static class HostWorkGuard
{
    /// <summary>
    /// Names the session a request was made through, where <c>sessionManagerId</c> would also change how the request is
    /// read (<c>file.*</c> resolves a relative path in that session's folder).
    /// </summary>
    internal const string ThroughParam = "throughSessionManagerId";

    /// <summary>Capabilities that open files, folders, repositories, databases or sockets, or start programs, on this machine.</summary>
    private static readonly string[] Prefixes =
        ["file.", "filetree.", "paste.", "git.", "code.", "db.", "http.", "serve.", "procinfo."];

    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal)
        {
            "process.run", "process.resolvePath", "acp.create", "acp.agents", "project.identify", "project.pin",
            // They write to and delete from this account's own module folder.
            "sm.modules.install", "sm.modules.upload", "sm.modules.remove",
        };

    internal static bool IsHostWork(string method)
        => Methods.Contains(method) || Prefixes.Any(p => method.StartsWith(p, StringComparison.Ordinal));

    /// <summary>Why <paramref name="request"/> must not be served here, or null when it may.</summary>
    /// <param name="refusalOf">The refusal of a session manager this daemon holds, by id; null for one that may.</param>
    internal static string? RefusalFor(JsonRpcRequest request, Func<string, string?> refusalOf)
    {
        if (!IsHostWork(request.Method)) return null;
        foreach (var name in (ReadOnlySpan<string>)["sessionManagerId", ThroughParam])
            if (request.GetStringParam(name) is { Length: > 0 } id && refusalOf(id) is { } refusal)
                return refusal;
        return null;
    }
}
