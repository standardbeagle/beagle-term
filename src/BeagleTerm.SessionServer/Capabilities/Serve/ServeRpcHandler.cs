using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.Serve;

/// <summary>One of this daemon's live terminals, as the serve capability needs it: where it started and what it runs.</summary>
internal sealed record ServeLiveTerminal(string ProcessId, string? Name, string? Cwd, string Command, IReadOnlyList<string> Args, int? Pid);

/// <summary>
/// Handles <c>serve.detect</c> and <c>serve.waitListening</c> (docs/features/serve.md). What can be served, and with
/// which command, is <see cref="ServeDetector"/>'s; this adds what only the daemon can know — which of those commands
/// already runs in that folder in one of its terminals, and the ports that terminal's processes listen on (the same
/// <c>/proc</c> reading the project view's resources use, <c>ProcessTreeProbe</c>).
/// </summary>
internal sealed partial class ServeRpcHandler : CapabilityHandler
{
    internal const int MaxPathChars = 4096;
    internal const int DefaultWaitMs = 60_000;
    internal const int MaxWaitMs = 180_000;
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    public override string CapabilityId => CapabilityIds.Serve;

    /// <summary>This daemon's live terminals; wired by the session server.</summary>
    public required Func<IEnumerable<ServeLiveTerminal>> Live { get; init; }

    /// <summary>The ports a process tree listens on; empty where the host cannot say. A test seam.</summary>
    public Func<int, IReadOnlyList<int>> PortsOf { get; init; } = DefaultPortsOf;

    /// <summary>The host the detector asks; a test seam.</summary>
    public ServeHost Host { get; init; } = ServeHost.Current;

    public ServeRpcHandler()
    {
        Register(ServeCapabilityMethods.Detect, RpcWork.Plumbing, HandleDetect);
        Register(ServeCapabilityMethods.WaitListening, RpcWork.Plumbing, HandleWait);
    }

    private async Task HandleDetect(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        if (PathParam(request) is not { } path)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "An absolute path is required", cancellationToken);
            return;
        }
        try
        {
            var answer = await Task.Run(() => DetectWithRunning(path), cancellationToken);
            await client.WriteResponseAsync(request.Id, answer, cancellationToken);
        }
        catch (ArgumentException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "An absolute path is required", cancellationToken);
        }
        catch (FileNotFoundException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "No such file or folder", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ServeCapabilityMethods.Detect, ex, cancellationToken);
        }
    }

    private async Task HandleWait(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var entryId = request.GetStringParam("entryId");
        if (PathParam(request) is not { } path || string.IsNullOrEmpty(entryId) || entryId.Length > 512)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "path and entryId are required", cancellationToken);
            return;
        }
        int? port = request.GetParam("port") is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out var n) && n is > 0 and < 65536 ? n : null;
        var timeoutMs = request.GetParam("timeoutMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetInt32(out var ms)
            ? Math.Clamp(ms, 500, MaxWaitMs) : DefaultWaitMs;
        try
        {
            var answer = await WaitListeningAsync(path, entryId, port, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken);
            await client.WriteResponseAsync(request.Id, answer, cancellationToken);
        }
        catch (ArgumentException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "An absolute path is required", cancellationToken);
        }
        catch (FileNotFoundException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "No such file or folder", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ServeCapabilityMethods.WaitListening, ex, cancellationToken);
        }
    }

    private static string? PathParam(JsonRpcRequest request) =>
        request.GetStringParam("path") is { Length: > 0 and <= MaxPathChars } s && !s.Contains('\0') ? s : null;

    /// <summary>The detector's answer, with each entry that already runs in that folder marked as running.</summary>
    internal ServeDetectResponse DetectWithRunning(string path)
    {
        var answer = ServeDetector.Detect(path, Host);
        var live = Live().ToList();
        var commands = answer.Commands.Select(c => c with { Running = RunningFor(answer.Directory, c.Command, c.Args, live) }).ToList();
        var staticServer = answer.Static is { Command: { } program } s
            ? s with { Running = RunningFor(answer.Directory, program, s.Args, live, staticServer: true) }
            : answer.Static;
        return answer with { Commands = commands, Static = staticServer };
    }

    /// <summary>
    /// Waits for the entry's terminal to listen. Polls the daemon's own terminals for one running the entry in the
    /// folder, and its process tree's ports; for the static server also the port it was given (a host with no
    /// <c>/proc</c> has no tree ports, but can still be asked whether the port answers).
    /// </summary>
    internal async Task<ServeWaitListeningResponse> WaitListeningAsync(string path, string entryId, int? port, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var answer = ServeDetector.Detect(path, Host);
        string? command;
        IReadOnlyList<string> args;
        var isStatic = false;
        if (answer.Commands.FirstOrDefault(c => c.Id == entryId) is { } entry) (command, args) = (entry.Command, entry.Args);
        else if (answer.Static is { Command: { } program } s && s.Id == entryId) (command, args, isStatic) = (program, s.Args, true);
        else return new ServeWaitListeningResponse(false, [], null, "unknown-entry");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        string? seen = null;
        try
        {
            while (true)
            {
                var running = RunningFor(answer.Directory, command, args, Live().ToList(), isStatic);
                if (running is not null)
                {
                    seen = running.ProcessId;
                    if (running.Ports.Count > 0) return new ServeWaitListeningResponse(true, running.Ports, running.ProcessId);
                }
                else if (seen is not null)
                {
                    return new ServeWaitListeningResponse(false, [], seen, "exited");
                }
                if (port is { } known && await AcceptsAsync(known, budget.Token))
                    return new ServeWaitListeningResponse(true, [known], seen);
                await Task.Delay(PollInterval, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ServeWaitListeningResponse(false, [], seen, seen is null ? "not-running" : "timeout");
        }
    }

    private static async Task<bool> AcceptsAsync(int port, CancellationToken cancellationToken)
    {
        using var probe = new TcpClient();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(TimeSpan.FromMilliseconds(400));
        try
        {
            await probe.ConnectAsync(IPAddress.Loopback, port, attempt.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// The live terminal running <paramref name="command"/> with <paramref name="args"/> in <paramref name="dir"/>, if one
    /// does. Commands compare by program name (a spawn may record a resolved path or a <c>.cmd</c>) and arguments; the
    /// static server compares with its port masked, since each detect chooses a new one — so any static server this
    /// daemon started in the folder counts, and its own port is read from its arguments.
    /// </summary>
    internal ServeRunning? RunningFor(string dir, string command, IReadOnlyList<string> args, IReadOnlyList<ServeLiveTerminal> live,
        bool staticServer = false)
    {
        var want = Signature(command, args, staticServer);
        foreach (var t in live)
        {
            if (t.Cwd is null || !SameFolder(t.Cwd, dir) || Signature(t.Command, t.Args, staticServer) != want) continue;
            var ports = new SortedSet<int>(t.Pid is int pid and > 0 ? PortsOf(pid) : []);
            if (staticServer && PortInArgs(t.Args) is { } own) ports.Add(own);
            return new ServeRunning(t.ProcessId, t.Name, [.. ports]);
        }
        return null;
    }

    internal static string Signature(string command, IReadOnlyList<string> args, bool maskPorts)
    {
        var program = Path.GetFileNameWithoutExtension(command.Replace('\\', '/').Split('/')[^1]).ToLowerInvariant();
        var parts = args.Select(a => maskPorts ? PortToken().Replace(a, "#") : a);
        return program + "\0" + string.Join("\0", parts);
    }

    private static int? PortInArgs(IReadOnlyList<string> args)
    {
        foreach (var a in args)
        {
            var m = PortToken().Match(a);
            if (m.Success && m.Groups["port"].Success && int.TryParse(m.Groups["port"].Value, out var port) && port is > 0 and < 65536)
                return port;
        }
        return null;
    }

    /// <summary>A bare port number, or the port of a <c>tcp://host:port</c> listen address.</summary>
    [GeneratedRegex(@"^(?:tcp://[^:/\s]+:)?(?<port>\d{1,5})$")]
    private static partial Regex PortToken();

    private static bool SameFolder(string a, string b)
    {
        static string Norm(string p)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); }
            catch (Exception) { return p; }
        }
        return string.Equals(Norm(a), Norm(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static IReadOnlyList<int> DefaultPortsOf(int pid) =>
        ProjectView.ProcessTreeProbe.Read(pid, ProjectView.ProcessTreeProbe.Snapshot())?.Ports ?? [];
}
