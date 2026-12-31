using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// What the drivers of a live upgrade host: a real session server on its own temp state root and socket, the servers that are to take
/// over from it, and the real exchange between them (Linux). The driver is the new server's Program, as in
/// <see cref="LiveUpgradeRollbackDriver"/>. Clients speak the wire, through the whole dispatch.
/// </summary>
sealed class HandoverHost : IDisposable
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    /// <summary>
    /// For an answer that the product may fail to give. Well under the runner's limit for a step (60 s), so that a scenario ends with what
    /// was observed, and not with a driver that took too long.
    /// </summary>
    public static readonly TimeSpan Answer = TimeSpan.FromSeconds(10);

    // One for the whole run: building its PowerShell takes seconds. For the same reason no new server gets to rebuild it (RebuildGateForTests).
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() => new SessionManagerInstance("sm-statewalk-handover", "statewalk") { JobControlBash = () => null });

    /// <summary>The session manager of every scenario. It outlives them: take it out of a server before that one is disposed.</summary>
    public static SessionManagerInstance Manager => s_manager.Value;

    private readonly List<Daemon> _servers = [];
    private readonly List<DaemonWireClient> _clients = [];
    private readonly HashSet<string> _programs = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _rebuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LiveUpgradeLaunch? _launch;

    public HandoverHost()
    {
        // The servers of every scenario share this process, and with it one instance id.
        Daemon.ForgetLineageForTests();
        Old = Daemon.CreateIsolatedForTests();
        Old.KeepStateRootOnDisposeForTests = true;
        Old.SessionManagersForTests[s_manager.Value.Id] = s_manager.Value;
        _servers.Add(Old);
    }

    public Daemon Old { get; }

    /// <summary>The last server that was started to take over.</summary>
    public Daemon? New { get; private set; }

    /// <summary>How the old server says the last upgrade ended.</summary>
    public Task<Daemon.UpgradeOutcome>? Outcome { get; private set; }

    public string StateRoot => Old.IsolatedStateRootForTests!;

    public static bool Has(Daemon? server, string processId) => server?.ProcessHandlerForTests.TryGetLiveProcess(processId, out _) == true;

    public static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() ?? "error" : "error" : null;

    public async Task<DaemonWireClient> ConnectAsync(Daemon server, bool window = false)
    {
        var client = await DaemonWireClient.ConnectAsync(server, Bound);
        _clients.Add(client);
        if (window) await DeclareWindowAsync(client);
        return client;
    }

    public static async Task DeclareWindowAsync(DaemonWireClient client) =>
        Result(await client.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }, Bound), "client.supersede");

    public static JsonElement Result(JsonElement reply, string what) =>
        Reason(reply) is { } no ? throw new InvalidOperationException($"{what} refused: {no}") : reply.GetProperty("result");

    /// <summary>Starts a program of the old server's, held by <paramref name="client"/>. Without a terminal its pipes are the server's own, so it cannot move.</summary>
    public async Task<string> SpawnAsync(DaemonWireClient client, string command, string[] args, bool terminal = true)
    {
        var made = Result(await client.RequestAsync("process.spawn",
            new { sessionManagerId = s_manager.Value.Id, command, args, cwd = "/", cols = 80, rows = 24, usePty = terminal }, Bound), "process.spawn");
        var id = made.GetProperty("processId").GetString()!;
        _programs.Add(id);
        return id;
    }

    /// <summary>
    /// Begins an upgrade and takes it as far as a new server that has the path and none of the terminals. Null when the old server
    /// did not hand over; <see cref="Outcome"/> says why.
    /// </summary>
    public async Task<LiveUpgradeLaunch?> BindAsync()
    {
        var next = New = Daemon.CreateSuccessorForTests(Old);
        next.KeepStateRootOnDisposeForTests = true;
        next.RebuildGateForTests = _rebuild.Task;
        _servers.Add(next);
        Outcome = Begin(Old, out var received);
        if (await LaunchAsync(received, Outcome) is not { } launch) return null;
        _launch = launch;
        launch.Expect(next);
        await next.StartAsync();
        return launch;
    }

    /// <summary>Begins a hand-over of <paramref name="from"/>. What the server that is to take over receives comes in <paramref name="received"/>.</summary>
    public static Task<Daemon.UpgradeOutcome> Begin(Daemon from, out Task<LiveUpgradeLaunch?> received)
    {
        var launch = new TaskCompletionSource<LiveUpgradeLaunch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        received = launch.Task;
        return Task.Run(() => from.UpgradeAsync(path =>
        {
            _ = Task.Run(async () =>
            {
                try { launch.SetResult(await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path])); }
                catch (Exception) { launch.SetResult(null); } // the old server says why
            });
            return 0;
        }, CancellationToken.None));
    }

    /// <summary>What the new server received once it may take the path; null when the old one did not hand over.</summary>
    public static async Task<LiveUpgradeLaunch?> LaunchAsync(Task<LiveUpgradeLaunch?> received, Task<Daemon.UpgradeOutcome> outcome)
    {
        await Task.WhenAny(received, outcome).WaitAsync(Bound);
        return received.IsCompleted ? await received : null;
    }

    /// <summary>A whole upgrade, as far as it goes.</summary>
    public async Task<Daemon.UpgradeOutcome> UpgradeAsync()
    {
        if (await BindAsync() is { } launch) await launch.CompleteAsync(New!);
        return await Outcome!.WaitAsync(Bound);
    }

    /// <summary>What Program does when the new server cannot go on: the path first, then the word, then its end.</summary>
    public async Task<Daemon.UpgradeOutcome> FailAsync()
    {
        await New!.AbandonEndpointAsync();
        await _launch!.AbortAsync("the scenario");
        _launch.Dispose();
        await New.DisposeAsync();
        return await Outcome!.WaitAsync(Bound);
    }

    /// <summary>The program is killed, and <paramref name="server"/> has seen it.</summary>
    public async Task KillAsync(Daemon server, string processId)
    {
        if (!server.ProcessHandlerForTests.TryGetLiveProcess(processId, out var held)) return;
        using (var program = System.Diagnostics.Process.GetProcessById(held.Model.Pid!.Value)) program.Kill();
        for (var until = DateTime.UtcNow + Bound; Has(server, processId); await Task.Delay(1))
            if (DateTime.UtcNow > until) throw new TimeoutException("the end of a killed program was not seen");
    }

    /// <summary>Ends the program here, wherever it is held: the shared manager outlives the scenario.</summary>
    private void End(string processId)
    {
        foreach (var server in _servers)
            if (server.ProcessHandlerForTests.TryGetLiveProcess(processId, out var held))
                try { held.Dispose(); } catch (Exception) { }
    }

    public void Dispose()
    {
        if (Outcome is { IsCompleted: false })
        {
            // Bound and not told to go on or to give up.
            New!.AbandonEndpointAsync().GetAwaiter().GetResult();
            _launch?.AbortAsync("the scenario ended").GetAwaiter().GetResult();
            try { Outcome.WaitAsync(Bound).GetAwaiter().GetResult(); } catch (TimeoutException) { }
        }
        _launch?.Dispose();
        foreach (var program in _programs) End(program);
        foreach (var client in _clients) client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Old.SessionManagersForTests.TryRemove(s_manager.Value.Id, out _);
        foreach (var server in _servers) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _rebuild.SetResult();
        try { Directory.Delete(StateRoot, recursive: true); } catch (IOException) { }
        try { File.Delete(Old.SocketPath + ".bind"); } catch (IOException) { }
    }
}
