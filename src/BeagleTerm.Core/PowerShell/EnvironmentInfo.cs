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
    public string? PythonVersion { get; init; }
    public required string Platform { get; init; }
    public required string PowerShellVersion { get; init; }
}
