using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Terminal;

[JsonSerializable(typeof(ControlInfo))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
internal partial class ControlInfoJsonContext : JsonSerializerContext;

/// <summary>
/// Manages the discovery info file for the control socket.
/// CLI tools read this file to find the socket path and auth key.
/// File is written to ~/.local/state/beagle-term/control.json with 0600 permissions.
/// </summary>
public static class ControlSocketInfo
{

    /// <summary>
    /// Write the control socket info file so CLI tools can discover it.
    /// </summary>
    public static void Write(string socketPath, string authKey, int pid)
    {
        var infoPath = GetInfoPath();
        var dir = Path.GetDirectoryName(infoPath)!;

        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var info = new ControlInfo
        {
            SocketPath = socketPath,
            AuthKey = authKey,
            Pid = pid,
            StartedAt = DateTime.UtcNow.ToString("O")
        };

        var json = JsonSerializer.Serialize(info, ControlInfoJsonContext.Default.ControlInfo);
        File.WriteAllText(infoPath, json);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(infoPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>
    /// Delete the control socket info file on shutdown.
    /// </summary>
    public static void Delete()
    {
        try
        {
            var infoPath = GetInfoPath();
            if (File.Exists(infoPath))
                File.Delete(infoPath);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    /// <summary>
    /// Read the control socket info file (used by CLI tools and tests).
    /// Returns null if the file doesn't exist or can't be parsed.
    /// </summary>
    public static ControlInfo? Read()
    {
        try
        {
            var infoPath = GetInfoPath();
            if (!File.Exists(infoPath))
                return null;

            var json = File.ReadAllText(infoPath);
            return JsonSerializer.Deserialize(json, ControlInfoJsonContext.Default.ControlInfo);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Get the path to the control socket info file.
    /// </summary>
    public static string GetInfoPath()
    {
        var stateDir = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(stateDir))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            stateDir = Path.Combine(home, ".local", "state");
        }
        return Path.Combine(stateDir, "beagle-term", "control.json");
    }
}

/// <summary>
/// Serialized control socket discovery info.
/// </summary>
public sealed class ControlInfo
{
    [JsonPropertyName("socketPath")]
    public required string SocketPath { get; set; }

    [JsonPropertyName("authKey")]
    public required string AuthKey { get; set; }

    [JsonPropertyName("pid")]
    public required int Pid { get; set; }

    [JsonPropertyName("startedAt")]
    public required string StartedAt { get; set; }
}
