using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// <c>--upgrade-daemon [--local] [--to &lt;cmd...&gt;]</c>: asks the running daemon of this instance to
/// hand every terminal to a new one (docs/design/live-upgrade.md §5.1) and says how it went, in one
/// line a script can read:
/// <c>BEAGLE_UPGRADE=OK pid=&lt;pid&gt; moved=&lt;n&gt;</c>, <c>BEAGLE_UPGRADE_FAILED=&lt;stage&gt; &lt;reason&gt;</c>, or
/// <c>BEAGLE_UPGRADE_NONE=</c> when no daemon answers. Exit 0 only for OK.
///
/// <para>Without <c>--to</c> the successor is THIS binary, run with the daemon's own arguments — which
/// is what a deploy wants after it has put the new payload in place: the deploy runs the new build's
/// <c>--upgrade-daemon</c>, and the old daemon starts the new build. <c>--local</c> addresses the
/// persistent local daemon (<c>--local</c> mode) instead of the remote-mode one.</para>
/// </summary>
internal static class LiveUpgradeClient
{
    internal const string OkMarker = "BEAGLE_UPGRADE=OK";
    internal const string FailedMarker = "BEAGLE_UPGRADE_FAILED=";
    internal const string NoneMarker = "BEAGLE_UPGRADE_NONE=";

    /// <summary>The donor's own bounds (connect + ready + serving) with room to spare.</summary>
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(5);

    public static async Task<int> RunAsync(string[] args)
    {
        var local = args.Contains("--local");
        var toIndex = Array.IndexOf(args, "--to");
        string[]? command = toIndex >= 0 ? args[(toIndex + 1)..] : null;
        if (command is { Length: 0 })
        {
            Console.WriteLine($"{FailedMarker}usage --to needs a command");
            return 2;
        }

        var socketPath = local
            ? BeagleTerm.Utilities.LocalServerDiscovery.ReadLive()?.SocketPath ?? BeagleTerm.Utilities.LocalServerDiscovery.SocketPath
            : BeagleTerm.Utilities.SocketPathBuilder.ForClient("session-server");
        var (code, line) = await RequestAsync(local, socketPath, command);
        Console.WriteLine(line);
        return code;
    }

    /// <summary><see cref="UpgradeAtAsync"/> with the key a deployed daemon keeps beside its socket; a local one has none.</summary>
    internal static async Task<(int Code, string Line)> RequestAsync(bool local, string socketPath, string[]? command)
    {
        // The daemon refuses to bind in a directory another user could have made; the client must refuse to trust one, before
        // it reads the key there or sends it. As StdioBridge and bctl do. Nothing there yet is not unsafe, only absent.
        if (File.Exists(socketPath) && BeagleTerm.Utilities.LocalDaemonProof.WhyNotSafeToConnect(socketPath) is { } why)
            return (1, $"{FailedMarker}unsafe {why}");
        string? key = null;
        if (!local)
        {
            try { key = File.ReadAllText(socketPath + ".key").Trim(); }
            catch (Exception) { /* no key file: no daemon of ours is there, the connect below says so */ }
        }
        return await UpgradeAtAsync(socketPath, key, command);
    }

    /// <summary>
    /// Asks the daemon on <paramref name="socketPath"/> to upgrade (to <paramref name="command"/>, else to this
    /// binary with its own arguments). Returns the exit code and the one result line.
    /// </summary>
    internal static async Task<(int Code, string Line)> UpgradeAtAsync(string socketPath, string? key, string[]? command)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using (var connect = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connect.Token);
            if (BeagleTerm.Utilities.LocalDaemonProof.WhyNotSamePeer(socket, socketPath) is { } notUs) return (1, $"{FailedMarker}unsafe {notUs}");
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var cts = new CancellationTokenSource(ReplyTimeout);

            if (key is not null)
            {
                await writer.WriteLineAsync(Request(1, "auth", new { key }).AsMemory(), cts.Token);
                if (await ReplyAsync(reader, 1, cts.Token) is not { } auth || auth.TryGetProperty("error", out _))
                    return (1, $"{FailedMarker}auth the daemon refused this instance's key");
            }

            object parameters = command is not null
                ? new { command }
                : new { program = OwnProgram() };
            await writer.WriteLineAsync(Request(2, SessionServer.UpgradeMethod, parameters).AsMemory(), cts.Token);
            if (await ReplyAsync(reader, 2, cts.Token) is not { } reply)
                return (1, $"{FailedMarker}reply the daemon closed the connection without answering");
            if (reply.TryGetProperty("error", out var error))
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : "refused";
                // A daemon from before live upgrade does not know the method: the caller falls back to a restart.
                return (1, $"{FailedMarker}refused {message}");
            }
            var result = reply.GetProperty("result");
            if (result.TryGetProperty("upgraded", out var upgraded) && upgraded.ValueKind == JsonValueKind.True)
            {
                var pid = result.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                var moved = result.TryGetProperty("moved", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
                return (0, $"{OkMarker} pid={pid} moved={moved}");
            }
            var stage = result.TryGetProperty("stage", out var s) ? s.GetString() : "unknown";
            var reason = result.TryGetProperty("reason", out var r) ? r.GetString() : "";
            return (1, $"{FailedMarker}{stage} {reason}");
        }
        catch (SocketException)
        {
            return (3, NoneMarker);
        }
        catch (IOException)
        {
            return (1, $"{FailedMarker}reply the connection to the daemon broke");
        }
        catch (OperationCanceledException)
        {
            return (1, $"{FailedMarker}timeout the daemon did not answer within {ReplyTimeout.TotalMinutes:0} minutes");
        }
    }

    /// <summary>This binary, as the head of a command line (the host, then the entry assembly when run through <c>dotnet</c>).</summary>
    internal static string[] OwnProgram()
    {
        var host = Environment.ProcessPath ?? "dotnet";
        var viaDotnet = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var entry = typeof(LiveUpgradeClient).Assembly.Location;
        // The successor of an installed daemon runs from the install's server image, as the window starts it: run
        // from the install directory, it would pin that directory against the next install's swap (ServerImage).
        if (entry.Length > 0 && Path.GetDirectoryName(entry) is { } dir && ServerImage.IsInstall(dir))
        {
            var daemon = ServerImage.DaemonPathFor(dir, m => ServerLog.Log(m));
            if (!daemon.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return [daemon]; // it carries its own runtime
            entry = daemon;
        }
        return viaDotnet && entry.Length > 0 ? [host, entry] : [host];
    }

    private static string Request(int id, string method, object parameters) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });

    /// <summary>The response to <paramref name="id"/>, skipping notifications and progress ticks.</summary>
    private static async Task<JsonElement?> ReplyAsync(StreamReader reader, int id, CancellationToken ct)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) return null;
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.GetInt32() == id)
                return doc.RootElement.Clone();
        }
    }
}
