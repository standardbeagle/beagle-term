using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The requests that reach a daemon while it hands over, over the wire, in a real hand-over between two daemons
/// (<see cref="LiveUpgradeTests"/> says how): what a client is told is done is so in the daemon that serves afterwards,
/// whichever that is. The order of the calls is modelled in tests/Statewalk/models/handover-requests-race.kdl.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeRequestTests
{
    private static JsonElement Result(JsonElement reply, string what) => LiveUpgradeTests.Result(reply, what);

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() : null;

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task ARequestDuringTheHandOver_IsDoneByTheDaemonThatServesNext(string? fault)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            var token = ProcessTokens.TokenOf(processId);
            successor = Daemon.CreateSuccessorForTests(donor); // has read every file before any of this
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            Result(await window.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }), "client.supersede");
            await using var terminal = await DaemonWireClient.ConnectAsync(donor);

            async Task<string> AskAsync(string id)
            {
                Result(await terminal.RequestAsync("surface.post", new
                {
                    callerToken = token, id, kind = "markdown", title = id, carrier = "mcp",
                    data = new { markdown = "Go?" }, actions = new[] { new { id = "approve", label = "Approve" } },
                }), "surface.post");
                // Waiting for the press is what makes it a question to the user.
                Result(await terminal.RequestAsync("surface.waitEvent", new { callerToken = token, surfaceId = id, waitMs = 1, ack = Array.Empty<string>() }), "surface.waitEvent");
                return Result(await window.RequestAsync("post.list", new { all = true }), "post.list").GetProperty("posts").EnumerateArray()
                    .Single(p => p.GetProperty("title").GetString() == id).GetProperty("id").GetString()!;
            }
            var answered = await AskAsync("answered");
            var dismissed = await AskAsync("dismissed");
            var mail = Result(await terminal.RequestAsync("msg.send", new { to = processId, text = "before", callerToken = token }), "msg.send")
                .GetProperty("messageId").GetString()!;

            var sent = new Dictionary<string, (DaemonWireClient Client, int Id)>();
            donor.WhileRequestsWaitForTests = async () =>
            {
                void Send(DaemonWireClient client, string method, object args) => sent[method] = (client, client.Send(method, args));
                Send(terminal, "msg.ack", new { ids = new[] { mail }, callerToken = token });
                Send(terminal, "msg.send", new { to = processId, text = "during", callerToken = token });
                Send(window, "post.answer", new { id = answered, actionId = "approve" });
                Send(window, "post.dismiss", new { ids = new[] { dismissed } });
                Send(window, "desktop.create", new { id = "d1", name = "During" });
                Send(window, "process.rename", new { processId, name = "renamed" });
                Send(terminal, "msg.recv", new { callerToken = token });
                Send(window, "process.spawn", new { sessionManagerId = smId, command = "bash", args = new[] { "--norc" }, cols = 80, rows = 24 });
                using var bound = new CancellationTokenSource(TestTimeouts.Hang);
                while (donor.HandoverGateForTests.Unsettled < 5) await Task.Delay(5, bound.Token);
                // A read is answered meanwhile.
                Result(await window.RequestAsync("health", new { }), "health");
                Assert.All(sent.Values, s => Assert.Null(s.Client.TryFindReply(s.Id)));
            };

            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try { outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);

            var replies = new Dictionary<string, JsonElement>();
            foreach (var (method, (client, id)) in sent) replies[method] = await client.AwaitReplyAsync(id);
            foreach (var method in new[] { "msg.ack", "msg.send", "post.answer", "post.dismiss", "desktop.create", "process.rename" })
                Result(replies[method], method);
            if (fault is null)
            {
                // Nothing was done, and both clients ask again by themselves: bctl, and the window's held spawn.
                Assert.Equal("upgrading", Reason(replies["msg.recv"]));
                Assert.Equal("draining", Reason(replies["process.spawn"]));
                Assert.True(await donor.HandoverGateForTests.SettledAsync(TestTimeouts.Hang));
                await adoption!.WaitAsync(TestTimeouts.Hang);
                await donor.DisposeAsync();
            }
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));

            await using var after = await DaemonWireClient.ConnectAsync(fault is null ? successor : donor);
            Result(await after.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }), "client.supersede");
            var read = fault is null ? await after.RequestAsync("msg.recv", new { callerToken = token }) : replies["msg.recv"];
            Assert.Equal(["during"], Result(read, "msg.recv").GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!));
            foreach (var id in new[] { answered, dismissed })
                Assert.NotEqual("open", Result(await after.RequestAsync("post.get", new { id }), "post.get").GetProperty("post").GetProperty("state").GetString());
            Assert.Contains("During", Result(await after.RequestAsync("desktop.list", new { }), "desktop.list").GetRawText());
            Assert.Contains("renamed", Result(await after.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
            if (fault is not null)
                await after.RequestAsync("process.kill", new { processId = Result(replies["process.spawn"], "process.spawn").GetProperty("processId").GetString() });
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }
}
