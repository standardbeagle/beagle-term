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

    [Fact]
    public async Task EveryRegisteredMethod_IsClassified_NewWorkOrPlumbing()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            var registered = server.RegisteredMethods().ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(registered);
            var unclassified = registered.Where(m => !DrainPolicy.IsClassified(m)).Order().ToArray();
            Assert.True(unclassified.Length == 0,
                "methods DrainPolicy does not classify (say whether each starts new work — a terminal, a process, a pane, " +
                "an agent chat — or keeps existing work going / only reads): " + string.Join(", ", unclassified));

            // Every new-work method is one the daemon serves: a stale entry reads as a drain it is not.
            var stale = DrainPolicy.NewWorkMethods.Where(m => !registered.Contains(m)).Order().ToArray();
            Assert.True(stale.Length == 0, "new-work methods no handler registers: " + string.Join(", ", stale));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public void AFamilyClassifiedWhole_HoldsNoNewWork_AndEveryNewWorkMethodIsInAMixedFamily()
    {
        foreach (var method in DrainPolicy.NewWorkMethods)
        {
            Assert.DoesNotContain(DrainPolicy.PlumbingFamilies, f => method.StartsWith(f, StringComparison.Ordinal));
            Assert.Contains(DrainPolicy.MixedFamilies, f => method.StartsWith(f, StringComparison.Ordinal));
        }
        Assert.Empty(DrainPolicy.MixedFamilies.Intersect(DrainPolicy.PlumbingFamilies));
    }

    [Fact]
    public void ANewMethodInAMixedFamily_IsNotClassifiedUntilItSaysWhichItIs()
    {
        Assert.False(DrainPolicy.IsClassified("process.somethingNew"));
        Assert.False(DrainPolicy.IsClassified("brandnewfamily.method"));
        Assert.True(DrainPolicy.IsClassified("git.status"));
        Assert.True(DrainPolicy.IsClassified("process.input"));
    }

    [Theory]
    [InlineData("process.spawn", true)]
    [InlineData("process.run", true)]
    [InlineData("pane.split", true)]
    [InlineData("pane.newWindow", true)]
    [InlineData("acp.create", true)]
    [InlineData("copilot.create", true)]
    [InlineData("session.create", true)]
    // Work inside an existing terminal or session continues while draining.
    [InlineData("sm.exec", false)]
    [InlineData("acp.input", false)]
    [InlineData("copilot.send", false)]
    [InlineData("process.input", false)]
    [InlineData("process.attach", false)]
    [InlineData("process.resize", false)]
    [InlineData("process.transcript", false)]
    [InlineData("desktop.addProcess", false)]
    [InlineData("file.read", false)]
    [InlineData("health", false)]
    public void WhatIsNewWork(string method, bool newWork)
        => Assert.Equal(newWork, DrainPolicy.IsNewWork(Request(method), _ => false));

    [Fact]
    public void SmConnect_IsNewWorkOnlyWhenItWouldBuildANewManager()
    {
        var request = Request("sm.connect", new { sessionKey = "desk-1" });
        var key = SessionManagerRegistry.IndexKeyFor("desk-1", null);
        Assert.True(DrainPolicy.IsNewWork(request, _ => false));
        // A reload, a reconnect, a restore: all reattach to the live manager, and never wait on a drain.
        Assert.False(DrainPolicy.IsNewWork(request, k => k == key));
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
