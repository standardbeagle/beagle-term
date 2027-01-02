using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// BeagleTerm.Tests.SessionServer would shadow the real namespace (see DaemonRestoreContractTests). Not Integration:
// nothing here spawns a runspace, a PTY or an agent.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The drain: once an until-idle replace is scheduled, the daemon starts no new work (<see cref="DrainPolicy"/>) — and
/// every method it serves says whether it is new work, in one place.
/// </summary>
public sealed class DrainPolicyTests
{
    // ---- the classification invariant --------------------------------------------------------------------

    /// <summary>The methods that create a process, a terminal, a pane, a session manager or an agent conversation today.</summary>
    private static readonly Dictionary<string, RpcWork> CreatesWork = new(StringComparer.Ordinal)
    {
        ["process.spawn"] = RpcWork.NewWork,
        ["process.run"] = RpcWork.NewWork,
        ["session.create"] = RpcWork.NewWork,
        ["pane.split"] = RpcWork.NewWork,
        ["process.spawnInProject"] = RpcWork.NewWork,
        ["pane.newWindow"] = RpcWork.NewWork,
        ["pane.respawn"] = RpcWork.NewWork,
        // A /claude chat to a terminal and back (D8): starts claude in a terminal, or the chat's CLI again.
        ["process.handover"] = RpcWork.NewWork,
        ["process.claudeResume"] = RpcWork.NewWork,
        ["acp.create"] = RpcWork.NewWork,
        // A status-bar item clicked: runs its configured command now (docs/features/status-items.md).
        ["status.run"] = RpcWork.NewWork,
        // A UI action chosen (docs/features/ui-actions.md): starts its command; its result may open a terminal.
        ["action.run"] = RpcWork.NewWork,
        ["action.result"] = RpcWork.NewWork,
        // A Claude account's sign-in: starts Claude Code's own login on this host.
        ["claudeacct.login"] = RpcWork.NewWork,
        ["sm.connect"] = RpcWork.NewSessionManager,
    };

    /// <summary>
    /// Registrations whose handler NAME says it creates or starts something, and that are plumbing all the same — each
    /// with why. Anything else so named must be new work (see <see cref="ARegistrationThatSoundsLikeItStartsWork_IsNewWork"/>).
    /// </summary>
    private static readonly Dictionary<string, string> NamedLikeWorkButPlumbing = new(StringComparer.Ordinal)
    {
        ["desktop.create"] = "a tab: no process",
        ["desktop.split"] = "places an existing terminal beside another",
        ["desktop.startWaiting"] = "writes the user's Start into the row; the process itself is asked for with process.spawn, which a drain holds",
        ["ps.resolveLaunch"] = "a read: how a command would launch",
        ["sm.exec"] = "the next command of a session that exists: work inside it continues while draining",
        ["process.createReadonly"] = "a view of a stream the caller pipes in; nothing runs here, and refusing it would break the caller's own pipeline",
        ["container.start"] = "starts again a container this server stopped: the container runtime owns it, and the record is on disk for the successor",
        ["secret.recovery.create"] = "generates a recovery key to show once; no process, nothing stored until it is confirmed",
    };

    [Fact]
    public async Task EveryRegisteredMethod_DeclaresItsWork_AndWhatCreatesWorkIsNewWork()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            var registered = server.RegisteredMethods().ToHashSet(StringComparer.Ordinal);
            var declared = server.RegisteredWork().ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            Assert.NotEmpty(registered);
            Assert.Empty(registered.Where(m => !declared.ContainsKey(m)));

            // What creates work is new work, and nothing else is: a new method that creates work is added here on
            // purpose, and a creating method downgraded to plumbing fails.
            var newWork = declared.Where(kv => kv.Value != RpcWork.Plumbing).ToDictionary(kv => kv.Key, kv => kv.Value);
            Assert.Equal(CreatesWork.OrderBy(kv => kv.Key), newWork.OrderBy(kv => kv.Key));
            foreach (var (method, work) in CreatesWork) Assert.Equal(work, server.WorkOf(method));
            Assert.Equal(RpcWork.Plumbing, server.WorkOf("health"));
            Assert.Null(server.WorkOf("nobody.registers.this"));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// The structural half: a registration whose handler is named like it spawns, creates, starts or splits must be new
    /// work, unless it is listed with why. Reads the daemon's own source, so a new handler cannot slip through as plumbing
    /// by its registration alone.
    /// </summary>
    [Fact]
    public void ARegistrationThatSoundsLikeItStartsWork_IsNewWork()
    {
        var dir = Path.Combine(RepoRoot(), "src", "BeagleTerm.SessionServer");
        var registration = new System.Text.RegularExpressions.Regex(
            @"(?<![.\w])Register\(""(?<m>[^""]+)"",\s*RpcWork\.(?<w>\w+),(?<rest>.*)$");
        var sounds = new System.Text.RegularExpressions.Regex(@"Spawn|Create|Respawn|Split|NewWindow|Launch|Start|Run\b|Exec\b");
        var offenders = new List<string>();
        var seen = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            foreach (var line in File.ReadLines(file))
            {
                var m = registration.Match(line);
                if (!m.Success) continue;
                seen++;
                if (m.Groups["w"].Value != nameof(RpcWork.Plumbing)) continue;
                var method = m.Groups["m"].Value;
                if (!sounds.IsMatch(m.Groups["rest"].Value) && !sounds.IsMatch(method.Replace(".", " ").Replace("create", "Create")))
                    continue;
                if (NamedLikeWorkButPlumbing.ContainsKey(method)) continue;
                offenders.Add($"{Path.GetFileName(file)}: {method}");
            }
        }
        Assert.True(seen > 150, $"only {seen} registrations found: the scan no longer sees them");
        Assert.True(offenders.Count == 0,
            "registered as plumbing but named like it starts work — declare RpcWork.NewWork, or list it with why: " +
            string.Join(", ", offenders));
    }

    // RpcWork is internal, so the theory names it by string (a public test cannot take an internal type).
    [Theory]
    [InlineData("NewWork", true)]
    [InlineData("Plumbing", false)]
    [InlineData(null, false)]
    public void WhatIsNewWork(string? work, bool newWork)
        => Assert.Equal(newWork, DrainPolicy.IsNewWork(Request("x.y"),
            work is null ? null : Enum.Parse<RpcWork>(work), _ => false));

    [Fact]
    public void SmConnect_IsNewWorkOnlyWhenItWouldBuildANewManager()
    {
        var request = Request("sm.connect", new { sessionKey = "desk-1" });
        var key = SessionManagerRegistry.IndexKeyFor("desk-1", null);
        Assert.True(DrainPolicy.IsNewWork(request, RpcWork.NewSessionManager, _ => false));
        // A reload, a reconnect, a restore: all reattach to the live manager, and never wait on a drain.
        Assert.False(DrainPolicy.IsNewWork(request, RpcWork.NewSessionManager, k => k == key));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void TheOverride_MustNameThePendingPlan()
    {
        Assert.True(DrainPolicy.Overrides(Request("process.spawn", new { drainOverride = "sd-1" }), "sd-1"));
        Assert.False(DrainPolicy.Overrides(Request("process.spawn", new { drainOverride = "sd-0" }), "sd-1"));
        Assert.False(DrainPolicy.Overrides(Request("process.spawn"), "sd-1"));
    }

    // ---- the planner's drain state ------------------------------------------------------------------------

    [Fact]
    public async Task OnlyAPendingUntilIdlePlanDrains()
    {
        var (planner, host) = Planner();
        Assert.Null(planner.Draining());

        host.Set("a", "working");
        // A grace plan has a deadline: it does not drain.
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "r", TimeSpan.FromSeconds(30), false, false, null, "window"));
        Assert.Null(planner.Draining());

        // Switched to until-idle: now it drains, and says what it waits on.
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "r", TimeSpan.Zero, false, false, null, "window", UntilIdle: true));
        var drain = planner.Draining();
        Assert.NotNull(drain);
        Assert.Equal(1, drain!.Working);
        Assert.True(planner.Current()!.Draining);

        planner.NoteRefused(drain.PlanId);
        planner.NoteRefused("another-plan");
        Assert.Equal(1, planner.Current()!.Refused);
        Assert.Contains("\"draining\":true", JsonSerializer.Serialize(planner.Current()!.Wire()));

        // Cancelled: no plan, no drain.
        planner.Cancel(null, "window", null);
        Assert.Null(planner.Draining());
    }

    [Fact]
    public async Task AProceedingPlan_NoLongerDrains()
    {
        var (planner, host) = Planner();
        host.Set("a", "working");
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "r", TimeSpan.Zero, false, false, null, "window", UntilIdle: true));
        Assert.NotNull(planner.Draining());
        host.Set("a", "idle");
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Null(planner.Draining());
    }

    [Fact]
    public async Task TheUntilIdleNote_TellsAgentsNewTerminalsWait_AndRunningOnesContinue()
    {
        var (planner, host) = Planner();
        host.Set("a", "working");
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "r", TimeSpan.Zero, false, false, null, "window", UntilIdle: true));
        var note = ShutdownPlanner.NoteText(planner.Current()!);
        Assert.Contains("new terminals wait", note);
        Assert.Contains("running terminals", note);
    }

    // ---- at the wire ----------------------------------------------------------------------------------------

    [Fact]
    public async Task WhileDraining_NewWorkIsRefusedWithThePlanId_AndPlumbingIsNot()
    {
        var server = IsolatedDaemon.Create();
        DaemonWireClient? client = null;
        try
        {
            var (planner, host) = Planner();
            host.Set("a", "working");
            server.UseDrainPlannerForTests(planner);
            client = await DaemonWireClient.ConnectAsync(server);

            // Not draining yet: a split against a pane that does not exist fails as itself.
            Assert.NotEqual(DrainPolicy.DrainingCode, ErrorCode(await client.RequestAsync("pane.split", new { target = "%nope" })));

            var announced = await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "newer build",
                TimeSpan.Zero, false, false, null, "window", UntilIdle: true));
            var planId = announced.Plan.Id;

            var refused = await client.RequestAsync("pane.split", new { target = "%nope" });
            var error = refused.GetProperty("error");
            Assert.Equal(DrainPolicy.DrainingCode, error.GetProperty("code").GetInt32());
            var data = error.GetProperty("data");
            Assert.Equal("draining", data.GetProperty("reason").GetString());
            Assert.Equal(planId, data.GetProperty("planId").GetString());
            Assert.Equal(1, data.GetProperty("working").GetInt32());
            Assert.Contains("running ones continue", error.GetProperty("message").GetString());
            Assert.Equal(1, planner.Current()!.Refused);

            // Plumbing and reads are never refused for the drain (they may still fail on their own terms: no session here).
            Assert.NotEqual(DrainPolicy.DrainingCode, ErrorCode(await client.RequestAsync("process.list")));
            Assert.NotEqual(DrainPolicy.DrainingCode, ErrorCode(await client.RequestAsync("pane.list")));
            Assert.NotEqual(DrainPolicy.DrainingCode, ErrorCode(await client.RequestAsync("health")));

            // The user's one-off override starts it here — only when it names THIS plan.
            Assert.Equal(DrainPolicy.DrainingCode,
                ErrorCode(await client.RequestAsync("pane.split", new { target = "%nope", drainOverride = "sd-stale" })));
            Assert.NotEqual(DrainPolicy.DrainingCode,
                ErrorCode(await client.RequestAsync("pane.split", new { target = "%nope", drainOverride = planId })));

            // A cancelled replace releases the drain: new work starts on this daemon again.
            planner.Cancel(planId, "window", "kept");
            Assert.NotEqual(DrainPolicy.DrainingCode, ErrorCode(await client.RequestAsync("pane.split", new { target = "%nope" })));
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private static JsonRpcRequest Request(string method, object? args = null)
    {
        var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = args ?? new { } });
        return JsonRpcProtocol.TryParseRequest(line) ?? throw new InvalidOperationException("unparseable request");
    }


    private static int? ErrorCode(JsonElement doc)
        => doc.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var c) ? c.GetInt32() : null;

    private sealed class FakeHost : IShutdownHost
    {
        private readonly List<ShutdownTerminal> _live = [];
        public IReadOnlyList<ShutdownTerminal> Terminals() { lock (_live) return _live.ToList(); }
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;

        public void Set(string id, string state)
        {
            lock (_live)
            {
                _live.RemoveAll(t => t.ProcessId == id);
                _live.Add(new ShutdownTerminal(id, "%" + id, "term-" + id, state));
            }
        }
    }

    private static (ShutdownPlanner Planner, FakeHost Host) Planner()
    {
        var host = new FakeHost();
        return (new ShutdownPlanner(host, new FakeTimeProvider(DateTimeOffset.UnixEpoch), startTimer: false), host);
    }
}
