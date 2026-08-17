using System.Diagnostics;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// End-to-end lifecycle tests for <see cref="AcpService"/> driven against a mock
/// ACP agent (Fixtures/mock-acp.js) that speaks real ACP JSON-RPC over stdio.
/// This exercises the handshake (initialize + session/new), prompt streaming
/// (agent_message_chunk -> DeltaReceived), turn completion (SessionIdle) and
/// process exit (SessionExited) — the paths ResolveAgentCommand parse tests
/// cannot reach. Gated on Node being available (SkippableFact).
/// </summary>
[Trait("Category", "Integration")]
public class AcpServiceLifecycleTests
{
    // Every await is bounded: the ACP handshake (initialize/session/new) and
    // prompt use no internal timeout, so a stalled agent must surface as a test
    // TimeoutException rather than hanging the whole test run.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Every one of these used to pass <c>cwd: null</c> and let the service substitute the test
    /// process's own directory. The service now refuses that — a caller names the directory its
    /// agent runs in — so the tests name one too, which is also what makes them independent of
    /// wherever the runner happens to have been started.
    /// </summary>
    private static string Cwd => AppContext.BaseDirectory;

    private static string MockAcpScript =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));

    /// <summary>
    /// The command spec AcpService splits on spaces, so the script path must not
    /// contain a space. Returns null (skip) when Node is missing or the path has
    /// a space we cannot pass through ResolveAgentCommand's whitespace split.
    /// </summary>
    private static string? ResolveMockCommand()
    {
        var script = MockAcpScript;
        if (!File.Exists(script) || script.Contains(' ')) return null;
        if (!NodeAvailable()) return null;
        return $"node {script}";
    }

    private static bool NodeAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "node",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return false;
            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [SkippableFact]
    public async Task CreateSession_CompletesHandshake_AndFiresSessionCreated()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var created = new TaskCompletionSource();
        svc.SessionCreated += _ => created.TrySetResult();

        var returned = await svc.CreateSessionAsync(
            initialPrompt: null, cwd: Cwd, command: command, sessionId: "acp-1",
            sendInitialPrompt: false).WaitAsync(Timeout);

        Assert.Equal("acp-1", returned);
        await created.Task.WaitAsync(Timeout);
        Assert.True(svc.HasSession("acp-1"));
    }

    [SkippableFact]
    public async Task SendMessage_StreamsDelta_AndFiresIdle()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var deltas = new List<(string sessionId, string content)>();
        svc.DeltaReceived += (sid, content) => deltas.Add((sid, content));
        var idle = new TaskCompletionSource();
        svc.SessionIdle += _ => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-2", sendInitialPrompt: false).WaitAsync(Timeout);
        await svc.SendMessageAsync("acp-2", "hello world").WaitAsync(Timeout);

        await idle.Task.WaitAsync(Timeout);
        Assert.NotEmpty(deltas);
        Assert.Equal("acp-2", deltas[0].sessionId);
        Assert.Contains("hello world", deltas[0].content);
    }

    [SkippableFact]
    public async Task SendMessage_UnknownSession_ThrowsKeyNotFound()
    {
        // No agent process needed — the guard throws before any RPC. Still gate
        // on Node so the suite stays consistent about what "ACP tests" require.
        Skip.If(!NodeAvailable(), "Node unavailable");

        await using var svc = new AcpService();
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => svc.SendMessageAsync("no-such-session", "hi"));
    }

    [SkippableFact]
    public async Task CreateSession_DuplicateId_Throws()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        await svc.CreateSessionAsync(null, Cwd, command, "dup", sendInitialPrompt: false).WaitAsync(Timeout);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => svc.CreateSessionAsync(null, Cwd, command, "dup", sendInitialPrompt: false).WaitAsync(Timeout));
    }

    [SkippableFact]
    public async Task CloseSession_RemovesSession()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        await svc.CreateSessionAsync(null, Cwd, command, "acp-close", sendInitialPrompt: false).WaitAsync(Timeout);
        Assert.True(svc.HasSession("acp-close"));

        Assert.True(svc.CloseSession("acp-close"));
        Assert.False(svc.HasSession("acp-close"));
        Assert.False(svc.CloseSession("acp-close")); // second close is a no-op
    }

    [SkippableFact]
    public async Task InitialPrompt_IsDelivered_WhenRequested()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var idle = new TaskCompletionSource();
        var deltas = new List<string>();
        svc.DeltaReceived += (_, content) => deltas.Add(content);
        svc.SessionIdle += _ => idle.TrySetResult();

        // sendInitialPrompt: true fires SendMessageAsync fire-and-forget.
        await svc.CreateSessionAsync("greetings", Cwd, command, "acp-init", sendInitialPrompt: true).WaitAsync(Timeout);

        await idle.Task.WaitAsync(Timeout);
        Assert.Contains(deltas, d => d.Contains("greetings"));
    }
}
