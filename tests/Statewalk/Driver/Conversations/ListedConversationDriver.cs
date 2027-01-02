using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/listed-conversation.kdl: a terminal on a desktop, in one real session server after another on one state root. Its program is a bash
/// that hands on what it is told to report: the agent's own words over the terminal's secret (OSC 7577). Linux only.
///
/// Bindings: clear and resume = a report that names the conversation; end = one that withdraws it; lose = the server is disposed and
/// another one started, as after a plain restart; reopen = <c>process.spawn {continueOf}</c> and the desktop's row with the new terminal in it;
/// close = <c>process.kill</c> of one that runs, and <c>desktop.removeProcess</c>.
/// Observed: <c>conversations.list</c>, the desktop's row, and whether the server runs the terminal. A list that is not complete is a fault.
/// </summary>
sealed class ListedConversationDriver : IScenarioDriver
{
    public const string Fixture = "one-terminal-two-conversations";
    private const string Desktop = "d", Tile = "tile";

    private readonly Dictionary<string, string> _ids = new() { ["c1"] = Guid.NewGuid().ToString(), ["c2"] = Guid.NewGuid().ToString() };
    private readonly HashSet<string> _begun = ["c1"];
    private readonly List<Daemon> _servers = [];
    private DaemonWireClient? _window;
    private string _terminal = "", _token = "";
    private int _pid;
    private bool _closed;
    private readonly List<string> _terminals = [];
    private Dictionary<string, string>? _listed;

    private Daemon Server => _servers[^1];

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("the terminal's program is bash");
        Daemon.ForgetLineageForTests();
        await ServeAsync(Daemon.CreateIsolatedForTests());
        await CallAsync("desktop.create", new { id = Desktop, name = Desktop });
        await OpenAsync(null);
        await ReportAsync("c1");
        return null;
    }

    private async Task ServeAsync(Daemon server)
    {
        server.KeepStateRootOnDisposeForTests = true;
        HandoverHost.Manager.Transcripts = server.TranscriptsForTests; // as sm.connect sets it
        server.SessionManagersForTests[HandoverHost.Manager.Id] = HandoverHost.Manager;
        _servers.Add(server);
        _window = await DaemonWireClient.ConnectAsync(server, HandoverHost.Bound);
        await HandoverHost.DeclareWindowAsync(_window);
    }

    private async Task<JsonElement> CallAsync(string method, object args) => HandoverHost.Result(await _window!.RequestAsync(method, args, HandoverHost.Bound), method);

    private async Task OpenAsync(string? continueOf)
    {
        var said = Path.Combine(Server.IsolatedStateRootForTests!, "token-" + Guid.NewGuid().ToString("N"));
        // Each line it is given is a report, in base64: a terminal would change the bytes of one typed as it is.
        const string Program = "stty -echo; printf %s \"$OSC7577_TOKEN\" > \"$0.part\" && mv \"$0.part\" \"$0\"; while read -r line; do printf %s \"$line\" | base64 -d; done";
        var made = await CallAsync("process.spawn", new
        {
            sessionManagerId = HandoverHost.Manager.Id, command = "bash", args = new[] { "--norc", "--noprofile", "-c", Program, said }, cwd = "/", cols = 200, rows = 24, usePty = true, continueOf,
        });
        (_terminal, _pid) = (made.GetProperty("processId").GetString()!, made.GetProperty("pid").GetInt32());
        _terminals.Add(_terminal);
        await UntilAsync(() => Task.FromResult(File.Exists(said)), "the terminal's program runs");
        _token = await File.ReadAllTextAsync(said);
        File.Delete(said);
        await CallAsync("desktop.addProcess", new { desktopId = Desktop, process = new { id = Tile, name = "bash", type = "pty", command = "bash", daemonProcessId = _terminal, daemonInstanceId = Daemon.InstanceId } });
    }

    /// <summary>The agent names its conversation to the terminal, or (null) says that it has ended.</summary>
    private async Task ReportAsync(string? conversation)
    {
        static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        var what = conversation is null ? "clear=1" : "argv=" + string.Join(',', new[] { "claude", "--resume", _ids[conversation] }.Select(B64));
        var body = $"pid={_pid}:time={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:{what}";
        var frame = $"\u001b]7577;{body}:mac={Osc7577.Mac(Encoding.ASCII.GetBytes(body), _token)}\u0007";
        await CallAsync("process.input", new { processId = _terminal, data = B64(B64(frame) + "\n") });
        await UntilAsync(() => Task.FromResult(Server.ProcessHandlerForTests.TryGetLiveProcess(_terminal, out var p) && (conversation is null
            ? p.CurrentResume is null : p.CurrentResume?.Argv.Contains(_ids[conversation]) == true)), "the server has the report");
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _listed = null;
        switch (r.Action)
        {
            case "clear":
                _begun.Add("c2");
                await ReportAsync("c2");
                return Reply.Done();
            case "resume":
                await ReportAsync(r.Instance);
                return Reply.Done();
            case "end":
                await ReportAsync(null);
                return Reply.Done();
            case "lose":
                await StopAsync();
                AnotherProcessWrote(_servers[0].IsolatedStateRootForTests!);
                var next = Daemon.CreateSuccessorForTests(_servers[0]);
                next.AdoptsFromDonor = false; // nobody hands over to it
                await ServeAsync(next);
                return Reply.Done();
            case "reopen":
                await OpenAsync(_terminal);
                return Reply.Done();
            case "close":
                if (HandoverHost.Has(Server, _terminal))
                {
                    await CallAsync("process.kill", new { processId = _terminal });
                    await UntilAsync(() => Task.FromResult(!Server.ProcessHandlerForTests.HasProcess(_terminal)), "the closed terminal has ended");
                }
                await CallAsync("desktop.removeProcess", new { processId = Tile });
                _closed = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>
    /// The servers of a scenario share this process, and with it an id and a process number. What the last one wrote of its end is made
    /// another's, as it is after a restart: a server leaves its own entries alone.
    /// </summary>
    private static void AnotherProcessWrote(string root)
    {
        var another = "gone-" + Guid.NewGuid().ToString("N");
        foreach (var file in new[] { RestartRecord.FileName, ShutdownLedger.FileName }.Select(n => Path.Combine(root, n)).Where(File.Exists))
            File.WriteAllText(file, File.ReadAllText(file).Replace(Daemon.InstanceId, another)
                .Replace($"\"Pid\":{Environment.ProcessId},", $"\"Pid\":{int.MaxValue},")); // no process has that one
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Terminal")
        {
            var shown = (await CallAsync("desktop.list", new { })).GetRawText().Contains($"\"{Tile}\"", StringComparison.Ordinal);
            return Reply.Ok((HandoverHost.Has(Server, _terminal), shown) switch { (true, true) => "Open", (false, true) => "Lost", (false, false) => "Closed", _ => "Other(it runs, and no desktop shows it)" });
        }
        if (!_begun.Contains(instance)) return Reply.Ok("NotBegun");
        var state = (_listed ??= await ListAsync()).GetValueOrDefault(_ids[instance], "Gone");
        return Reply.Ok(_closed && state != "Gone" ? $"Other({state}, though the terminal is closed; it is still in {string.Join(", ", WhereItIs())})" : state);
    }

    /// <summary>The server's files that name one of the scenario's terminals.</summary>
    private IEnumerable<string> WhereItIs()
    {
        var root = Server.IsolatedStateRootForTests!;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string text;
            try { text = Encoding.Latin1.GetString(File.ReadAllBytes(file)); }
            catch (IOException) { continue; }
            if (_terminals.Any(t => text.Contains(t, StringComparison.Ordinal) || file.Contains(t, StringComparison.Ordinal))) yield return Path.GetRelativePath(root, file);
        }
    }

    /// <summary>What became of each conversation, by its id.</summary>
    private async Task<Dictionary<string, string>> ListAsync()
    {
        var answer = await CallAsync("conversations.list", new { });
        if (!answer.GetProperty("complete").GetBoolean()) throw new InvalidOperationException($"the list is not complete: {answer.GetProperty("problems")}");
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in answer.GetProperty("conversations").EnumerateArray())
        {
            foreach (var earlier in c.GetProperty("earlier").EnumerateArray()) found.TryAdd(earlier.GetString()!, "Earlier");
            var state = c.GetProperty("state").GetString() switch { "running" => "Running", "process-gone" => "ProcessGone", "ended-by-user" => "Ended", var other => $"Other({other})" };
            if (c.GetProperty("conversation").GetString() is not { } id) state = $"Other(one that is not known: {state})";
            else if (!found.TryAdd(id, state)) found[id] = $"Other({found[id]} and {state})";
        }
        return found;
    }

    private static async Task UntilAsync(Func<Task<bool>> met, string what)
    {
        for (var waited = Stopwatch.StartNew(); !await met(); await Task.Delay(2))
            if (waited.Elapsed > HandoverHost.Answer) throw new TimeoutException($"it did not come to this: {what}");
    }

    /// <summary>The server goes, and its terminals with it: the shared manager would keep them.</summary>
    private async Task StopAsync()
    {
        Server.SessionManagersForTests.TryRemove(HandoverHost.Manager.Id, out _);
        Server.ProcessHandlerForTests.TryGetLiveProcess(_terminal, out var held);
        await _window!.DisposeAsync();
        await Server.DisposeAsync();
        try { held?.Dispose(); } catch (Exception) { }
    }

    public void Dispose()
    {
        if (_servers.Count == 0) return;
        StopAsync().GetAwaiter().GetResult();
        try { Directory.Delete(_servers[0].IsolatedStateRootForTests!, recursive: true); } catch (IOException) { }
    }
}
