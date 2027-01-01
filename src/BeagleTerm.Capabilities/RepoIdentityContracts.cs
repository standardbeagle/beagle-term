using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>The three answers a repository read can give (<see cref="RepoIdentity.State"/>).</summary>
public static class RepoIdentityStates
{
    public const string Repo = "repo";
    public const string None = "none";
    public const string Error = "error";
}

/// <summary>
/// What repository a directory is in NOW, on the host that owns the directory. Resolved by the
/// session daemon from file reads alone (<c>.git</c> → <c>gitdir:</c> → <c>commondir</c>,
/// <c>HEAD</c>, <c>config</c>) and normalised there, once: the paths are canonical for their host
/// and <see cref="OriginUrl"/> is the scheme-less, credential-free form
/// (<c>github.com/Acme/Repo</c>), so two clones of one repository compare equal however they
/// were cloned.
///
/// <para>
/// Delivered as <c>repo</c> beside <c>cwd</c> on <c>sm.complete</c> and on the <c>sm.connect</c> /
/// <c>sm.attach</c> replies, with <c>repoSeq</c> (the session's command sequence) so a client can
/// drop a delivery older than the one it holds. Mutable by nature: the branch and the origin
/// change under it, so a reader must never cache it forever.
/// </para>
/// </summary>
/// <param name="State"><c>repo</c>, <c>none</c> or <c>error</c> (<see cref="RepoIdentityStates"/>).</param>
/// <param name="Root">The working tree's root: the directory holding <c>.git</c>, every link on the way followed. Null unless <c>repo</c>.</param>
/// <param name="MainRoot">
/// The main working tree's root: the same as <paramref name="Root"/> for an ordinary checkout, the
/// repository the worktree was added from for a linked worktree (the common git directory itself
/// for a bare repository). Null unless <c>repo</c>.
/// </param>
/// <param name="Branch">The checked-out branch (<c>main</c>, <c>feature/x</c>); null when HEAD is detached.</param>
/// <param name="IsLinkedWorktree">The working tree was added with <c>git worktree add</c>.</param>
/// <param name="OriginUrl">The normalised <c>remote "origin"</c> url; null when there is no origin.</param>
/// <param name="Detached">HEAD names a commit rather than a branch.</param>
public sealed record RepoIdentity(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("root")] string? Root = null,
    [property: JsonPropertyName("mainRoot")] string? MainRoot = null,
    [property: JsonPropertyName("branch")] string? Branch = null,
    [property: JsonPropertyName("isLinkedWorktree")] bool IsLinkedWorktree = false,
    [property: JsonPropertyName("originUrl")] string? OriginUrl = null,
    [property: JsonPropertyName("detached")] bool Detached = false)
{
    /// <summary>
    /// The repository's project key, the one rule for what a project IS: <c>origin:&lt;originUrl lowercased&gt;</c> for a
    /// repository with an origin (one project on every host), else <c>repo:&lt;mainRoot&gt;</c> (this host's). Null unless
    /// <c>repo</c>. The daemon's <c>ProjectRegistry</c>, its <c>project.summary</c> and the window's Projects lens all
    /// take it from here — the lens used to rebuild it from these fields itself, a second copy that would drift.
    /// (A folder in no repository is a project only where the registry keeps it; that key is the registry's.)
    /// </summary>
    [JsonPropertyName("projectKey")]
    public string? ProjectKey => State != RepoIdentityStates.Repo ? null
        : !string.IsNullOrEmpty(OriginUrl) ? "origin:" + OriginUrl.ToLowerInvariant()
        : (MainRoot ?? Root) is { Length: > 0 } main ? "repo:" + main
        : null;

    public static RepoIdentity NoRepo { get; } = new(RepoIdentityStates.None);
    public static RepoIdentity Failed { get; } = new(RepoIdentityStates.Error);
}
