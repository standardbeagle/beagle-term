using System.Collections.Concurrent;
using GitHub.Copilot.SDK;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Copilot;

/// <summary>
/// Drives the REAL GitHub Copilot SDK against <c>tests/playwright/fixtures/mock-copilot.js</c> —
/// the wire-protocol proof for the mock. The SDK spawns the CLI with <c>--stdio</c> (its
/// default transport, and the only one BeagleTerm ever uses), verifies the protocol version
/// over <c>ping</c>, and speaks LSP-framed JSON-RPC on the child's stdin/stdout; if any of that
/// drifts (an SDK bump changing the handshake, a mock bug), this fails here with the SDK's own
/// error instead of as an E2E chat that silently never answers.
///
/// Skips visibly when node is unavailable (testing rule: infra tests never silently pass).
/// </summary>
[Trait("Category", "Copilot")]
public class MockCopilotCliTests
{
    /// <summary>The mock's path, or null when it (or node) is unavailable.</summary>
    private static string? MockCliPath()
    {
        // BaseDirectory = tests/BeagleTerm.Tests/bin/Debug/net10.0 → repo root is five up.
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "tests", "playwright", "fixtures", "mock-copilot.js"));
        if (!File.Exists(path)) return null;

        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "node",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(5000);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }

        return path;
    }

    [SkippableFact]
    public async Task RealSdkAgainstMock_CreatesSession_StreamsEcho_AndGoesIdle()
    {
        var cliPath = MockCliPath();
        Skip.If(cliPath is null, "Node or mock-copilot.js is unavailable");

        await using var client = new CopilotClient(new CopilotClientOptions { CliPath = cliPath });
        await client.StartAsync();

        var deltas = new ConcurrentQueue<string>();
        var idle = new TaskCompletionSource();

        var session = await client.CreateSessionAsync(new SessionConfig
        {
            Model = "mock-copilot-model",
            Streaming = true,
            OnPermissionRequest = (_, _) =>
                Task.FromResult(new PermissionRequestResult { Kind = PermissionRequestResultKind.Approved }),
        });

        session.On(evt =>
        {
            if (evt is AssistantMessageDeltaEvent d) deltas.Enqueue(d.Data.DeltaContent ?? "");
            if (evt is SessionIdleEvent) idle.TrySetResult();
        });

        await session.SendAsync(new MessageOptions { Prompt = "wire-proof" });

        var finished = await Task.WhenAny(idle.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(finished == idle.Task, "session.idle never arrived — the event routing is broken");
        Assert.Contains(deltas, d => d.Contains("Echo: wire-proof", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task RealSdkAgainstMock_ServerScopedMethods_Answer()
    {
        var cliPath = MockCliPath();
        Skip.If(cliPath is null, "Node or mock-copilot.js is unavailable");

        await using var client = new CopilotClient(new CopilotClientOptions { CliPath = cliPath });
        await client.StartAsync();

        // The two server-scoped calls BeagleTerm's handler exposes (copilot.listModels /
        // copilot.authStatus) — a mock that only answers session methods would pass the chat
        // test and still break the model picker.
        var models = await client.ListModelsAsync();
        Assert.Contains(models, m => m.Id == "mock-copilot-model");

        var auth = await client.GetAuthStatusAsync();
        Assert.True(auth.IsAuthenticated);
    }
}
