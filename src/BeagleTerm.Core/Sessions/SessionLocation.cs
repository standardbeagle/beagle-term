namespace BeagleTerm.Sessions;

/// <summary>
/// What a session reports about where it is and how its host writes paths. Every field comes
/// from the session itself (<c>sm.get-env</c>); nothing here may be inferred from the GUI
/// process, which is routinely a different OS than the session it is attached to.
/// </summary>
public sealed record SessionLocation
{
    /// <summary>Working directory as the session reports it, possibly aliased.</summary>
    public string? Cwd { get; init; }
    /// <summary>The session's home directory — the only correct expansion for <c>~</c>.</summary>
    public string? Home { get; init; }
    /// <summary><c>Environment.OSVersion.Platform</c> on the session's host.</summary>
    public string? Platform { get; init; }
    /// <summary>The session's login shell.</summary>
    public string? Shell { get; init; }

    /// <summary>Path rules for this session's host.</summary>
    public PathDialect Dialect => PathDialect.For(Platform, Shell, Home);

    /// <summary>
    /// The working directory as an absolute path in the session's own dialect, or null when it
    /// cannot be resolved — an alias with no reported home, or something that is not absolute
    /// on that host. Null means "ask again"; it must never be replaced with a local guess.
    /// </summary>
    public string? AbsoluteCwd
    {
        get
        {
            var dialect = Dialect;
            var expanded = dialect.Expand(Cwd);
            return dialect.IsAbsolute(expanded) ? expanded : null;
        }
    }
}
