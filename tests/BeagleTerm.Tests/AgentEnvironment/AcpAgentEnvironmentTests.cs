using System.Collections;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Utilities;
using Xunit;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes that namespace. These are pure logic tests
// of what an ACP agent is launched with (design D7), and must run on every change.
namespace BeagleTerm.Tests.AgentEnvironment;

/// <summary>
/// What an ACP agent is given at launch (D7): the terminal environment without <c>auto</c> secrets, an
/// identity of its own whose token resolves to the chat and is revoked with it, and <c>beaglectl mcp</c>
/// in <c>mcpServers</c> carrying that identity.
/// </summary>
public sealed class AcpAgentEnvironmentTests : IDisposable
{
    private readonly string _toolDir = Directory.CreateTempSubdirectory("acp-env-tools-").FullName;
    private readonly string _noTools = Directory.CreateTempSubdirectory("acp-env-empty-").FullName;
    private readonly AgentChatIdentities _identities = new();

    public void Dispose()
    {
        try { Directory.Delete(_toolDir, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_noTools, recursive: true); } catch (IOException) { }
    }

    private string WithBeaglectl()
    {
        File.WriteAllText(Path.Combine(_toolDir, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"), "");
        return _toolDir;
    }

    private static Hashtable Parent(params (string Name, string Value)[] vars)
    {
        var parent = new Hashtable { ["PATH"] = OperatingSystem.IsWindows() ? @"C:\Windows" : "/usr/bin", ["HOME"] = "/home/u" };
        foreach (var (name, value) in vars) parent[name] = value;
        return parent;
    }

    private static AcpLaunchRequest Request(string sessionId = "chat-1", string command = "opencode") =>
        new(sessionId, "/work/project", command, AcpAgentRegistry.Find(command));

    private AcpLaunchEnvironment Build(AcpLaunchRequest? request = null, string? toolDir = null, Hashtable? parent = null,
        SecretLeaseCache? secrets = null) =>
        AcpAgentEnvironment.Build(request ?? Request(), _identities, toolDir ?? _noTools, parent ?? Parent(),
            new NoRefresh(), secrets ?? new SecretLeaseCache());

    private sealed class NoRefresh : IEnvironmentRefresh
    {
        public IReadOnlyDictionary<string, string?> Changes() => new Dictionary<string, string?>();
    }

    // ---- the merge -------------------------------------------------------------------------------

    [Fact]
    public void Merge_IsProcessThenRegistryThenIdentity()
    {
        var inherited = new Dictionary<string, string?> { ["DAEMON_ONLY"] = "inherited", ["SHARED"] = "inherited" };
        var process = new Dictionary<string, string> { ["SHARED"] = "process", ["REG"] = "process", ["BEAGLE_PROCESS_TOKEN"] = "process" };
        var registry = new Dictionary<string, string> { ["REG"] = "registry", ["BEAGLE_PROCESS_TOKEN"] = "registry" };
        var identity = new Dictionary<string, string> { ["BEAGLE_PROCESS_TOKEN"] = "identity" };

        var env = AcpConnection.ComposeEnvironment(inherited, process, AcpLaunchEnvironment.Overlay(registry, identity));

        // The host's environment REPLACES what the daemon inherited, it is not laid over it.
        Assert.False(env.ContainsKey("DAEMON_ONLY"));
        Assert.Equal("process", env["SHARED"]);
        Assert.Equal("registry", env["REG"]);
        // Nothing inherited or named by the registry shadows who the agent is.
        Assert.Equal("identity", env["BEAGLE_PROCESS_TOKEN"]);
        // An agent such as claude-code-acp can still start from inside Claude Code.
        Assert.Equal("", env["CLAUDECODE"]);
        Assert.Equal("", env["CLAUDE_CODE_ENTRYPOINT"]);
    }

    [Fact]
    public void Merge_WithNoHostEnvironment_KeepsWhatTheProcessInherited()
    {
        var inherited = new Dictionary<string, string?> { ["DAEMON_ONLY"] = "inherited", ["CLAUDECODE"] = "1" };
        var env = AcpConnection.ComposeEnvironment(inherited, process: null,
            AcpLaunchEnvironment.Overlay(new Dictionary<string, string> { ["REG"] = "registry" }, identity: null));

        Assert.Equal("inherited", env["DAEMON_ONLY"]);
        Assert.Equal("registry", env["REG"]);
        Assert.Equal("", env["CLAUDECODE"]);
    }

    // ---- the terminal environment, without auto secrets --------------------------------------------

    [Fact]
    public void Build_GivesTheTerminalEnvironment_WithoutAutoSecrets()
    {
        var secrets = new SecretLeaseCache();
        secrets.Lease([new SecretLease("DEV_KEY", [], "auto-canary-value", SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: true);
        var tools = WithBeaglectl();

        var launch = Build(toolDir: tools, parent: Parent(("USER_VAR", "kept")), secrets: secrets);
        var env = launch.Process!;

        Assert.Equal("kept", env["USER_VAR"]);
        Assert.DoesNotContain("DEV_KEY", env.Keys);
        Assert.DoesNotContain(env.Values, v => v.Contains("auto-canary-value"));
        // The terminal environment: the daemon's tools on PATH, as a terminal finds them.
        var path = env.First(kv => string.Equals(kv.Key, "PATH", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.EndsWith(tools, path);

        // Control: the same cache DOES reach a terminal, so the absence above is the agent rule, not an empty cache.
        var terminal = PtyEnvironment.Build(80, 24, parent: Parent(), toolDir: tools, secrets: secrets, refresh: new NoRefresh());
        Assert.Equal("auto-canary-value", terminal["DEV_KEY"]);
        launch.ReleaseOnce();
    }

    // ---- the identity ---------------------------------------------------------------------------------

    [Fact]
    public void Build_IssuesATokenThatProvesTheChat_AndReleaseRevokesIt()
    {
        var launch = Build();
        var processId = launch.Identity[SessionManagerInstance.ProcessIdEnvVar];
        var token = launch.Identity[ProcessTokens.EnvVar];

        Assert.Equal(processId, ProcessTokens.ProcessOf(token));
        Assert.True(_identities.IsLive(processId));
        var who = _identities.Describe(processId);
        Assert.NotNull(who);
        Assert.Equal("opencode chat", who!.Value.Name);
        Assert.Equal("opencode", who.Value.Agent);
        Assert.Equal("/work/project", who.Value.LaunchCwd);
        Assert.Equal(processId, _identities.OfSession("chat-1")?.ProcessId);

        launch.ReleaseOnce();

        Assert.Null(ProcessTokens.ProcessOf(token));
        Assert.False(ProcessTokens.IsIssued(processId));
        Assert.False(_identities.IsLive(processId));
        Assert.Null(_identities.Describe(processId));
        Assert.Null(_identities.OfSession("chat-1"));
    }

    [Fact]
    public void Build_MintsItsOwnId_SoAChatNamedAfterATerminalCannotTakeItsToken()
    {
        // A client chooses the chat's id. Had the identity been keyed by it, a chat named after a terminal's
        // process id would have been handed that terminal's token (Issue is idempotent per id).
        var terminalId = Guid.NewGuid().ToString("N");
        var terminalToken = ProcessTokens.Issue(terminalId);
        try
        {
            var launch = Build(Request(sessionId: terminalId));
            var processId = launch.Identity[SessionManagerInstance.ProcessIdEnvVar];

            Assert.StartsWith(AgentChatIdentities.IdPrefix, processId);
            Assert.NotEqual(terminalId, processId);
            Assert.NotEqual(terminalToken, launch.Identity[ProcessTokens.EnvVar]);
            launch.ReleaseOnce();
            // Releasing the chat leaves the terminal's identity alone.
            Assert.Equal(terminalId, ProcessTokens.ProcessOf(terminalToken));
        }
        finally { ProcessTokens.Revoke(terminalId); }
    }

    [Fact]
    public void Build_IdentityIsLaidOverTheProcessEnvironment_NotInheritedFromIt()
    {
        // A daemon started from inside a terminal inherits that terminal's identity; the agent must not.
        var launch = Build(parent: Parent(("BEAGLE_PROCESS_TOKEN", "inherited-token"), ("BEAGLE_PROCESS_ID", "inherited-id")));
        var env = AcpConnection.ComposeEnvironment([], launch.Process, AcpLaunchEnvironment.Overlay(null, launch.Identity));

        Assert.Equal(launch.Identity[ProcessTokens.EnvVar], env[ProcessTokens.EnvVar]);
        Assert.Equal(launch.Identity[SessionManagerInstance.ProcessIdEnvVar], env[SessionManagerInstance.ProcessIdEnvVar]);
        launch.ReleaseOnce();
    }

    [Fact]
    public void Release_RunsOnce()
    {
        var calls = 0;
        var launch = new AcpLaunchEnvironment { Release = () => calls++ };
        launch.ReleaseOnce();
        launch.ReleaseOnce();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Redact_MasksTheLiveTokenTheAgentPrints()
    {
        var launch = Build();
        var token = launch.Identity[ProcessTokens.EnvVar];
        var line = "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"text\":\"BEAGLE_PROCESS_TOKEN=" + token + "\"}}";

        var redacted = launch.Redact!(line);

        Assert.DoesNotContain(token, redacted);
        Assert.Contains(ProcessTokens.Placeholder, redacted);
        // Still a JSON line: the placeholder needs no escaping.
        using var _ = JsonDocument.Parse(redacted);
        launch.ReleaseOnce();
    }

    // ---- beaglectl mcp -----------------------------------------------------------------------------

    [Fact]
    public void McpEntry_IsBeaglectlMcp_WithTheIdentityInItsEnv()
    {
        var tools = WithBeaglectl();
        var launch = Build(toolDir: tools);

        var server = Assert.Single(launch.McpServers);
        Assert.Equal("beagleterm", server.Name);
        Assert.Equal(Path.Combine(tools, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"), server.Command);
        Assert.Equal(new[] { "mcp" }, server.Args);
        Assert.Equal(launch.Identity[ProcessTokens.EnvVar], server.Env[ProcessTokens.EnvVar]);
        Assert.Equal(launch.Identity[SessionManagerInstance.ProcessIdEnvVar], server.Env[SessionManagerInstance.ProcessIdEnvVar]);

        // ACP's McpServerStdio: env is an array of {name, value}.
        var wire = JsonSerializer.SerializeToElement(Assert.Single(AcpService.McpServersWire(launch)));
        Assert.Equal("beagleterm", wire.GetProperty("name").GetString());
        Assert.Equal(server.Command, wire.GetProperty("command").GetString());
        Assert.Equal("mcp", Assert.Single(wire.GetProperty("args").EnumerateArray()).GetString());
        var env = wire.GetProperty("env").EnumerateArray()
            .ToDictionary(e => e.GetProperty("name").GetString()!, e => e.GetProperty("value").GetString()!);
        Assert.Equal(launch.Identity[ProcessTokens.EnvVar], env[ProcessTokens.EnvVar]);
        launch.ReleaseOnce();
    }

    [Fact]
    public void McpEntry_CarriesTheDaemonSocket_WhenTheTerminalEnvironmentNamesOne()
    {
        var env = new Dictionary<string, string> { [PtyEnvironment.DaemonSocketEnvVar] = "/run/bt/sock" };
        var identity = new Dictionary<string, string> { [ProcessTokens.EnvVar] = "t" };
        var server = AcpAgentEnvironment.BeagleMcp(env, identity, WithBeaglectl(), agent: null);
        Assert.Equal("/run/bt/sock", server!.Env[PtyEnvironment.DaemonSocketEnvVar]);
    }

    [Fact]
    public void McpEntry_IsSkipped_WhenTheRegistrySaysTheAgentRegistersBeagleTermItself()
    {
        var flagged = AcpAgentRegistry.Find("opencode")! with { SkipBeagleMcp = true };
        var launch = Build(new AcpLaunchRequest("chat-flag", "/work/project", "opencode", flagged), toolDir: WithBeaglectl());

        Assert.Empty(launch.McpServers);
        Assert.Empty(AcpService.McpServersWire(launch));
        // The identity is still given: the skip is about the server, not about who the agent is.
        Assert.True(launch.Identity.ContainsKey(ProcessTokens.EnvVar));
        launch.ReleaseOnce();
    }

    [Fact]
    public void McpEntry_IsSkipped_WhenTheDaemonHasNoBeaglectl()
    {
        var launch = Build(toolDir: _noTools);
        Assert.Empty(launch.McpServers);
        launch.ReleaseOnce();
    }

    [Fact]
    public void McpEntry_IsSkipped_WhenTheAgentPluginIsSwitchedOff()
    {
        var launch = Build(toolDir: WithBeaglectl(), parent: Parent((AgentPluginEnvironment.OptOutVar, "off")));
        Assert.Empty(launch.McpServers);
        launch.ReleaseOnce();
    }

    [Fact]
    public void BuiltInAgents_AllGetBeaglectlMcp()
    {
        Assert.All(AcpAgentRegistry.Agents, a => Assert.False(a.SkipBeagleMcp));
    }

    [Fact]
    public void NoHost_SendsNoMcpServers()
    {
        Assert.Empty(AcpService.McpServersWire(null));
    }
}
