using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a listed terminal says about WHERE it works, beyond its project's key and name: the branch its checkout is on,
/// and, for a terminal in no project, a short folder label. Clients (the phone's cards, the window's dock) lead with
/// these, so the daemon decides them once: a client never reads a path to make its own.
/// </summary>
internal static class TerminalPlaceFacts
{
    /// <summary>
    /// The place as every client reads it — on a listing row, an activity push, and a shell's <c>sm.complete</c> /
    /// <c>sm.connect</c>: <c>project {key, name, branch}</c> or null, and a folder label when there is no project.
    /// </summary>
    internal static object Wire(TerminalPlace place) => new
    {
        project = place.Project is { } name && place.ProjectKey is { } key ? new { key, name, branch = place.Branch } : null,
        folder = place.Project is null ? place.Folder : null,
    };

    /// <summary>
    /// The branch a repository identity is on: its branch, <c>detached</c> for a detached HEAD, else null (no
    /// repository, or a read that failed).
    /// </summary>
    internal static string? BranchOf(RepoIdentity? identity)
    {
        if (identity is null || identity.State != RepoIdentityStates.Repo) return null;
        if (!string.IsNullOrEmpty(identity.Branch)) return identity.Branch;
        return identity.Detached ? "detached" : null;
    }

    /// <summary>
    /// A folder as a card names it when it is in no project: its last two segments (<c>scratch/notes</c>), so two
    /// folders with the same name still differ; under the home directory, relative to it (<c>~/notes</c>), and the home
    /// directory itself is <c>~</c>. A filesystem root is itself (<c>/</c>, <c>C:\</c>). Null for no folder.
    /// </summary>
    internal static string? FolderLabel(string? cwd, string? home)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var path = cwd.Trim();
        var sep = path.Contains('\\') && !path.Contains('/') ? '\\' : '/';
        var trimmed = path.TrimEnd('/', '\\');
        if (trimmed.Length == 0) return path[..1];
        if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + sep;

        if (!string.IsNullOrWhiteSpace(home))
        {
            var h = home.Trim().TrimEnd('/', '\\');
            var cmp = OperatingSystem.IsWindows() || sep == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (h.Length > 0 && string.Equals(Normal(trimmed), Normal(h), cmp)) return "~";
            if (h.Length > 0 && Normal(trimmed).StartsWith(Normal(h) + "/", cmp))
            {
                var rel = Segments(trimmed[(h.Length + 1)..]);
                return rel.Length switch
                {
                    0 => "~",
                    1 => "~/" + rel[0],
                    _ => rel[^2] + "/" + rel[^1],
                };
            }
        }

        var segs = Segments(trimmed);
        // "C:" is a drive, not a folder name.
        if (segs.Length > 0 && segs[0].Length == 2 && segs[0][1] == ':') segs = segs[1..];
        return segs.Length switch
        {
            0 => trimmed,
            1 => segs[0],
            _ => segs[^2] + "/" + segs[^1],
        };
    }

    private static string Normal(string p) => p.Replace('\\', '/');

    private static string[] Segments(string p) => p.Split('/', '\\').Where(s => s.Length > 0).ToArray();
}

/// <summary>
/// Where a terminal or shell works: its project (key, name) and branch, else a folder label; for a terminal, also the
/// directory itself and which fact said it (<see cref="Where"/>).
/// </summary>
internal sealed record TerminalPlace(string? ProjectKey, string? Project, string? Branch, string? Folder, CwdFacts? Where = null);

/// <summary>
/// A terminal's directory as the wire carries it (<c>cwd</c>, <c>cwdSource</c>, <c>cwdHost</c>, <c>cwdObservedAgoMs</c>,
/// <c>startedIn</c>): what every surface shows as its place, never re-derived by a client.
/// </summary>
internal sealed record CwdFacts(string? Cwd, string Source, string? Host, DateTime ObservedAt, string? StartedIn)
{
    /// <summary>How long ago the fact was observed, by the daemon's clock: a client subtracts it from its own now.</summary>
    internal long AgoMs(DateTime now) => Math.Max(0, (long)(now - ObservedAt).TotalMilliseconds);
}
