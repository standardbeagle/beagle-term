using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

// Not BeagleTerm.Tests.Acp (excluded from the fast gate by namespace); Integration by category, since it
// starts a real agent process (Fixtures/mock-acp.js under node).
namespace BeagleTerm.Tests.AgentEnvironment;

/// <summary>
/// Design D7 end to end, through a real daemon and a real (mock) agent process: the agent's own environment
/// carries the same identity as the <c>bctl mcp</c> entry it was offered (<c>AcpMcpOffer</c>), a
/// <c>notice.post</c> made with that token is attributed to the chat, the token never reaches the chat or the
/// daemon log, and closing the chat (or the agent exiting) revokes it.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AcpAgentIdentityIntegrationTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private DaemonWireClient _client = null!;
    private readonly TestTempDir _toolsTemp = TestTempDir.Create("acp-identity-too");
    private string _tools => _toolsTemp.Path;
    private readonly TestTempDir _cwdTemp = TestTempDir.Create("acp-identity-cwd");
    private string _cwd => _cwdTemp.Path;

    public async Task InitializeAsync()
    {
        // A bctl for the daemon to name; the agent never runs it, it only reports what it was handed.
        File.WriteAllText(Path.Combine(_tools, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"), "");
        _server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        Handler.McpToolDirectory = _tools;
        // Not the test host's own BEAGLE_AGENT_PLUGIN: the offer is under test, not the developer's switch.
        Handler.McpEnvironment = _ => null;
        _client = await DaemonWireClient.ConnectAsync(_server);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
        _toolsTemp.Dispose();
        _cwdTemp.Dispose();
    }

    private AcpRpcHandler Handler =>
        (AcpRpcHandler)typeof(BeagleTerm.SessionServer.SessionServer)
            .GetField("_acpHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;

    [SkippableFact]
    public async Task TheAgentPostsAsItsChat_WithTheTokenItWasGiven_AndClosingTheChatRevokesIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var created = await _client.RequestAsync("acp.create", new { sessionId = "d7-chat", command, cwd = _cwd });
        Assert.False(created.TryGetProperty("error", out var createError), createError.ToString());
        var announced = await _client.WaitForNotificationAsync("acp.created");
        var processId = announced.GetProperty("params").GetProperty("processId").GetString()!;
        Assert.Equal(AgentChatCallers.CallerIdOf("d7-chat"), processId);
        var token = ProcessTokens.TokenOf(processId);
        Assert.NotNull(token);

        // What the agent says it was given.
        var env = JsonDocument.Parse(await SayAsync("/env", "ENV: ")).RootElement;
        Assert.Equal(processId, env.GetProperty("processId").GetString());
        Assert.Equal(Sha256(token!), env.GetProperty("tokenSha256").GetString());
        Assert.Equal("", env.GetProperty("claudeCode").GetString());
        var server = Assert.Single(env.GetProperty("mcpServers").EnumerateArray());
        Assert.Equal("beagleterm", server.GetProperty("name").GetString());
        Assert.Equal(Path.Combine(_tools, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"),
            server.GetProperty("command").GetString());
        Assert.Equal("mcp", Assert.Single(server.GetProperty("args").EnumerateArray()).GetString());
        Assert.Contains(ProcessTokens.EnvVar, server.GetProperty("envNames").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(processId, server.GetProperty("processId").GetString());
        Assert.Equal(Sha256(token!), server.GetProperty("tokenSha256").GetString());

        // The listed chat names its identity, so a window can tie a notice to it.
        var listed = await _client.RequestAsync("acp.list");
        Assert.Contains(listed.GetProperty("result").GetProperty("sessions").EnumerateArray(),
            s => s.GetProperty("sessionId").GetString() == "d7-chat" && s.GetProperty("processId").GetString() == processId);

        // bctl mcp's notice_post, as the agent's MCP server sends it: the token proves the chat.
        var posted = await _client.RequestAsync("notice.post", new { callerToken = token, scope = "host", title = "D7 works" });
        Assert.False(posted.TryGetProperty("error", out var postError), postError.ToString());
        var from = posted.GetProperty("result").GetProperty("notice").GetProperty("from");
        Assert.Equal(processId, from.GetProperty("processId").GetString());
        // `node mock-acp.js` is no registry agent, so the chat is named for its program.
        Assert.Equal("node chat", from.GetProperty("name").GetString());
        Assert.Equal("node", from.GetProperty("agent").GetString());

        // The agent prints its token, to stdout and to stderr: neither the chat nor the log sees it.
        var printed = await SayAsync("/printtoken", "TOKEN: ");
        Assert.DoesNotContain(token!, printed);
        Assert.Contains(ProcessTokens.Placeholder, printed);
        await WaitForLogAsync("stderr token: " + ProcessTokens.Placeholder);
        Assert.DoesNotContain(token!, ServerLog.ReadAllForTests());

        // Closing the chat ends the identity: the token acts as nobody.
        var closed = await _client.RequestAsync("acp.close", new { sessionId = "d7-chat" });
        Assert.False(closed.TryGetProperty("error", out var closeError), closeError.ToString());
        Assert.Null(ProcessTokens.ProcessOf(token));
        Assert.False(AgentChatCallers.IsLive(processId));
        var refused = await _client.RequestAsync("notice.post", new { callerToken = token, scope = "host", title = "after close" });
        Assert.Equal("no-identity", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [SkippableFact]
    public async Task AnAgentThatExits_LosesItsIdentity()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var created = await _client.RequestAsync("acp.create", new { sessionId = "d7-exit", command, cwd = _cwd });
        Assert.False(created.TryGetProperty("error", out _));
        var processId = (await _client.WaitForNotificationAsync("acp.created")).GetProperty("params").GetProperty("processId").GetString()!;
        var token = ProcessTokens.TokenOf(processId)!;
        var pid = AgentPid("d7-exit");

        using (var agent = System.Diagnostics.Process.GetProcessById(pid)) agent.Kill(entireProcessTree: true);
        var exited = (await _client.WaitForNotificationAsync("acp.exited")).GetProperty("params");
        Assert.NotEqual(0, exited.GetProperty("exitCode").GetInt32());

        Assert.Null(ProcessTokens.ProcessOf(token));
        Assert.False(AgentChatCallers.IsLive(processId));
    }

    private int AgentPid(string sessionId)
    {
        var service = Private<BeagleTerm.Acp.AcpService>(Handler, "_acp");
        var session = Private<System.Collections.IDictionary>(service, "_sessions")[sessionId]!;
        var connection = (BeagleTerm.Acp.AcpConnection)session.GetType().GetProperty("Connection")!.GetValue(session)!;
        return connection.Pid;
    }

    private static T Private<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    /// <summary>Sends a prompt and returns the text of the agent's answer after <paramref name="prefix"/>.</summary>
    private async Task<string> SayAsync(string prompt, string prefix)
    {
        var input = await _client.RequestAsync("acp.input", new { sessionId = "d7-chat", content = prompt });
        Assert.False(input.TryGetProperty("error", out var error), error.ToString());
        var delta = await _client.WaitForNotificationAsync("acp.delta",
            match: n => n.GetProperty("params").GetProperty("content").GetString()?.StartsWith(prefix, StringComparison.Ordinal) == true);
        return delta.GetProperty("params").GetProperty("content").GetString()![prefix.Length..];
    }

    private static async Task WaitForLogAsync(string text)
    {
        using var deadline = TestTimeouts.HangToken();
        while (!ServerLog.ReadAllForTests().Contains(text, StringComparison.Ordinal))
            await Task.Delay(50, deadline.Token);
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(TestTimeouts.Hang);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }
}
