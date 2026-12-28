using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// <c>BeagleTerm.SessionServer --ps-host --pipe &lt;name&gt; --session-id &lt;id&gt; [--orphan-seconds &lt;n&gt;]
/// [--advertise-protocol &lt;n&gt;] [--advertise-features &lt;a,b&gt;]</c>: one runspace host
/// (docs/design/live-upgrade.md §11). The last two exist for the compatibility tests, as on the PTY host:
/// they make this build say what an older or newer host would.
///
/// <para>What the daemon hands over beside the arguments rides in the environment and is removed from it
/// before the runspace exists (a runspace's <c>$env:</c>, and every native command it starts, would
/// otherwise carry it): <see cref="DefaultRcEnvVar"/>, the GUI-resolved default <c>.psbashrc</c>, and
/// <see cref="ShellEnvVar"/>, the daemon's user-shell snapshot (§11.5).</para>
/// </summary>
internal static class RunspaceHostMain
{
    internal const string DefaultRcEnvVar = "BEAGLE_PSHOST_DEFAULT_RC";
    internal const string ShellEnvVar = "BEAGLE_PSHOST_SHELL_ENV";

    /// <summary>How long a host waits for a daemon before it ends its session (a crashed daemon's hosts).</summary>
    internal static readonly TimeSpan DefaultOrphanTimeout = TimeSpan.FromMinutes(10);

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }

        var pipe = Arg("--pipe");
        var sessionId = Arg("--session-id");
        if (string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(sessionId) || sessionId.Length < 8)
        {
            Console.Error.WriteLine("usage: --ps-host --pipe <name> --session-id <id> [--orphan-seconds <n>]");
            return 2;
        }

        var defaultRc = Take(DefaultRcEnvVar) is { Length: > 0 } rc ? Encoding.UTF8.GetString(Convert.FromBase64String(rc)) : null;
        UserShellEnvironment.Inherit(ReadShellSnapshot(Take(ShellEnvVar)));

        var orphan = int.TryParse(Arg("--orphan-seconds"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : DefaultOrphanTimeout;
        int? protocol = int.TryParse(Arg("--advertise-protocol"), out var p) ? p : null;
        var features = Arg("--advertise-features") is { } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

        using var inUse = MarkInUse();
        ServerLog.Log($"ps-host {sessionId[..8]}: pid {Environment.ProcessId} serving {pipe} from {AppContext.BaseDirectory}", "ps-host");
        var server = new RunspaceHostServer(pipe, sessionId, defaultRc, orphan, protocol, features);
        try
        {
            var code = await server.RunAsync().ConfigureAwait(false);
            ServerLog.Log($"ps-host {sessionId[..8]}: exiting ({code})", "ps-host");
            return code;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"ps-host {sessionId[..8]}: stopped: {ex.GetType().Name}: {ex.Message}", "ps-host");
            return 1;
        }
    }

    private static string? Take(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, null);
        return value;
    }

    private sealed record ShellSnapshotWire(Dictionary<string, string> Variables, string Shell, Dictionary<string, string>? Aliases);

    /// <summary>The daemon's snapshot, as <see cref="RunspaceHostLauncher"/> wrote it (base64 JSON), or null.</summary>
    internal static UserShellEnvironment.Snapshot? ReadShellSnapshot(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) return null;
        try
        {
            var wire = JsonSerializer.Deserialize<ShellSnapshotWire>(Convert.FromBase64String(encoded), JsonSerializerOptions.Web);
            return wire is null ? null : new UserShellEnvironment.Snapshot(wire.Variables, wire.Shell, TimeSpan.Zero, wire.Aliases);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    internal static string? WriteShellSnapshot(UserShellEnvironment.Snapshot? snapshot) =>
        snapshot is null
            ? null
            : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                new ShellSnapshotWire(new(snapshot.Variables), snapshot.Shell,
                    snapshot.Aliases is null ? null : new(snapshot.Aliases)), JsonSerializerOptions.Web));

    /// <summary>
    /// <c>&lt;copy&gt;/.inuse-&lt;pid&gt;</c>: the daemon prunes an old copy of the session server only when no
    /// running host names it (<see cref="RunspaceHostLauncher.PruneCopies"/>). Removed on the way out.
    /// </summary>
    internal static IDisposable? MarkInUse()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, $"{RunspaceHostLauncher.InUsePrefix}{Environment.ProcessId}");
            File.WriteAllText(path, sessionStart());
            return new Marker(path);
        }
        catch
        {
            return null;
        }

        static string sessionStart() => DateTime.UtcNow.ToString("O");
    }

    private sealed class Marker(string path) : IDisposable
    {
        public void Dispose()
        {
            try { File.Delete(path); } catch { }
        }
    }
}
