namespace BeagleTerm.PowerShell;

/// <summary>
/// Describes a service to inject into a PowerShellHost runspace along with its PS function script.
/// </summary>
public record ServiceRegistration(
    string VariableName,
    object Service,
    string ScriptFile,
    string Category);
