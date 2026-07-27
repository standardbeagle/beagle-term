using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Pty;

/// <summary>
/// Configuration options for creating a new PTY session
/// </summary>
public record PtyOptions
{
    /// <summary>
    /// The command/shell to execute (e.g., "/bin/bash", "pwsh", "cmd.exe")
    /// </summary>
    public required string Command { get; init; }

    /// <summary>
    /// Arguments to pass to the command
    /// </summary>
    public string[] Args { get; init; } = [];

    /// <summary>
    /// Working directory for the PTY session
    /// </summary>
    public string? Cwd { get; init; }

    /// <summary>
    /// Number of columns (width) for the terminal
    /// </summary>
    public int Cols { get; init; } = 80;

    /// <summary>
    /// Number of rows (height) for the terminal
    /// </summary>
    public int Rows { get; init; } = 24;

    /// <summary>
    /// Optional display name for the session (e.g., "dev-server", "vim-config").
    /// If not provided, auto-generated from the command.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Environment variables to set for the PTY process
    /// </summary>
    public Dictionary<string, string>? Environment { get; init; }

    /// <summary>
    /// Remote transport configuration. Null means local Porta.Pty transport.
    /// </summary>
    public TransportConfig? Transport { get; init; }
}
