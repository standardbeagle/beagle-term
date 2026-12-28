using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>
/// The smart cd in a real runspace, both modes: an existing path is never redirected, a word that names no directory
/// jumps to the frecency match and says where, and with no match the plain cd's own error stands.
///
/// <para>ps-bash's cd moves the PROCESS's working directory too (Invoke-BashCd), into this class's temp tree, which is
/// deleted on dispose: every process started afterwards in this test host would fail to start. So the class runs alone
/// (ProcessEnvironment) and puts the process directory back before it removes the tree.</para>
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class SmartCdFallbackTests : IDisposable
{
    private readonly TestTempDir _root = TestTempDir.Create("smartcd-fallbac");
    private readonly SmartCdEngine _engine;
    private readonly PowerShellHost _host;
    private readonly string _base, _localProj, _frecentProj, _elsewhere;
    private readonly string _processCwd = Environment.CurrentDirectory;

    public SmartCdFallbackTests()
    {
        _base = Directory.CreateDirectory(Path.Combine(_root.Path, "base")).FullName;
        _localProj = Directory.CreateDirectory(Path.Combine(_base, "proj")).FullName;
        _frecentProj = Directory.CreateDirectory(Path.Combine(_root.Path, "far", "proj")).FullName;
        _elsewhere = Directory.CreateDirectory(Path.Combine(_root.Path, "far", "agnt")).FullName;
        _engine = new SmartCdEngine(new FrecencyStore(null), () => Path.Combine(_root.Path, "no-bin"), home: "/nohome",
            foldersAbove: new SmartCdFoldersAbove { Limit = TestTimeouts.Hang })
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        // The record knows both "proj" (elsewhere) and "agnt": a lookup for either would succeed.
        _engine.Store.Add(_frecentProj);
        _engine.Store.Add(_frecentProj);
        _engine.Store.Add(_elsewhere);
        _host = new PowerShellHost("SmartCdFallback", noPsBashProfile: true, services:
        [
            new ServiceRegistration(SmartCdPowerShellService.VariableName,
                new SmartCdPowerShellService(() => _engine, "/nohome"), SmartCdPowerShellService.ScriptFile, "smart-cd"),
        ]);
    }

    public void Dispose()
    {
        _host.Dispose();
        _engine.Dispose();
        Environment.CurrentDirectory = _processCwd;
        _root.Dispose();
    }

    private async Task<(List<string> Output, List<string> Errors)> RunAsync(string command, bool bash)
    {
        // As the daemon runs a bash-mode line (SmRpcHandler): transpiled when ps-bash takes it, else as typed — a lone
        // cd / z / zi is not transpiled, so it reaches the same functions in both modes.
        var effective = bash ? PowerShellHost.TranspileBashStatic(command) ?? command : command;
        var output = new List<string>();
        var errors = new List<string>();
        await _host.ExecuteAsync(effective, o => output.Add(o.Content), obj => output.Add(obj.DisplayName), errors.Add)
            .WaitAsync(TestTimeouts.Hang);
        return (output, errors);
    }

    private Task SetLocation(string path) => RunAsync($"Set-Location -LiteralPath '{path}'", bash: false);

    private string Here() => Path.TrimEndingDirectorySeparator(_host.GetCurrentDirectory());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExistingPath_IsNeverRedirected(bool bash)
    {
        await SetLocation(_base);
        var (_, errors) = await RunAsync("cd proj", bash);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(_localProj, Here());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWordThatIsNoDirectory_JumpsToTheBestMatch_AndSaysWhere(bool bash)
    {
        await SetLocation(_base);
        var (output, errors) = await RunAsync("cd agnt", bash);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(_elsewhere, Here());
        Assert.Contains(output, o => o.Contains("→") && o.Contains(_elsewhere));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Z_IsTheSameLookup(bool bash)
    {
        await SetLocation(_base);
        var (_, errors) = await RunAsync("z agnt", bash);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(_elsewhere, Here());
    }

    /// <summary>
    /// The reported case: from ~/work/core/dev-setup, <c>cd personal</c> and <c>z personal</c> mean ~/work/personal, a
    /// plain folder of projects nobody has visited yet: neither a project nor in the record, so only the folders above
    /// the current one can name it.
    /// </summary>
    [Theory]
    [InlineData("cd", false)]
    [InlineData("cd", true)]
    [InlineData("z", false)]
    [InlineData("z", true)]
    public async Task AFolderBesideAnAncestor_IsGoneTo_WithoutAVisit(string command, bool bash)
    {
        var from = Directory.CreateDirectory(Path.Combine(_root.Path, "work", "core", "dev-setup")).FullName;
        var personal = Directory.CreateDirectory(Path.Combine(_root.Path, "work", "personal")).FullName;
        await SetLocation(from);
        var (output, errors) = await RunAsync($"{command} personal", bash);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(personal, Here());
        Assert.Contains(output, o => o.Contains("→") && o.Contains(personal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoMatch_GivesThePlainCdError_AndStaysPut(bool bash)
    {
        await SetLocation(_base);
        var (_, errors) = await RunAsync("cd nothing-like-this", bash);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains("nothing-like-this"));
        Assert.Equal(_base, Here());
    }

    /// <summary>
    /// A cd smart cd cannot resolve fails as bash's cd does, with status 1: the daemon reads a bash-mode command's ✓/✗
    /// from $LASTEXITCODE (BashExitStatus), and neither plain cd set it, so `cd /missing` showed a green tick and the
    /// command bar's "cd failed: still in …" never fired. A jump and a cd that moves leave a success.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedCd_SetsStatusOne_AJumpAndAMoveDoNot(bool bash)
    {
        await SetLocation(_base);
        _host.SetVariable("LASTEXITCODE", 0);
        await RunAsync("cd nothing-like-this", bash);
        Assert.Equal(1, Convert.ToInt32(_host.GetVariable("LASTEXITCODE")));
        Assert.Equal(_base, Here());

        _host.SetVariable("LASTEXITCODE", 0);
        await RunAsync("cd ../no/such/story", bash);
        Assert.Equal(1, Convert.ToInt32(_host.GetVariable("LASTEXITCODE")));
        Assert.Equal(_base, Here());

        _host.SetVariable("LASTEXITCODE", 0);
        await RunAsync("cd agnt", bash);
        Assert.Equal(0, Convert.ToInt32(_host.GetVariable("LASTEXITCODE")));
        Assert.Equal(_elsewhere, Here());

        _host.SetVariable("LASTEXITCODE", 0);
        await RunAsync($"cd '{_base}'", bash);
        Assert.Equal(0, Convert.ToInt32(_host.GetVariable("LASTEXITCODE")));
        Assert.Equal(_base, Here());
    }

    [Fact]
    public async Task Off_IsThePlainCd()
    {
        _engine.Mode = SmartCdMode.Off;
        try
        {
            await SetLocation(_base);
            var (_, errors) = await RunAsync("cd agnt", bash: false);
            Assert.NotEmpty(errors);
            Assert.Equal(_base, Here());
        }
        finally { _engine.Mode = SmartCdMode.On; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Options_AreThePlainCdsOwn(bool bash)
    {
        await SetLocation(_root.Path);
        await RunAsync("cd base", bash);
        Assert.Equal(_base, Here());
        var (_, errors) = await RunAsync("cd -", bash);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(Path.TrimEndingDirectorySeparator(_root.Path), Here());
    }

    [Fact]
    public async Task Cd_IsTheSmartCd_InFrontOfPsBashsOwn()
    {
        var (output, _) = await RunAsync("(Get-Command cd).ResolvedCommand.Name; $global:__BeagleCdPlain.Name", bash: false);
        Assert.Equal("Invoke-BeagleCdAlias", output[0]);
        Assert.Equal(_host.PsBashModuleLoaded ? "Invoke-BashCd" : "Set-Location", output[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossHost_ADirectoryOnAnotherHost_IsHandedToTheWindow_AndStaysPut(bool bash)
    {
        _engine.OtherHosts = (_, _) => Task.FromResult<IReadOnlyList<SmartCdRemoteHost>>([new SmartCdRemoteHost(
            "me@devbox:22", "workspace", "workspace://me@devbox", "devbox",
            [(new BeagleTerm.SessionServer.Projects.ProjectEntry("origin:x/remote-only", "git", "remote-only", null, null, null,
                [new BeagleTerm.SessionServer.Projects.ProjectCheckout("/home/me/remote-only", null, null, false, false, DateTime.UtcNow)],
                DateTime.UtcNow, DateTime.UtcNow, false), new Dictionary<string, double>())],
            [])]);
        await SetLocation(_base);
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        var command = bash ? PowerShellHost.TranspileBashStatic("cd remote-only") ?? "cd remote-only" : "cd remote-only";
        await _host.ExecuteAsync(command, _ => { }, objects.Add, errors.Add).WaitAsync(TestTimeouts.Hang);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var jump = Assert.Single(objects, o => o.TypeName == "BeagleTerm.SmartCdJump");
        Assert.Equal("me@devbox:22", jump.Properties["Host"]?.ToString());
        Assert.Equal("workspace", jump.Properties["HostKind"]?.ToString());
        Assert.Equal("/home/me/remote-only", jump.Properties["Path"]?.ToString());
        Assert.Equal(_base, Here());
    }
}
