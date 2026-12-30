using System.Text.Json;

namespace BeagleTerm.Pty;

/// <summary>
/// Information about a session on a remote workspace server.
/// </summary>
public sealed record RemoteSessionInfo
{
    public required string Id { get; init; }
    public string Type { get; init; } = "pty";
    public string Name { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string Cwd { get; init; } = string.Empty;
    public int Pid { get; init; } = -1;
    public bool Running { get; init; }
    public bool Attached { get; init; }
    public int? ExitCode { get; init; }

    internal static RemoteSessionInfo FromJson(JsonElement element)
    {
        var type = element.TryGetProperty("type", out var t) ? t.GetString() ?? "pty" : "pty";
        // Absent is not false. A PowerShell session manager is listed only while it is live, and
        // daemons before the field was added sent no `running` for a `ps` entry at all — a remote
        // host keeps such a build until it is redeployed. Reading the gap as "not running" made
        // every surviving PowerShell session come back from an SSH reconnect reported as exited.
        var running = element.TryGetProperty("running", out var r)
            ? r.ValueKind == JsonValueKind.True
            : type == "ps";
        return new RemoteSessionInfo
        {
            Id = element.TryGetProperty("sessionId", out var sid) ? sid.GetString() ?? "" :
                 element.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
            Type = type,
            Name = element.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Command = element.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "",
            Cwd = element.TryGetProperty("cwd", out var cwd) ? cwd.GetString() ?? "" : "",
            Pid = element.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : -1,
            Running = running,
            Attached = element.TryGetProperty("attached", out var a) && a.ValueKind == JsonValueKind.True,
            ExitCode = element.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : null
        };
    }
}
