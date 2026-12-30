namespace BeagleTerm.Pty.Transport;

/// <summary>
/// How <see cref="SshPtyTransport"/> starts its shell.
/// </summary>
public sealed record TransportStartOptions
{
    public required string Command { get; init; }
    public string[] Args { get; init; } = [];
    public string? Cwd { get; init; }
    public int Cols { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public Dictionary<string, string> Environment { get; init; } = new();
}
