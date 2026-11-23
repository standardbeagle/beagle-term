using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal names the shipped agent plugin in CLAUDE_CODE_PLUGIN_DIRS when the payload carries
/// both beaglectl and the plugin — appended to the user's own entries, once — and not at all
/// without either, when the session opted out, or when the session set or unset the variable itself.
/// </summary>
public sealed class AgentPluginEnvironmentTests : IDisposable
{
    private const string Var = AgentPluginEnvironment.ClaudePluginDirsVar;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-agentplugin-" + Guid.NewGuid().ToString("N"));
    private string Plugin => AgentPluginEnvironment.PluginDirectory(_dir);
    private static string Sep => Path.PathSeparator.ToString();

    public AgentPluginEnvironmentTests()
    {
        Directory.CreateDirectory(Path.Combine(Plugin, ".claude-plugin"));
        File.WriteAllText(Path.Combine(Plugin, ".claude-plugin", "plugin.json"), "{\"name\":\"beagleterm\"}");
        File.WriteAllText(Path.Combine(_dir, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"), "");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void WithBeaglectlAndThePlugin_ThePluginIsNamed()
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
    public void WithoutBeaglectl_NothingIsSet()
    {
        File.Delete(Path.Combine(_dir, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"));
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
}
