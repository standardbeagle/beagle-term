using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every terminal starts Claude Code on its fullscreen renderer (CLAUDE_CODE_NO_FLICKER=1) unless
/// BEAGLE_CLAUDE_TUI or the window's setting says classic or off, and never over a renderer variable
/// the user's environment or session already holds.
/// </summary>
public sealed class ClaudeRendererEnvironmentTests
{
    private const string NoFlicker = ClaudeRendererEnvironment.NoFlickerVar;
    private const string Setting = ClaudeRendererEnvironment.SettingVar;

    [Fact]
    public void ByDefault_ClaudeGetsItsFullscreenRenderer()
    {
        var env = new Dictionary<string, string>();
        ClaudeRendererEnvironment.Apply(env, overlay: null);
        Assert.Equal("1", env[NoFlicker]);
    }

    [Theory]
    [InlineData("fullscreen", "1")]
    [InlineData(" Fullscreen ", "1")]
    [InlineData("classic", "0")]
    [InlineData("default", "0")]
    public void TheSettingPicksTheRenderer(string setting, string expected)
    {
        var env = new Dictionary<string, string> { [Setting] = setting };
        ClaudeRendererEnvironment.Apply(env, null);
        Assert.Equal(expected, env[NoFlicker]);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("something-else")]
    public void OffOrUnknown_LeavesClaudeToItsOwnSettings(string setting)
    {
        var env = new Dictionary<string, string> { [Setting] = setting };
        ClaudeRendererEnvironment.Apply(env, null);
        Assert.False(env.ContainsKey(NoFlicker));
    }

    [Theory]
    [InlineData(ClaudeRendererEnvironment.NoFlickerVar, "0")]
    [InlineData(ClaudeRendererEnvironment.DisableAltScreenVar, "1")]
    public void ARendererVariableTheUserAlreadyHas_Wins(string var, string value)
    {
        var env = new Dictionary<string, string> { [var] = value };
        ClaudeRendererEnvironment.Apply(env, null);
        Assert.Equal(value, env[var]);
        if (var != NoFlicker) Assert.False(env.ContainsKey(NoFlicker));
    }

    [Fact]
    public void ASessionThatUnsetTheVariable_Wins()
    {
        var env = new Dictionary<string, string>();
        ClaudeRendererEnvironment.Apply(env, new Dictionary<string, string?> { [NoFlicker] = null });
        Assert.False(env.ContainsKey(NoFlicker));
    }

    [Fact]
    public void ASessionsOwnSetting_IsHonoured()
    {
        var env = PtyEnvironment.Build(80, 24,
            overlay: new Dictionary<string, string?> { [Setting] = "classic" },
            parent: new System.Collections.Hashtable { ["PATH"] = "/usr/bin" });
        Assert.Equal("0", env[NoFlicker]);
    }

    [Fact]
    public void EveryTerminalGetsIt_ThroughTheSharedBuilder()
    {
        var env = PtyEnvironment.Build(80, 24, overlay: null,
            parent: new System.Collections.Hashtable { ["PATH"] = "/usr/bin" });
        Assert.Equal("1", env[NoFlicker]);

        var inherited = PtyEnvironment.Build(80, 24, overlay: null,
            parent: new System.Collections.Hashtable { ["PATH"] = "/usr/bin", [NoFlicker] = "0" });
        Assert.Equal("0", inherited[NoFlicker]);
    }

    [Theory]
    [InlineData("fullscreen", "1")]
    [InlineData("classic", "0")]
    public void TheWindowsSetting_PicksTheRenderer(string windowSetting, string expected)
    {
        var env = new Dictionary<string, string>();
        ClaudeRendererEnvironment.Apply(env, null, windowSetting);
        Assert.Equal(expected, env[NoFlicker]);
    }

    [Fact]
    public void TheWindowsSettingOff_SetsNothing()
    {
        var env = new Dictionary<string, string>();
        ClaudeRendererEnvironment.Apply(env, null, "off");
        Assert.False(env.ContainsKey(NoFlicker));
    }

    [Fact]
    public void BeagleClaudeTuiInTheEnvironment_OutranksTheWindowsSetting()
    {
        var env = new Dictionary<string, string> { [Setting] = "fullscreen" };
        ClaudeRendererEnvironment.Apply(env, null, windowSetting: "classic");
        Assert.Equal("1", env[NoFlicker]);
    }

    [Fact]
    public void TheUsersOwnRendererVariable_OutranksTheWindowsSetting()
    {
        var env = new Dictionary<string, string> { [ClaudeRendererEnvironment.DisableAltScreenVar] = "1" };
        ClaudeRendererEnvironment.Apply(env, null, windowSetting: "fullscreen");
        Assert.False(env.ContainsKey(NoFlicker));
    }

    [Fact]
    public void TheSharedBuilder_CarriesTheWindowsSetting()
    {
        var env = PtyEnvironment.Build(80, 24, overlay: null,
            parent: new System.Collections.Hashtable { ["PATH"] = "/usr/bin" }, claudeTui: "classic");
        Assert.Equal("0", env[NoFlicker]);
    }
}
