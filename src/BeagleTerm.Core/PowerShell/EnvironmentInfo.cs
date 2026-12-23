namespace BeagleTerm.PowerShell;

/// <summary>
/// Shared session environment DTO returned by <c>ISessionContext.GetEnvironmentInfoAsync()</c>.
/// Lives in BeagleTerm.Core so the session abstractions don't depend on BeagleTerm.App
/// just for this contract.
/// </summary>
public record EnvironmentInfo
{
    public required string User { get; init; }
    public required string Hostname { get; init; }
    public required string Cwd { get; init; }
    public required string Home { get; init; }
    public string? GitBranch { get; init; }
    public string? GitRepo { get; init; }
    /// <summary>The session's command sequence the folder and branch were read at; null from an older daemon.</summary>
    public long? RepoSeq { get; init; }
    public string? PythonVersion { get; init; }
    public required string Platform { get; init; }
    public required string PowerShellVersion { get; init; }
    /// <summary>
    /// True when the daemon did not answer and this is the GUI's own guess: the branch is not in it, which does not
    /// mean the folder has none.
    /// </summary>
    public bool Fallback { get; init; }
}
