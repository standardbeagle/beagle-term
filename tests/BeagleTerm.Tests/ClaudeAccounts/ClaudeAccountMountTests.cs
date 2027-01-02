using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>No claude starts on an account whose projects folder is not ~/.claude/projects: it would begin an empty history there.</summary>
public sealed class ClaudeAccountMountTests : IDisposable
{
    private const string Unit = @"home-dev-.claude\x2daccounts-ai-projects.mount";
    private readonly TestTempDir _home = TestTempDir.Create("claude-account-mount");
    private readonly string _account, _projects, _shared;

    public ClaudeAccountMountTests()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the mounts are Linux's");
        _shared = Directory.CreateDirectory(Path.Combine(_home, ".claude", "projects")).FullName;
        _account = Directory.CreateDirectory(Path.Combine(_home, ".claude-accounts", "ai")).FullName;
        _projects = Path.Combine(_account, "projects");
    }

    public void Dispose() => _home?.Dispose();

    private Dictionary<string, string> On(string config) => new() { ["HOME"] = _home, [ClaudeConversationAccount.Variable] = config };

    private void Beneath(string marker)
    {
        Directory.CreateDirectory(_projects);
        File.WriteAllText(Path.Combine(_projects, ClaudeAccountMount.Marker), marker);
    }

    /// <summary>As dev-setup's mount-projects.py writes it.</summary>
    private static string Says(string unit) => "~/.claude/projects is to be mounted on this folder, and is not: claude would begin an empty history here.\n"
        + $"Bring it back with: sudo systemctl start '{unit}'\nWhat was written here meanwhile: run dev-setup's deploy-claude-accounts.sh.\n";

    [SkippableFact]
    public void TheFolderBeneathAMount_IsRefused_WithTheWayBack()
    {
        Beneath(Says(Unit));
        var why = ClaudeAccountMount.WhyNot(On(_account), null);
        Assert.Contains("the account ai", why);
        Assert.Contains($"sudo systemctl start '{Unit}'", why);
        Assert.Contains("deploy-claude-accounts.sh", why);
    }

    [SkippableTheory]
    [InlineData("x'; rm -rf '~.mount")]
    [InlineData("$(reboot).mount")]
    [InlineData("sshd.service")]
    public void WhatIsNoUnitsName_IsNotPutIntoTheCommand(string unit)
    {
        Beneath(Says(unit));
        var why = ClaudeAccountMount.WhyNot(On(_account), null);
        Assert.DoesNotContain("systemctl", why);
        Assert.Contains("deploy-claude-accounts.sh", why);
    }

    [SkippableFact]
    public void AnAccountWithoutTheFolder_OrWithOneOfItsOwn_IsRefused()
    {
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(_account), null));
        Directory.CreateDirectory(_projects);
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(_account), null));
        Assert.NotNull(ClaudeAccountMount.WhyNot(On("ai"), Path.GetDirectoryName(_account)));
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(_account + "/"), null));
        // By a name of its own that leads there.
        var link = _home.File("mine");
        Directory.CreateSymbolicLink(link, _account);
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(link), null));
    }

    [SkippableFact]
    public void ALink_Passes()
    {
        Directory.CreateSymbolicLink(_projects, _shared);
        Assert.Null(ClaudeAccountMount.WhyNot(On(_account), null));
    }

    [SkippableFact]
    public void TheSameFolderByAnotherPath_Passes()
    {
        Directory.CreateDirectory(_projects);
        Assert.Null(ClaudeAccountMount.WhyNot(On(_account), null, path => path == _projects || path == _shared ? new FileIdentity(1, 2) : null));
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(_account), null, path => new FileIdentity(1, path == _shared ? 2UL : 3UL)));
        Assert.NotNull(ClaudeAccountMount.WhyNot(On(_account), null, _ => throw new IOException("can't be looked at")));
    }

    [SkippableFact]
    public void AnyOtherFolder_IsNotChecked()
    {
        Assert.Null(ClaudeAccountMount.WhyNot(On(_home.File("own")), null));
        Assert.Null(ClaudeAccountMount.WhyNot(On(Path.Combine(_home, ".claude")), null));
        Assert.Null(ClaudeAccountMount.WhyNot(On(Path.Combine(_home, ".claude-accounts-old", "ai")), null));
        Assert.Null(ClaudeAccountMount.WhyNot(new Dictionary<string, string> { ["HOME"] = _home }, null));
    }

    private sealed class Started : Exception;

    /// <summary>The one place every terminal and chat starts at. True when the program would have been started.</summary>
    private async Task<bool> StartsAsync(string command, string[] args, Dictionary<string, string>? env)
    {
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null };
        sm.SpawnPtyAsync = (_, _) => Task.FromException<IPtyConnection>(new Started());
        try { await sm.SpawnProcessAsync(command, args, 80, 24, null, extraEnv: env); }
        catch (Started) { return true; }
        catch (ClaudeAccountNotMountedException ex)
        {
            Assert.Equal("account-not-mounted", ex.Reason);
            return false;
        }
        throw new InvalidOperationException("it neither started nor was refused");
    }

    [SkippableFact]
    public async Task AStartAndAResume_AreRefused_UntilTheFolderIsBack()
    {
        Beneath(Says(Unit));
        string[] resume = ["--resume", "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b"];
        Assert.False(await StartsAsync("/stubbed/claude", [], On(_account)));
        Assert.False(await StartsAsync("/stubbed/claude", resume, On(_account)));
        // Typed in front of the command.
        Assert.False(await StartsAsync("env", ["HOME=" + _home, $"{ClaudeConversationAccount.Variable}={_account}", "/stubbed/claude"], null));
        // Queued by the fleet.
        string[] typed = ["env", $"{ClaudeConversationAccount.Variable}={_account}", "/stubbed/claude"];
        Assert.False(await StartsAsync("/stubbed/tman", ["run", "--label", "x=y", "--", .. typed], new() { ["HOME"] = _home }));
        // It begins no conversation, or not on this account, or only names claude.
        Assert.True(await StartsAsync("/stubbed/claude", ["auth", "login"], On(_account)));
        Assert.True(await StartsAsync("env", ["-u", ClaudeConversationAccount.Variable, "/stubbed/claude"], On(_account)));
        Assert.True(await StartsAsync("/stubbed/bash", ["-lc", "git commit -m 'fix (claude accounts)'"], On(_account)));
        // A shell is how the person mends it.
        Assert.True(await StartsAsync("/stubbed/bash", [], On(_account)));

        Directory.Delete(_projects, recursive: true);
        Directory.CreateSymbolicLink(_projects, _shared);
        Assert.True(await StartsAsync("/stubbed/claude", resume, On(_account)));
    }

    [SkippableFact]
    public void TheOneShotCall_AsksForTheAccountItIsGiven()
    {
        // The daemon's own home: an account there that does not exist.
        var nobody = Path.Combine(Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ClaudeHost.AccountsDirName, "nobody-" + Guid.NewGuid().ToString("N"));
        Assert.Contains("was not started", ClaudeCliStateModel.WhyNotOn(nobody, _home));
        Assert.Null(ClaudeCliStateModel.WhyNotOn("", _home));
    }
}
