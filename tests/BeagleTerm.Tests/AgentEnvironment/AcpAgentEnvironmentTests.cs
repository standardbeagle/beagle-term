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
/// What an ACP agent is given at launch (D7): the terminal environment without <c>auto</c> secrets, and the chat's
/// identity (<see cref="AgentChatCallers"/>, minted by the MCP offer) laid over it, with a printed token masked. The
/// offer itself (<c>bctl mcp</c>, its switches) is <c>AcpMcpOfferTests</c>'; here only the registry's
/// <see cref="AcpAgentDefinition.SkipBeagleMcp"/>.
/// </summary>
public sealed class AcpAgentEnvironmentTests : IDisposable
{
    private readonly TestTempDir _toolDirTemp = TestTempDir.Create("acp-env-tools");
    private string _toolDir => _toolDirTemp.Path;
    private readonly TestTempDir _noToolsTemp = TestTempDir.Create("acp-env-empty");
    private string _noTools => _noToolsTemp.Path;
    private readonly List<string> _chats = [];

    public void Dispose()
    {
        foreach (var chat in _chats) AgentChatCallers.End(chat);
        _toolDirTemp.Dispose();
        _noToolsTemp.Dispose();
    }

    private string WithBctl()
    {
        File.WriteAllText(Path.Combine(_toolDir, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"), "");
        return _toolDir;
    }

    private static Hashtable Parent(params (string Name, string Value)[] vars)
    {
        var parent = new Hashtable { ["PATH"] = OperatingSystem.IsWindows() ? @"C:\Windows" : "/usr/bin", ["HOME"] = "/home/u" };
        foreach (var (name, value) in vars) parent[name] = value;
        return parent;
    }

    /// <summary>A chat with an identity, as the MCP offer leaves it before the launch.</summary>
    private string BegunChat(out string token)
    {
        var sessionId = "chat-" + Guid.NewGuid().ToString("N");
        _chats.Add(sessionId);
        token = AgentChatCallers.Begin(sessionId, "opencode chat", "opencode", "/work/project");
        return sessionId;
    }

    private static AcpLaunchRequest Request(string sessionId, string command = "opencode") =>
        new(sessionId, "/work/project", command, AcpAgentRegistry.Find(command));

    private AcpLaunchEnvironment Build(string sessionId, string? toolDir = null, Hashtable? parent = null,
        SecretLeaseCache? secrets = null) =>
        AcpAgentEnvironment.Build(Request(sessionId), toolDir ?? _noTools, parent ?? Parent(),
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
        // An agent started from inside Claude Code does not think it is nested in it.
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
        var tools = WithBctl();

        var launch = Build(BegunChat(out _), toolDir: tools, parent: Parent(("USER_VAR", "kept")), secrets: secrets);
        var env = launch.Process!;

        Assert.Equal("kept", env["USER_VAR"]);
        // On pipes there is no terminal to ask for a size.
        Assert.Equal("120", env["COLUMNS"]);
        Assert.Equal("40", env["LINES"]);
        Assert.DoesNotContain("DEV_KEY", env.Keys);
        Assert.DoesNotContain(env.Values, v => v.Contains("auto-canary-value"));
        // The terminal environment: the daemon's tools on PATH, as a terminal finds them.
        var path = env.First(kv => string.Equals(kv.Key, "PATH", StringComparison.OrdinalIgnoreCase)).Value;
        Assert.EndsWith(tools, path);

        // Control: the same cache DOES reach a terminal, so the absence above is the agent rule, not an empty cache.
        var terminal = PtyEnvironment.Build(80, 24, parent: Parent(), toolDir: tools, secrets: secrets, refresh: new NoRefresh());
        Assert.Equal("auto-canary-value", terminal["DEV_KEY"]);
    }

    // ---- the identity ---------------------------------------------------------------------------------

    [Fact]
    public void Build_GivesTheChatsOwnIdentity_TheOneItsToolsCarry()
    {
        var sessionId = BegunChat(out var token);

        var launch = Build(sessionId);

        Assert.Equal(AgentChatCallers.CallerIdOf(sessionId), launch.Identity[SessionManagerInstance.ProcessIdEnvVar]);
        Assert.Equal(token, launch.Identity[ProcessTokens.EnvVar]);
        Assert.Equal(AgentChatCallers.CallerIdOf(sessionId), ProcessTokens.ProcessOf(launch.Identity[ProcessTokens.EnvVar]));
    }

    [Fact]
    public void Build_ForAChatWithNoIdentity_GivesNone_AndMintsNothing()
    {
        // BeagleTerm's tools switched off: the offer minted nothing, so the agent acts as nobody, as before.
        var sessionId = "chat-" + Guid.NewGuid().ToString("N");

        var launch = Build(sessionId);

        Assert.Empty(launch.Identity);
        Assert.False(ProcessTokens.IsIssued(AgentChatCallers.CallerIdOf(sessionId)));
        Assert.False(AgentChatCallers.IsLive(AgentChatCallers.CallerIdOf(sessionId)));
    }

    [Fact]
    public void Build_AfterTheChatEnded_GivesNoIdentity()
    {
        var sessionId = BegunChat(out var token);
        AgentChatCallers.End(sessionId);

        Assert.Empty(Build(sessionId).Identity);
        Assert.Null(ProcessTokens.ProcessOf(token));
    }

    [Fact]
    public void Build_IdentityIsLaidOverTheProcessEnvironment_NotInheritedFromIt()
    {
        // A daemon started from inside a terminal inherits that terminal's identity; the agent must not.
        var launch = Build(BegunChat(out var token),
            parent: Parent(("BEAGLE_PROCESS_TOKEN", "inherited-token"), ("BEAGLE_PROCESS_ID", "inherited-id")));
        var env = AcpConnection.ComposeEnvironment([], launch.Process, AcpLaunchEnvironment.Overlay(null, launch.Identity));

        Assert.Equal(token, env[ProcessTokens.EnvVar]);
        Assert.Equal(launch.Identity[SessionManagerInstance.ProcessIdEnvVar], env[SessionManagerInstance.ProcessIdEnvVar]);
    }

    [Fact]
    public void Build_WithNoIdentity_DropsAnInheritedOne()
    {
        // A daemon started from a terminal inherits that terminal's identity; a chat with none must not act as it.
        var launch = Build("chat-" + Guid.NewGuid().ToString("N"),
            parent: Parent(("BEAGLE_PROCESS_TOKEN", "inherited-token"), ("BEAGLE_PROCESS_ID", "inherited-id")));
        var env = AcpConnection.ComposeEnvironment([], launch.Process, AcpLaunchEnvironment.Overlay(null, launch.Identity));

        Assert.False(env.ContainsKey(ProcessTokens.EnvVar));
        Assert.False(env.ContainsKey(SessionManagerInstance.ProcessIdEnvVar));
    }

    [Fact]
    public void Redact_MasksTheLiveTokenTheAgentPrints()
    {
        var launch = Build(BegunChat(out var token));
        var line = "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"text\":\"BEAGLE_PROCESS_TOKEN=" + token + "\"}}";

        var redacted = launch.Redact!(line);

        Assert.DoesNotContain(token, redacted);
        Assert.Contains(ProcessTokens.Placeholder, redacted);
        // Still a JSON line: the placeholder needs no escaping.
        using var _ = JsonDocument.Parse(redacted);
    }

    // ---- the registry's SkipBeagleMcp ----------------------------------------------------------------

    [Fact]
    public void Offer_LeavesBeagleTermOut_WhenTheRegistrySaysTheAgentRegistersItItself()
    {
        var tools = WithBctl();
        var flagged = AcpAgentRegistry.Find("opencode")! with { SkipBeagleMcp = true };
        var minted = 0;

        var offer = AcpMcpOffer.Build("acp-flag", mcp: null, () => { minted++; return "t"; }, tools, new SecretLeaseCache(),
            environment: _ => null, agent: flagged);

        Assert.DoesNotContain(offer.Servers, s => s.Name == AcpMcpOffer.BeagleTermServerName);
        Assert.Equal(0, minted);

        // Control: the same agent unflagged is offered it.
        var control = AcpMcpOffer.Build("acp-flag", mcp: null, () => "t", tools, new SecretLeaseCache(),
            environment: _ => null, agent: AcpAgentRegistry.Find("opencode"));
        Assert.Contains(control.Servers, s => s.Name == AcpMcpOffer.BeagleTermServerName);
    }

    [Fact]
    public void BuiltInAgents_AllGetBeagleTermsServer()
    {
        Assert.All(AcpAgentRegistry.Agents, a => Assert.False(a.SkipBeagleMcp));
    }
}
