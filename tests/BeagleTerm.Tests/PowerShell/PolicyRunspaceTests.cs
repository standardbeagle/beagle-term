using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Management.Automation.Security;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>PowerShell sessions follow the computer's script policy, as <c>pwsh</c> does.</summary>
public sealed class PolicyRunspaceTests : IDisposable
{
    private readonly List<string> _output = [], _errors = [], _warnings = [];

    public void Dispose() => PolicyRunspace.AskForTests.Value = null;

    private static void Policy(SystemEnforcementMode mode) => PolicyRunspace.AskForTests.Value = () => mode;

    private async Task<bool> RunAsync(PowerShellHost host, string command)
    {
        _output.Clear();
        _errors.Clear();
        try
        {
            await host.ExecuteAsync(command,
                o => (o.Stream == OutputStream.Warning ? _warnings : _output).Add(o.Content.TrimEnd()), _ => { }, _errors.Add);
            return _errors.Count == 0;
        }
        catch (RuntimeException ex)
        {
            _errors.Add(ex.Message);
            return false;
        }
    }

    [Theory]
    [InlineData(SystemEnforcementMode.None, PSLanguageMode.FullLanguage, PSLanguageMode.FullLanguage)]
    [InlineData(SystemEnforcementMode.None, PSLanguageMode.NoLanguage, PSLanguageMode.NoLanguage)]
    [InlineData(SystemEnforcementMode.Audit, PSLanguageMode.FullLanguage, PSLanguageMode.ConstrainedLanguage)]
    [InlineData(SystemEnforcementMode.Audit, PSLanguageMode.RestrictedLanguage, PSLanguageMode.RestrictedLanguage)]
    [InlineData(SystemEnforcementMode.Enforce, PSLanguageMode.FullLanguage, PSLanguageMode.ConstrainedLanguage)]
    [InlineData(SystemEnforcementMode.Enforce, PSLanguageMode.ConstrainedLanguage, PSLanguageMode.ConstrainedLanguage)]
    [InlineData(SystemEnforcementMode.Enforce, PSLanguageMode.RestrictedLanguage, PSLanguageMode.NoLanguage)]
    [InlineData(SystemEnforcementMode.Enforce, PSLanguageMode.NoLanguage, PSLanguageMode.NoLanguage)]
    public void TheTable_IsPowerShellsOwn(SystemEnforcementMode policy, PSLanguageMode asked, PSLanguageMode given) =>
        Assert.Equal(given, PolicyRunspace.LimitedTo(asked, policy));

    [Fact]
    public void NoAnswer_CountsAsAnEnforcedPolicy_AndSaysWhy()
    {
        var failed = PolicyRunspace.Ask(() => throw new DllNotFoundException("secret path"));
        var unknown = PolicyRunspace.Ask(() => (SystemEnforcementMode)7);
        Assert.True(failed.Enforced && unknown.Enforced);
        Assert.Contains("DllNotFoundException", PolicyRunspace.Say(failed));
        Assert.DoesNotContain("secret path", PolicyRunspace.Say(failed));
        Assert.Contains("(7)", PolicyRunspace.Say(unknown));

        PolicyRunspace.AskForTests.Value = () => throw new DllNotFoundException();
        using var runspace = PolicyRunspace.Open(DefaultSessionState.Create(), null, out var limit);
        Assert.Equal(PSLanguageMode.ConstrainedLanguage, runspace.SessionStateProxy.LanguageMode);
        Assert.StartsWith("Windows did not say", limit);
    }

    [Fact]
    public void WithoutAPolicy_NothingChanges()
    {
        Policy(SystemEnforcementMode.None);
        using var runspace = PolicyRunspace.Open(DefaultSessionState.Create(), null, out var limit);
        Assert.Equal((PSLanguageMode.FullLanguage, null), (runspace.SessionStateProxy.LanguageMode, limit));
    }

    [Fact]
    public async Task ASession_FollowsThePolicy_AndRunsOrdinaryCommands()
    {
        Policy(SystemEnforcementMode.Enforce);
        using var host = new PowerShellHost("limited", noPsBashProfile: true, services: BeagleServices.Registrations);

        Assert.NotNull(host.LanguageLimit);
        Assert.True(await RunAsync(host, "\"$($ExecutionContext.SessionState.LanguageMode)\""), string.Join("; ", _errors));
        Assert.Equal(["ConstrainedLanguage"], _output);
        Assert.True(await RunAsync(host, "Get-ChildItem -LiteralPath $HOME | Out-Null; 1..3 | ForEach-Object { $_ * 2 } | Measure-Object -Sum | Select-Object -ExpandProperty Sum"),
            string.Join("; ", _errors));
        // PowerShell's own cd and job commands, not ours.
        Assert.True(await RunAsync(host, "cd $HOME; Get-Job"), string.Join("; ", _errors));
    }

    [Theory]
    [InlineData(SystemEnforcementMode.None)]
    [InlineData(SystemEnforcementMode.Enforce)]
    public async Task TheSessionsAliases_AreRead_WithAndWithoutAPolicy(SystemEnforcementMode mode)
    {
        Policy(mode);
        using var host = new PowerShellHost("aliases", noPsBashProfile: true);
        Assert.True(await RunAsync(host, "Set-Alias -Name gx -Value git"), string.Join("; ", _errors));
        Assert.Equal("git", SessionCommandAliases.Read(host.GetRunspace()).PowerShell["gx"]);
    }

    [Theory]
    [InlineData("Add-Type -TypeDefinition 'public class BeaglePolicyProbe { }'")]
    [InlineData("New-Object System.Net.WebClient")]
    [InlineData("[System.IO.Path]::GetTempPath()")]
    [InlineData("$ExecutionContext.SessionState.LanguageMode = 'FullLanguage'")]
    public async Task WhatPowerShellRefusesInLimitedMode_IsRefusedInASession(string command)
    {
        Policy(SystemEnforcementMode.Enforce);
        using var host = new PowerShellHost("limited", noPsBashProfile: true);

        Assert.False(await RunAsync(host, command));
        await RunAsync(host, "\"$($ExecutionContext.SessionState.LanguageMode)\"");
        Assert.Equal(["ConstrainedLanguage"], _output);
    }

    [Fact]
    public async Task OurFunctionsAndPsBash_AreNotLoaded_AndSayWhy()
    {
        Policy(SystemEnforcementMode.Enforce);
        using var host = new PowerShellHost("limited", noPsBashProfile: true, services: BeagleServices.Registrations);

        Assert.Equal(host.LanguageLimit, host.PsBashLoadError);
        // Bash is refused, not run as PowerShell; a line that is the same in both runs.
        Assert.False(await RunAsync(host, host.TryTranspileBash("grep a b.txt | head -1")!));
        Assert.Contains("This is a bash command", string.Join(" ", _errors));
        Assert.Null(host.TryTranspileBash("git status"));
        foreach (var service in BeagleServices.Registrations) Assert.Null(host.GetVariable(service.VariableName));

        foreach (var name in new[] { "Get-GitStatus", "csearch x", "du+" })
        {
            Assert.False(await RunAsync(host, name));
            Assert.Contains("follow this computer's script policy", string.Join(" ", _errors));
        }
    }

    [Fact]
    public void TheLimit_IsSaidOnce()
    {
        Policy(SystemEnforcementMode.Enforce);
        using var host = new PowerShellHost("limited", noPsBashProfile: true);
        var said = new List<OutputBlock>();
        host.SayLimitOnce(said.Add);
        host.SayLimitOnce(said.Add);
        Assert.Equal((OutputStream.Warning, host.LanguageLimit), (Assert.Single(said).Stream, said[0].Content));
    }

    [Fact]
    public async Task StartJob_AndTheRunnersScriptFile_FollowThePolicy()
    {
        Policy(SystemEnforcementMode.Enforce);
        using var manager = new BeagleJobManager();
        using var host = new PowerShellHost("limited", jobManager: manager, noPsBashProfile: true);
        Assert.False(await RunAsync(host, "Start-Job { 1 }"));
        Assert.Contains("follow this computer's script policy", string.Join(" ", _errors));

        var file = Path.Combine(Path.GetTempPath(), $"it's Andy\u2019s {Guid.NewGuid():N}.ps1");
        File.WriteAllText(file, "[System.IO.Path]::GetTempPath()");
        try { Assert.Equal(1, await BeagleTerm.SessionServer.ScriptRunner.RunAsync(file, jsonOutput: true)); }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task ABackgroundJob_FollowsThePolicy()
    {
        Policy(SystemEnforcementMode.Enforce);
        using var manager = new BeagleJobManager();
        var job = manager.StartJob("\"$($ExecutionContext.SessionState.LanguageMode)\"");
        await job.Finished.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["ConstrainedLanguage"], job.Receive().Output.Select(o => o.ToString()));
    }
}
