using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A conversation keeps the account it was started on: whoever resumes it, by whatever way, gets its folder back from the daemon,
/// because every start passes <see cref="SessionManagerInstance.SpawnProcessAsync"/> and a resume's argv says nothing of accounts.
/// </summary>
public sealed class ClaudeConversationAccountTests : IDisposable
{
    private const string Id = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b", Other = "11111111-2222-4333-8444-555555555555";
    private const string Folder = "/home/dev/.claude-accounts/ai";
    private readonly TestTempDir _dir = TestTempDir.Create("claude-account-folder");

    public void Dispose() => _dir.Dispose();

    private async Task<IDictionary<string, string>> StartAsync(string[] args, string? account = null, string command = "/stubbed/claude")
    {
        await using var store = new TranscriptStore(_dir.Path);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null, Transcripts = store };
        PtyOptions? started = null;
        sm.SpawnPtyAsync = (o, _) => { started = o; return Task.FromResult<IPtyConnection>(new QuietPty()); };
        await sm.SpawnProcessAsync(command, args, 80, 24, null,
            extraEnv: account is null ? null : new Dictionary<string, string> { [ClaudeConversationAccount.Variable] = account });
        return started!.Environment;
    }

    [SkippableFact]
    public async Task AResumedConversationRunsOnTheAccountItWasStartedOn()
    {
        Skip.IfNot(ResumePolicy.Allowed, "an elevated daemon keeps no resume records, by design");
        Assert.Equal(Folder, (await StartAsync(["--session-id", Id], Folder))[ClaudeConversationAccount.Variable]);
        // Another daemon, which was told nothing: the record on disk says it.
        Assert.Equal(Folder, (await StartAsync(["--model", "opus", "--resume", Id]))[ClaudeConversationAccount.Variable]);
        Assert.Equal(Folder, (await StartAsync(["--resume=" + Id]))[ClaudeConversationAccount.Variable]);
    }

    [Fact]
    public async Task AChatHandedOverInALiveUpgradeKeepsItsAccountForItsNextConversation()
    {
        ResumeCommand Chat(string id) => new(ClaudeResumeArgv.Build(["claude", "-p", "--input-format", "stream-json"], id, keepPrint: true)!, "/src");
        await using (var store = new TranscriptStore(_dir.Path))
        {
            ProgramResumeStore.Save(store, "p1", Chat(Id));
            ClaudeConversationAccount.Keep(store, Chat(Id), Folder);
        }
        await using (var store = new TranscriptStore(_dir.Path))
        {
            using var tracker = BeagleTerm.SessionServer.SessionServer.HandedChatsResume(store, "p1");
            tracker.Synthesize(Chat(Other)); // it was cleared
        }
        Assert.Equal(Folder, (await StartAsync(["--resume", Other]))[ClaudeConversationAccount.Variable]);
    }

    [Fact]
    public async Task AConversationNobodyPickedAnAccountForIsLeftAsItIs()
    {
        await StartAsync(["--session-id", Id], Folder);
        var before = Environment.GetEnvironmentVariable(ClaudeConversationAccount.Variable);
        Assert.Equal(before, (await StartAsync(["--resume", Other])).TryGetValue(ClaudeConversationAccount.Variable, out var other) ? other : null);
        // A copy of it is another conversation.
        Assert.Equal(before, (await StartAsync(["--resume", Id, "--fork-session"])).TryGetValue(ClaudeConversationAccount.Variable, out var copy) ? copy : null);
    }

    [Fact]
    public async Task TheDefaultFolderIsTheOneWithoutTheVariable()
    {
        // Claude takes an empty value for a folder of that name.
        Assert.False((await StartAsync(["--session-id", Id], account: "")).ContainsKey(ClaudeConversationAccount.Variable));
    }

    [Fact]
    public async Task WhatThePersonTypedInFrontStands()
    {
        await StartAsync(["--session-id", Id], Folder);
        var typed = await StartAsync([ClaudeConversationAccount.Variable + "=/own", "/stubbed/claude", "--resume", Id], command: "env");
        Assert.Equal("/own", typed[ClaudeConversationAccount.Variable]);
    }
}
