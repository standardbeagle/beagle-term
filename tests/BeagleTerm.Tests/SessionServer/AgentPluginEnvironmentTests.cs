using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal names the shipped agent plugin in CLAUDE_CODE_PLUGIN_DIRS when the payload carries
/// both bctl and the plugin — appended to the user's own entries, once — and not at all
/// without either, when the session opted out, or when the session set or unset the variable itself.
/// The other agents get BeagleTerm's tools under the same rules, each the way it takes them for one start.
/// </summary>
public sealed class AgentPluginEnvironmentTests : IDisposable
{
    private const string Var = AgentPluginEnvironment.ClaudePluginDirsVar;
    private readonly TestTempDir _temp = TestTempDir.Create("agentplugin");
    private string _dir => _temp.File("dir");
    private string Plugin => AgentPluginEnvironment.PluginDirectory(_dir);
    private static string Sep => Path.PathSeparator.ToString();

    public AgentPluginEnvironmentTests()
    {
        Directory.CreateDirectory(Path.Combine(Plugin, ".claude-plugin"));
        File.WriteAllText(Path.Combine(Plugin, ".claude-plugin", "plugin.json"), "{\"name\":\"beagleterm\"}");
        File.WriteAllText(Path.Combine(_dir, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"), "");
    }

    public void Dispose()
    {
        _temp.Dispose();
    }

    [Fact]
    public void WithBctlAndThePlugin_ThePluginIsNamed()
    {
        var env = new Dictionary<string, string>();
        AgentPluginEnvironment.Apply(env, overlay: null, _dir);
        Assert.Equal(Plugin, env[Var]);
    }

    [Fact]
    public void TheUsersOwnEntriesStayFirst_AndASecondApplyAddsNothing()
    {
        var env = new Dictionary<string, string> { [Var] = "/home/me/plugins/mine" };
        AgentPluginEnvironment.Apply(env, null, _dir);
        AgentPluginEnvironment.Apply(env, null, _dir);
        Assert.Equal("/home/me/plugins/mine" + Sep + Plugin, env[Var]);
    }

    [Fact]
    public void WithoutBctl_NothingIsSet()
    {
        File.Delete(Path.Combine(_dir, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"));
        var env = new Dictionary<string, string>();
        AgentPluginEnvironment.Apply(env, null, _dir);
        Assert.False(env.ContainsKey(Var));
    }

    [Fact]
    public void WithoutThePlugin_NothingIsSet()
    {
        Directory.Delete(Path.Combine(_dir, "agent-plugin"), recursive: true);
        var env = new Dictionary<string, string>();
        AgentPluginEnvironment.Apply(env, null, _dir);
        Assert.False(env.ContainsKey(Var));
    }

    [Theory]
    [InlineData("off")]
    [InlineData(" OFF ")]
    public void OptOut_LeavesTheVariableAlone(string value)
    {
        var env = new Dictionary<string, string> { [AgentPluginEnvironment.OptOutVar] = value };
        AgentPluginEnvironment.Apply(env, null, _dir);
        Assert.False(env.ContainsKey(Var));
    }

    [Fact]
    public void ASessionThatSetOrUnsetTheVariable_Wins()
    {
        var set = new Dictionary<string, string> { [Var] = "/mine" };
        AgentPluginEnvironment.Apply(set, new Dictionary<string, string?> { [Var] = "/mine" }, _dir);
        Assert.Equal("/mine", set[Var]);

        var unset = new Dictionary<string, string>();
        AgentPluginEnvironment.Apply(unset, new Dictionary<string, string?> { [Var] = null }, _dir);
        Assert.False(unset.ContainsKey(Var));
    }

    [Fact]
    public void EveryTerminalGetsIt_ThroughTheSharedBuilder()
    {
        var env = PtyEnvironment.Build(80, 24, overlay: null,
            parent: new System.Collections.Hashtable { ["PATH"] = "/usr/bin" }, toolDir: _dir);
        Assert.Equal(Plugin, env[Var]);
    }

    private static string PathOf(Dictionary<string, string> env) => env.GetValueOrDefault("PATH") ?? "";
    private string ShimDir(string agent) => Path.GetDirectoryName(AgentPluginEnvironment.ShimPath(_dir, agent))!;

    private void WithShims()
    {
        File.WriteAllText(Path.Combine(Plugin, ".mcp.json"), "{}");
        foreach (var agent in AgentPluginEnvironment.Shimmed)
        {
            Directory.CreateDirectory(ShimDir(agent));
            File.WriteAllText(AgentPluginEnvironment.ShimPath(_dir, agent), "");
        }
    }

    private Dictionary<string, string> Applied(IReadOnlySet<string>? off = null, bool claudeOnly = false, params (string, string)[] vars)
    {
        WithShims();
        var env = new Dictionary<string, string> { ["PATH"] = "/usr/bin" };
        foreach (var (name, value) in vars) env[name] = value;
        AgentPluginEnvironment.Apply(env, null, _dir, off ?? new HashSet<string>(), claudeOnly);
        return env;
    }

    [Fact]
    public void EachAgentIsGivenTheToolsForThisStart()
    {
        var env = Applied();
        Assert.Equal(AgentPluginEnvironment.OpencodeConfig, env[AgentPluginEnvironment.OpencodeConfigVar]);
        Assert.Equal(Path.Combine(Plugin, ".mcp.json"), env[AgentPluginEnvironment.QwenDefaultsVar]);
        var path = PathOf(env).Split(Path.PathSeparator);
        Assert.Equal("/usr/bin", path[^1]); // the shims stand before the real programs
        Assert.Equal(AgentPluginEnvironment.Shimmed.Select(ShimDir).Order(), path[..^1].Order());
        Assert.Equal(AgentPluginEnvironment.Shimmed.Order(), AgentPluginEnvironment.ShimmedIn(env).Order());
    }

    [Fact]
    public void AnAgentSwitchedOff_IsGivenNothing_AndTheOthersStill()
    {
        var env = Applied(new HashSet<string> { "codex", "opencode", "qwen", "claude" });
        Assert.DoesNotContain(ShimDir("codex"), PathOf(env));
        Assert.DoesNotContain("codex", AgentPluginEnvironment.ShimmedIn(env)); // started here, it did not go past anything
        Assert.Contains(ShimDir("copilot"), PathOf(env));
        Assert.DoesNotContain(env.Keys, k => k is Var or AgentPluginEnvironment.OpencodeConfigVar or AgentPluginEnvironment.QwenDefaultsVar);
    }

    [Fact]
    public void OptOut_IsForEveryAgent()
    {
        var env = Applied(vars: (AgentPluginEnvironment.OptOutVar, "off"));
        Assert.Equal(["PATH", AgentPluginEnvironment.OptOutVar], env.Keys);
        Assert.Equal("/usr/bin", env["PATH"]);
    }

    [Fact]
    public void WhatTheUserSetForAnAgent_IsLeftAlone()
    {
        var env = Applied(vars: [(AgentPluginEnvironment.OpencodeConfigVar, "{\"theme\":\"x\"}"), (AgentPluginEnvironment.QwenDefaultsVar, "/mine.json")]);
        Assert.Equal("{\"theme\":\"x\"}", env[AgentPluginEnvironment.OpencodeConfigVar]);
        Assert.Equal("/mine.json", env[AgentPluginEnvironment.QwenDefaultsVar]);
    }

    /// <summary>Its chat offers it BeagleTerm's server; a second one, or a terminal's that the daemon was started from, would act as somebody else.</summary>
    [Fact]
    public void AnAcpAgent_GetsNoneOfIt_NorWhatTheServerInherited()
    {
        var terminal = Applied();
        var env = new Dictionary<string, string>(terminal);
        AgentPluginEnvironment.Apply(env, null, _dir, new HashSet<string>(), claudeOnly: true);
        Assert.Equal("/usr/bin", env["PATH"]);
        Assert.False(env.ContainsKey(AgentPluginEnvironment.OpencodeConfigVar));
        Assert.False(env.ContainsKey(AgentPluginEnvironment.QwenDefaultsVar));
        Assert.Equal(Plugin, env[Var]);

        var launch = AcpAgentEnvironment.Build(new("chat", "/work", "opencode", BeagleTerm.Acp.AcpAgentRegistry.Find("opencode")), _dir,
            new System.Collections.Hashtable(terminal)).Process!;
        Assert.DoesNotContain(AgentPluginEnvironment.ShimDirName, launch["PATH"]);
        Assert.DoesNotContain(AgentPluginEnvironment.OpencodeConfigVar, launch.Keys);
    }

    /// <summary>A shim with no program behind it must not stand in for "not installed", nor for what the shell's own PATH has.</summary>
    [Fact]
    public void ASpawnFindsTheShim_OnlyWithItsAgentBehindIt()
    {
        var env = Applied();
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        env["PATH"] = PathOf(env) + Path.PathSeparator + bin;
        var name = "pi-" + Guid.NewGuid().ToString("N"); // an agent no machine has
        var shim = Path.Combine(_dir, AgentPluginEnvironment.ShimDirName, name, OperatingSystem.IsWindows() ? name + ".exe" : name);
        Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
        MakeExecutable(shim);
        env["PATH"] = Path.GetDirectoryName(shim) + Path.PathSeparator + env["PATH"];
        Assert.Equal(name, SpawnCommandResolver.Resolve(name, env));
        MakeExecutable(Path.Combine(bin, Path.GetFileName(shim)));
        // Windows: the resolver adds the extension as PATHEXT writes it, often in capitals.
        Assert.Equal(shim, SpawnCommandResolver.Resolve(name, env), ignoreCase: OperatingSystem.IsWindows());
    }

    private static void MakeExecutable(string file)
    {
        File.WriteAllText(file, "");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void ATerminalStartedFromATerminal_NamesEachShimOnce()
    {
        var env = Applied();
        var first = env["PATH"];
        AgentPluginEnvironment.Apply(env, null, _dir, new HashSet<string>());
        Assert.Equal(first, env["PATH"]);
    }

    [Theory]
    [InlineData("codex", "codex", true)]
    [InlineData("codex", "codex -c mcp_servers.beagleterm.command='/opt/bctl'", false)]
    [InlineData("copilot", "node /usr/bin/copilot --additional-mcp-config @/opt/agent-plugin/beagleterm/.mcp.json", false)]
    [InlineData("codex", "", false)]   // arguments nobody could read are no evidence
    [InlineData("goose", "goose", false)] // takes the tools only for a session, so its bare start says nothing
    public void AnAgentWentPastItsShim_WhenItsArgumentsLackTheTools(string agent, string args, bool past) =>
        Assert.Equal(past, AgentPluginEnvironment.WentPastShim(agent, args.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    /// <summary>The names are in four places that no compiler joins.</summary>
    [Fact]
    public void ThePackagesBuildAShimForExactlyTheseAgents()
    {
        var at = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(at.FullName, "BeagleTerm.sln"))) at = at.Parent ?? throw new DirectoryNotFoundException("no checkout above the tests");
        var root = at.FullName;
        foreach (var file in new[] { "scripts/build.sh", "scripts/publish-windows.ps1", "scripts/verify-package.ps1", "src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj", "tools/bctl/cmd/agentshim/main.go" })
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            Assert.All(AgentPluginEnvironment.Shimmed, agent => Assert.Matches($@"\b{agent}\b", text));
        }
    }
}
