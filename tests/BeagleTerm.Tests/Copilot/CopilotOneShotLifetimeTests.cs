using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Copilot;

/// <summary>
/// A one-shot (<c>/ai</c>, <c>copilot.create {ephemeral: true}</c>) ends once its turn is over; a
/// chat panel's session lives on. The page closes a one-shot on its idle — unless it reloaded
/// mid-answer, which no daemon disconnect reports (the GUI's bridge survives a reload), so the
/// session used to run on unseen until the daemon restarted.
///
/// Drives the REAL Copilot SDK against <c>tests/playwright/fixtures/mock-copilot.js</c>, which
/// echoes a prompt and goes idle. Skips visibly without node.
/// </summary>
[Trait("Category", "Copilot")]
[Collection("ProcessEnvironment")] // sets BEAGLE_COPILOT_PATH for the handler's CLI lookup
public sealed class CopilotOneShotLifetimeTests
{
    private static string? MockCliPath()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "tests", "playwright", "fixtures", "mock-copilot.js"));
        if (!File.Exists(path)) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "node", Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            if (!p.WaitForExit(5000) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return path;
    }

    [SkippableTheory]
    [InlineData(true, false)]   // a one-shot whose agent never finishes is ended by its lifetime cap
    [InlineData(false, true)]   // a chat is never capped: it is the user's to close
    public async Task AnAgentThatNeverFinishes_EndsAOneShotAtItsCap_AndNeverAChat(bool ephemeral, bool expectAlive)
    {
        var cliPath = MockCliPath();
        Skip.If(cliPath is null, "Node or mock-copilot.js is unavailable");

        var previous = Environment.GetEnvironmentVariable("BEAGLE_COPILOT_PATH");
        Environment.SetEnvironmentVariable("BEAGLE_COPILOT_PATH", cliPath);
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients) { OneShotMaxLifetime = TimeSpan.FromSeconds(2) };
        try
        {
            var output = new MemoryStream();
            var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
            clients[client.Id] = client;
            string Wire() => Encoding.UTF8.GetString(output.ToArray());

            var sessionId = $"hang-{ephemeral}-{Guid.NewGuid():N}";
            // "[hang]": the mock answers and never goes idle — the page that asked was reloaded,
            // and nothing will ever close this session.
            var json = System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "copilot.create",
                @params = new { sessionId, initialPrompt = "[hang] explain", ephemeral } });
            var request = JsonRpcProtocol.TryParseRequest(json)!;
            await handler.HandleAsync(request.Method, client, request, CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);

            var created = DateTime.UtcNow;
            var until = created + TestTimeouts.Hang;
            while (ephemeral && !Wire().Contains("\"copilot.exited\"") && DateTime.UtcNow < until)
                await Task.Delay(100);
            if (!ephemeral) await Task.Delay(5_000); // well past the cap: a chat must still be there

            if (ephemeral)
                // Ended by the cap, not by a turn: not before it. (Ending aborts the session, and the
                // mock answers an abort with an idle — so idle is no evidence either way here.)
                Assert.True(DateTime.UtcNow - created >= TimeSpan.FromSeconds(1.5), "ended before its cap");
            else
                Assert.DoesNotContain("\"copilot.idle\"", Wire()); // the agent really never finished
            Assert.Equal(expectAlive, handler.SessionStateForTest(sessionId).Live);
            Assert.Equal(!expectAlive, Wire().Contains("\"copilot.exited\""));
        }
        finally
        {
            await handler.DisposeAsync();
            Environment.SetEnvironmentVariable("BEAGLE_COPILOT_PATH", previous);
        }
    }

    [SkippableTheory]
    [InlineData(true, false)]   // a one-shot is gone once its turn is over
    [InlineData(false, true)]   // a chat panel's session survives its turn
    public async Task AfterItsTurn_AOneShotEnds_AndAChatLivesOn(bool ephemeral, bool expectAlive)
    {
        var cliPath = MockCliPath();
        Skip.If(cliPath is null, "Node or mock-copilot.js is unavailable");

        var previous = Environment.GetEnvironmentVariable("BEAGLE_COPILOT_PATH");
        Environment.SetEnvironmentVariable("BEAGLE_COPILOT_PATH", cliPath);
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new CopilotRpcHandler(clients);
        try
        {
            var output = new MemoryStream();
            var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
            clients[client.Id] = client;

            var sessionId = $"oneshot-{ephemeral}-{Guid.NewGuid():N}";
            var json = System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "copilot.create", @params = new { sessionId, initialPrompt = "hello", ephemeral } });
            var request = JsonRpcProtocol.TryParseRequest(json)!;
            await handler.HandleAsync(request.Method, client, request, CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);

            string Wire() => Encoding.UTF8.GetString(output.ToArray());

            // The turn: the mock answers and goes idle.
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (!Wire().Contains("\"copilot.idle\"") && DateTime.UtcNow < deadline) await Task.Delay(100);
            Assert.Contains("\"copilot.idle\"", Wire());

            // After it: a one-shot is ended (exited notification, no live handle); a chat is not.
            var settle = DateTime.UtcNow + TestTimeouts.Hang;
            // The live handle goes first and the exit notice after the SDK session is disposed: wait for both.
            while (ephemeral && (handler.SessionStateForTest(sessionId).Live || !Wire().Contains("\"copilot.exited\"")) && DateTime.UtcNow < settle)
                await Task.Delay(100);
            if (!ephemeral) await Task.Delay(2_000); // give a wrong "end it" every chance to happen

            var state = handler.SessionStateForTest(sessionId);
            Assert.Equal(expectAlive, state.Live);
            Assert.Equal(!expectAlive, Wire().Contains("\"copilot.exited\""));
        }
        finally
        {
            await handler.DisposeAsync();
            Environment.SetEnvironmentVariable("BEAGLE_COPILOT_PATH", previous);
        }
    }
}
