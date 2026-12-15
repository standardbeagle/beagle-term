using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Who decides an /acp chat's level (AGENTS.md security requirement 6): the user, through a window (the desktop or a
/// paired phone). An agent or beaglectl may ask for Ask or Accept edits; Allow all from one is refused at create and
/// at set, and from <c>chat open</c> it goes to the user as a consent question first.
/// </summary>
public class AcpPermissionAuthorityTests
{
    [Fact]
    public void ATypedAllowAllFlag_WinsOverTheMemoryAndTheDefault_ButNotOverAnExplicitLevel()
    {
        var d = AcpPermissionAuthority.ForCreate(true, typedAllowAll: true, null, AcpPermissionLevel.AcceptEdits, AcpPermissionLevel.Ask);
        Assert.Equal((AcpPermissionLevel.AllowAll, AcpPermissionAuthority.Sources.Typed, null), (d.Level, d.Source, d.Refusal));
        Assert.Equal(AcpPermissionLevel.Ask, AcpPermissionAuthority.ForCreate(true, true, AcpPermissionLevel.Ask, null, null).Level);
    }

    /// <summary>A chat typed with the flag and then lowered must not come back at Allow all with the daemon.</summary>
    [Fact]
    public void AResume_ContinuesAtTheConversationsOwnLevel_AndNeverRaisesIt()
    {
        var lowered = AcpPermissionAuthority.ForCreate(true, typedAllowAll: true, null, AcpPermissionLevel.AllowAll, AcpPermissionLevel.AllowAll,
            resuming: true, resumed: AcpPermissionLevel.Ask);
        Assert.Equal((AcpPermissionLevel.Ask, AcpPermissionAuthority.Sources.Resumed), (lowered.Level, lowered.Source));
        Assert.Equal(AcpPermissionLevel.AllowAll, AcpPermissionAuthority.ForCreate(true, false, null, null, null, true, AcpPermissionLevel.AllowAll).Level);
        Assert.Equal(AcpPermissionLevel.Ask, AcpPermissionAuthority.ForCreate(false, false, null, null, null, true, AcpPermissionLevel.AllowAll).Level);
        // No record: Allow all is not assumed, whatever the command says.
        Assert.Equal(AcpPermissionLevel.Ask, AcpPermissionAuthority.ForCreate(true, true, null, null, null, true, null).Level);
    }

    [Fact]
    public void ThePrecedence_IsRequestedThenRememberedThenDefault()
    {
        Assert.Equal(AcpPermissionLevel.AcceptEdits,
            AcpPermissionAuthority.ForCreate(true, false, AcpPermissionLevel.AcceptEdits, AcpPermissionLevel.AllowAll, AcpPermissionLevel.Ask).Level);
        var remembered = AcpPermissionAuthority.ForCreate(true, false, null, AcpPermissionLevel.AllowAll, AcpPermissionLevel.Ask);
        Assert.Equal((AcpPermissionLevel.AllowAll, AcpPermissionAuthority.Sources.Remembered), (remembered.Level, remembered.Source));
        var byDefault = AcpPermissionAuthority.ForCreate(true, false, null, null, AcpPermissionLevel.AcceptEdits);
        Assert.Equal((AcpPermissionLevel.AcceptEdits, AcpPermissionAuthority.Sources.Default), (byDefault.Level, byDefault.Source));
        var none = AcpPermissionAuthority.ForCreate(true, false, null, null, null);
        Assert.Equal((AcpPermissionLevel.Ask, AcpPermissionAuthority.Sources.None), (none.Level, none.Source));
    }

    [Fact]
    public void AllowAll_FromANonWindow_IsNeverGiven()
    {
        Assert.NotNull(AcpPermissionAuthority.ForCreate(false, true, null, null, null).Refusal);
        Assert.NotNull(AcpPermissionAuthority.ForCreate(false, false, AcpPermissionLevel.AllowAll, null, null).Refusal);
        // One it did not ask for is simply not given to it.
        foreach (var d in new[] { AcpPermissionAuthority.ForCreate(false, false, null, AcpPermissionLevel.AllowAll, null),
                                  AcpPermissionAuthority.ForCreate(false, false, null, null, AcpPermissionLevel.AllowAll) })
            Assert.Equal((AcpPermissionLevel.Ask, (string?)null), (d.Level, d.Refusal));
        Assert.NotNull(AcpPermissionAuthority.RefuseSet(false, AcpPermissionLevel.AllowAll));
    }

    [Theory]
    [InlineData(AcpPermissionLevel.Ask)]
    [InlineData(AcpPermissionLevel.AcceptEdits)]
    public void TheLowerLevels_AreAnyClientsToAskFor(AcpPermissionLevel level)
    {
        Assert.Null(AcpPermissionAuthority.ForCreate(false, false, level, null, null).Refusal);
        Assert.Null(AcpPermissionAuthority.RefuseSet(false, level));
    }

    [Fact]
    public void TheWindow_MaySetAllowAll() => Assert.Null(AcpPermissionAuthority.RefuseSet(true, AcpPermissionLevel.AllowAll));

    [Fact]
    public void OnlyTheUsersChoice_IsRemembered()
    {
        Assert.True(AcpPermissionAuthority.Remembers(true));
        Assert.False(AcpPermissionAuthority.Remembers(false));
    }

    // --- chat.open ---------------------------------------------------------------------------------------------------

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    private static Func<string, string, Task<UserConsent.Outcome>> Answer(UserConsent.Outcome outcome, List<string> asked) =>
        (pid, agent) => { asked.Add($"{pid}:{agent}"); return Task.FromResult(outcome); };

    [Fact]
    public async Task ChatOpen_AllowAllFromATerminal_AsksTheUser_AndStampsTheirConsent()
    {
        var asked = new List<string>();
        var (args, refused) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","agent":"agy","permission":"allow-all"}"""), false, "p1", Answer(UserConsent.Outcome.Allowed, asked));
        Assert.Null(refused);
        Assert.Equal(["p1:agy"], asked);
        Assert.Equal("user", args!.Value.GetProperty(ChatOpenPermission.ConsentField).GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatOpen_AllowAllTheUserDidNotAllow_IsRefused(bool unanswered)
    {
        var outcome = unanswered ? UserConsent.Outcome.NoAnswer : UserConsent.Outcome.Declined;
        var (args, refused) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","permission":"allow-all"}"""), false, "p1", Answer(outcome, []));
        Assert.Null(args);
        Assert.Equal("refused", refused!.Reason);
    }

    [Fact]
    public async Task ChatOpen_AllowAllFromNoTerminal_IsRefused_WithoutAQuestion()
    {
        var asked = new List<string>();
        var (_, refused) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","permission":"allow-all"}"""), false, null, Answer(UserConsent.Outcome.Allowed, asked));
        Assert.Equal("refused", refused!.Reason);
        Assert.Empty(asked);
    }

    /// <summary>The flag in the agent's command line is the same request, and must not slip past the question.</summary>
    [Theory]
    [InlineData("""{"kind":"acp","agent":"agy --dangerously-skip-permissions"}""")]
    [InlineData("""{"kind":"acp","command":"agy --yolo"}""")]
    public async Task ChatOpen_AnAllowAllFlagInTheAgent_AsksTheUserToo(string json)
    {
        var asked = new List<string>();
        var (_, refused) = await ChatOpenPermission.PrepareAsync(Args(json), false, "p1", Answer(UserConsent.Outcome.Declined, asked));
        Assert.Equal("refused", refused!.Reason);
        Assert.Single(asked);
        var (args, _) = await ChatOpenPermission.PrepareAsync(Args(json), false, "p1", Answer(UserConsent.Outcome.Allowed, asked));
        Assert.Equal("user", args!.Value.GetProperty(ChatOpenPermission.ConsentField).GetString());
    }

    /// <summary>A caller cannot bring its own stamp: it is removed before anything else, so only an Allow puts it back.</summary>
    [Fact]
    public async Task ChatOpen_ACallersOwnConsentStamp_IsRemoved()
    {
        var (args, refused) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","permission":"ask","permissionConsent":"user"}"""), false, "p1", null);
        Assert.Null(refused);
        Assert.False(args!.Value.TryGetProperty(ChatOpenPermission.ConsentField, out _));

        var (_, refusedAll) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","permission":"allow-all","permissionConsent":"user"}"""), false, "p1", Answer(UserConsent.Outcome.Declined, []));
        Assert.Equal("refused", refusedAll!.Reason);
    }

    [Fact]
    public async Task ChatOpen_TheWindowsOwnAllowAll_NeedsNoQuestion()
    {
        var asked = new List<string>();
        var (args, refused) = await ChatOpenPermission.PrepareAsync(
            Args("""{"kind":"acp","permission":"allow-all"}"""), true, null, Answer(UserConsent.Outcome.Declined, asked));
        Assert.Null(refused);
        Assert.Empty(asked);
        Assert.Equal("user", args!.Value.GetProperty(ChatOpenPermission.ConsentField).GetString());
    }

    [Theory]
    [InlineData("""{"kind":"acp","permission":"yolo"}""")]
    [InlineData("""{"kind":"acp","permission":7}""")]
    [InlineData("""{"kind":"claude","permission":"allow-all"}""")]
    [InlineData("""{"kind":7,"permission":"allow-all"}""")]
    public async Task ChatOpen_AnInvalidPermission_IsRefusedAsInvalid(string json)
    {
        var (_, refused) = await ChatOpenPermission.PrepareAsync(Args(json), true, null, null);
        Assert.Equal("invalid", refused!.Reason);
    }

    // --- memory ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("agy --dangerously-skip-permissions", "agy")]
    [InlineData("/home/me/.local/bin/agy", "agy")]
    [InlineData("agent", "cursor")]
    [InlineData("My-Agent --serve", "my-agent")]
    public void AChatsAgent_IsItsRegistryId_ElseItsProgram(string command, string agent) =>
        Assert.Equal(agent, AcpPermissionMemory.AgentOf(command));

    [Fact]
    public void TheLevel_IsRememberedPerAgentAndProject_AndSurvivesARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-acp-perm-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "acp-permissions.json");
            var memory = new AcpPermissionMemory(path);
            var agyHere = AcpPermissionMemory.KeyOf("proj-a", "agy");
            memory.Remember(agyHere, AcpPermissionLevel.AllowAll);
            memory.Remember(AcpPermissionMemory.KeyOf("proj-b", "agy"), AcpPermissionLevel.AcceptEdits);

            var reread = new AcpPermissionMemory(path);
            Assert.Equal(AcpPermissionLevel.AllowAll, reread.LevelFor(AcpPermissionMemory.KeyOf("proj-a", "agy --model x")));
            Assert.Equal(AcpPermissionLevel.AcceptEdits, reread.LevelFor(AcpPermissionMemory.KeyOf("proj-b", "agy")));
            Assert.Null(reread.LevelFor(AcpPermissionMemory.KeyOf("proj-a", "codex")));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void TheMemory_IsBounded()
    {
        var memory = new AcpPermissionMemory(null);
        for (var i = 0; i < AcpPermissionMemory.MaxEntries + 20; i++)
            memory.Remember(AcpPermissionMemory.KeyOf($"p{i}", "agy"), AcpPermissionLevel.AcceptEdits);
        Assert.Equal(AcpPermissionMemory.MaxEntries, memory.Count);
        Assert.Null(memory.LevelFor(AcpPermissionMemory.KeyOf("p0", "agy")));
        Assert.Null(AcpPermissionMemory.KeyOf(new string('x', AcpPermissionMemory.MaxKeyChars), "agy"));
    }
}
