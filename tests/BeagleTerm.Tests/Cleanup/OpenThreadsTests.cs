using System.Text.Json;
using BeagleTerm.SessionServer.Cleanup;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>Each sign that somebody uses a thread: its transcript stays. And what can't be read keeps every one.</summary>
public sealed class OpenThreadsTests : IDisposable
{
    private readonly CleanupRig _rig = new();
    private readonly string _thread = CleanupRig.NewThread();

    public void Dispose() => _rig.Dispose();

    private async Task StaysAsync(string path, string because)
    {
        var item = await _rig.VerdictAsync(path);
        Assert.Equal((CleanupVerdict.Stays, because), (item!.Verdict, item.Why));
        Assert.DoesNotContain(await _rig.PassAsync(), r => r.Path == path);
    }

    private async Task NothingIsTrimmedAsync(string path)
    {
        var look = await _rig.Duty.LookAsync(fresh: true, CancellationToken.None);
        Assert.Equal(CleanupVerdict.Unproven, Assert.Single(look.Items).Verdict);
        var before = File.ReadAllText(path);
        Assert.Empty(await _rig.PassAsync(2));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.NotEmpty(_rig.Flags);
    }

    private const string HasPanel = "its thread runs or has a panel";

    [SkippableFact]
    public async Task AChatInAWindow()
    {
        var path = _rig.Transcript(_thread);
        _rig.Chat(_thread);
        await StaysAsync(path, HasPanel);
    }

    [SkippableFact]
    public async Task AnAgentChat_AndATerminalThatCanBeResumed()
    {
        var (acp, resume) = (_rig.Transcript(_thread), _rig.Transcript(CleanupRig.NewThread()));
        _rig.Panel("acp", "a", new { agentSessionId = _thread, cwd = "/elsewhere" });
        _rig.Panel("resume", "r", new { argv = new[] { "claude", "--resume", Path.GetFileNameWithoutExtension(resume) }, cwd = "/elsewhere" });
        await StaysAsync(acp, HasPanel);
        await StaysAsync(resume, HasPanel);
    }

    [SkippableFact]
    public async Task ARecordThatNamesNoThread_KeepsItsWholeFolder()
    {
        var (here, other) = (_rig.Transcript(_thread, "-work-app"), _rig.Transcript(CleanupRig.NewThread(), "-work-other"));
        _rig.Panel("resume", "r", new { argv = new[] { "claude", "--continue" }, cwd = "/work/app" });
        Assert.Equal(CleanupVerdict.Due, (await _rig.VerdictAsync(other))!.Verdict);
        await StaysAsync(here, "a Claude session of its folder does not say which thread it has");
    }

    [SkippableFact]
    public async Task AProcess_ByItsCommandItsSessionFileOrItsFolder()
    {
        var (named, told, folder) = (_rig.Transcript(_thread), _rig.Transcript(CleanupRig.NewThread()), _rig.Transcript(CleanupRig.NewThread(), "-work-third"));
        _rig.Running.Add(new ClaudeProcess(1, null, [_thread], "/elsewhere", Named: false));
        _rig.Running.Add(new ClaudeProcess(3, null, [], "/work/third", Named: false));
        Directory.CreateDirectory(Path.Combine(_rig.Config, "sessions"));
        File.WriteAllText(Path.Combine(_rig.Config, "sessions", "2.json"), JsonSerializer.Serialize(new { pid = 2, sessionId = Path.GetFileNameWithoutExtension(told) }));
        await StaysAsync(named, HasPanel);
        await StaysAsync(told, HasPanel);
        await StaysAsync(folder, "a Claude session of its folder does not say which thread it has");
    }

    [SkippableFact]
    public async Task WhatAServerWroteDownBeforeItEnded()
    {
        var (restart, ledger) = (_rig.Transcript(_thread), _rig.Transcript(CleanupRig.NewThread()));
        File.WriteAllText(Path.Combine(_rig.Data, "restart-record.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["server"] = new { Entries = new Dictionary<string, object> { ["p1"] = new { Running = new { Program = "claude", Argv = new[] { "claude", "-r", _thread } }, Folder = "/elsewhere" } } },
        }));
        File.WriteAllText(Path.Combine(_rig.Data, "shutdown-ledger.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["p2"] = new { Agent = "claude", Resume = Path.GetFileNameWithoutExtension(ledger), Cwd = "/elsewhere" },
        }));
        await StaysAsync(restart, HasPanel);
        await StaysAsync(ledger, HasPanel);
    }

    [SkippableFact]
    public async Task AThreadThatGoesOnFromOneWithAPanel_AlsoOverOneBetween()
    {
        var (middle, last) = (CleanupRig.NewThread(), CleanupRig.NewThread());
        string From(string id) => JsonSerializer.Serialize(new { type = "user", forkedFrom = new { sessionId = id } });
        _rig.Transcript(middle, more: From(_thread));
        var path = _rig.Transcript(last, more: From(middle));
        _rig.Chat(_thread);
        await StaysAsync(path, "it goes on from a thread that has a panel");
    }

    [SkippableFact]
    public async Task AHelpersTranscript_StaysWithItsSession()
    {
        var helper = _rig.Transcript("agent-a1", $"-work-app/{_thread}/subagents");
        Assert.Equal(CleanupVerdict.Due, (await _rig.VerdictAsync(helper))!.Verdict);
        _rig.Chat(_thread);
        await StaysAsync(helper, HasPanel);
    }

    [SkippableFact]
    public async Task ADamagedRecord_KeepsEveryThread()
    {
        var path = _rig.Transcript(_thread);
        File.WriteAllText(_rig.Panel("acp", "a", new { agentSessionId = CleanupRig.NewThread() }), "{");
        await NothingIsTrimmedAsync(path);
    }

    [SkippableFact]
    public async Task AKindOfRecordFromANewerVersion_KeepsEveryThread()
    {
        var path = _rig.Transcript(_thread);
        _rig.Panel("holograms", "h", new { });
        await NothingIsTrimmedAsync(path);
    }

    [SkippableFact]
    public async Task PromptsOfAChatNoRecordNames_KeepEveryThread()
    {
        var path = _rig.Transcript(_thread);
        _rig.Panel("queue", "unknown-chat", new { });
        await NothingIsTrimmedAsync(path);
    }

    /// <summary>A mount has a real path of its own, so the real path alone took one folder for as many as there are accounts.</summary>
    [SkippableFact]
    public async Task AFolderMountedForOtherAccounts_IsOneFolder_AndEachTranscriptIsJudgedOnce()
    {
        var path = _rig.Transcript(_thread);
        _rig.MountProjects("one");
        _rig.MountProjects("two");
        var item = Assert.Single((await _rig.Duty.LookAsync(fresh: true, CancellationToken.None)).Items);
        Assert.Equal((path, CleanupVerdict.Due), (item.Path, item.Verdict));
        Assert.Equal(path, Assert.Single(await _rig.PassAsync()).Path);
    }

    [SkippableFact]
    public async Task ATranscriptOpenThroughTheMountOfAnotherAccount()
    {
        var path = _rig.Transcript(_thread);
        _rig.Opened.Add(Path.Combine(_rig.MountProjects("one"), "-work-app", _thread + ".jsonl"));
        await StaysAsync(path, "a process has it open");
    }

    [SkippableFact]
    public async Task ATranscriptOnTheKeepListByThePathOfAnotherAccount()
    {
        var path = _rig.Transcript(_thread);
        _rig.Settings = _rig.Settings with { Keep = [new(Path.Combine(_rig.MountProjects("one"), "-work-app"), "mine")] };
        await StaysAsync(path, "the keep list: mine");
    }

    [SkippableFact]
    public void AnInstanceWithoutTranscripts_KeepsEveryThread() =>
        Assert.Throws<ThreadsUnknownException>(() => new OpenThreads(() => [new(_rig.Data, null)], () => [_rig.Config]).Read([]));
}
