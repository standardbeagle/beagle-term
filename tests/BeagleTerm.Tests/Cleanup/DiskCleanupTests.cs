using System.IO.Compression;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.HostDuties;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>The passes: the limit, one that was cut off at each step, the way back, and what counts as freed. With the model in tests/Statewalk.</summary>
public sealed class DiskCleanupTests : IDisposable
{
    private readonly CleanupRig _rig = new();
    private readonly string _thread = CleanupRig.NewThread();

    private sealed class ServerEnded : Exception;

    public void Dispose() => _rig.Dispose();

    private static long Size(string path) => new FileInfo(path).Length;
    private CleanupRecord Last => _rig.Duty.Records[^1];
    private string[] Beside(string path) => [.. Directory.GetFiles(Path.GetDirectoryName(path)!).Where(f => f != path)];

    [SkippableFact]
    public async Task ATranscript_IsTrimmed_AndKeepsItsTimeAndRights()
    {
        var path = _rig.Transcript(_thread);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var (time, size) = (File.GetLastWriteTimeUtc(path), Size(path));
        await _rig.PassAsync(2);
        Assert.Equal(CleanupState.Trimmed, Last.State);
        Assert.Equal((time, UnixFileMode.UserRead | UnixFileMode.UserWrite), (File.GetLastWriteTimeUtc(path), File.GetUnixFileMode(path)));
        Assert.True(Size(path) < 5000);
        Assert.Contains("thank you", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Empty(Beside(path));
        // Without what the kept original takes up, until that goes too.
        var kept = Size(Assert.Single(Directory.GetFiles(_rig.Originals)));
        Assert.Equal(size - Size(path) - kept, _rig.Duty.Total);
        _rig.Time.Advance(TimeSpan.FromHours(12));
        await _rig.PassAsync();
        Assert.Equal((CleanupState.Freed, size - Size(path)), (Last.State, _rig.Duty.Total));
        Assert.Empty(Directory.GetFiles(_rig.Originals));
        Assert.Empty(await _rig.PassAsync(2));
    }

    [SkippableFact]
    public async Task OneWrittenToLately_StaysAsItIs()
    {
        var path = _rig.Transcript(_thread);
        File.SetLastWriteTimeUtc(path, _rig.Time.GetUtcNow().AddHours(-19).UtcDateTime);
        Assert.Equal(CleanupVerdict.Early, (await _rig.VerdictAsync(path))!.Verdict);
        Assert.Empty(await _rig.PassAsync());
    }

    [SkippableFact]
    public async Task OneOnTheKeepList_OrOpen_StaysAsItIs()
    {
        var (byId, byPath, open) = (_rig.Transcript(_thread), _rig.Transcript(CleanupRig.NewThread()), _rig.Transcript(CleanupRig.NewThread()));
        _rig.Settings = _rig.Settings with { Keep = [new(_thread, "mine"), new(byPath, "mine")] };
        _rig.Opened.Add(open);
        Assert.Empty(await _rig.PassAsync());
        foreach (var path in new[] { byId, byPath, open }) Assert.Equal(CleanupVerdict.Stays, (await _rig.VerdictAsync(path))!.Verdict);
    }

    [SkippableFact]
    public async Task OneThatIsOpenedWhileItIsTrimmed_StaysAsItIs()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        var asked = 0;
        // The first look is the pass's, the second the one right before the exchange.
        _rig.Asked = () => { if (++asked == 2) _rig.Opened.Add(path); };
        Assert.Empty(await _rig.PassAsync());
        Assert.Equal((CleanupState.TakenBack, before), (Last.State, File.ReadAllText(path)));
        Assert.Empty(Beside(path));
        Assert.Empty(Directory.GetFiles(_rig.Originals));
        Assert.Equal(0, _rig.Duty.Total);
    }

    [SkippableFact]
    public async Task APass_TakesTheLargest_UpToItsLimit()
    {
        string[] paths = [.. Enumerable.Range(1, 5).Select(i => _rig.Leave($"f{i}", i * 100_000))];
        await _rig.Duty.SetLimitAsync(2);
        Assert.Equal([paths[4], paths[3]], (await _rig.PassAsync()).Select(r => r.Path));
        _rig.Restart();
        Assert.Equal(2, _rig.Duty.Limit);
        Assert.Equal([paths[2], paths[1]], (await _rig.PassAsync()).Select(r => r.Path));
    }

    [SkippableFact]
    public async Task InReport_NothingChanges_AndEachThingIsSaidOnce()
    {
        var (path, folder) = (_rig.Transcript(_thread), _rig.Leave("old/file"));
        var before = File.ReadAllText(path);
        _rig.Restart(mode: null);
        Assert.Equal(HostDutyMode.Report, _rig.Duty.Mode);
        Assert.Empty(await _rig.PassAsync(3));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.True(Directory.Exists(folder));
        Assert.Equal([CleanupState.Reported, CleanupState.Reported], _rig.Duty.Records.Select(r => r.State));
        Assert.Equal(0, _rig.Duty.Total);
        Assert.NotEmpty(await _rig.Duty.RunNowAsync(CancellationToken.None));
    }

    [SkippableFact]
    public async Task AServerThatHandsOver_DoesNothing()
    {
        _rig.Leave("old/file");
        _rig.Settled = false;
        Assert.Empty(await _rig.PassAsync());
        Assert.Empty(_rig.Duty.Records);
    }

    [SkippableFact]
    public async Task ASettingsFileWithAMistake_OrUnreadableRecords_StopEverything()
    {
        var folder = _rig.Leave("old/file");
        _rig.Settings = _rig.Settings with { Broken = true };
        Assert.Empty(await _rig.PassAsync());
        _rig.Settings = _rig.Settings with { Broken = false };
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_rig.Originals)!, "cleanups.json"), "{");
        Assert.Empty(await _rig.PassAsync());
        Assert.True(Directory.Exists(folder));
        Assert.NotNull((await _rig.Duty.LookAsync(true, CancellationToken.None)).Problem);
    }

    [SkippableFact]
    public async Task WithoutRoomForTheOriginal_ATranscriptStays()
    {
        var path = _rig.Transcript(_thread);
        _rig.Free = 1000;
        Assert.Empty(await _rig.PassAsync());
        Assert.Empty(Beside(path));
    }

    [SkippableFact]
    public async Task OneThatWouldFreeNothing_IsNotTriedAgain()
    {
        // More than the least goes, and less than that is left of it beside the compressed original.
        var path = _rig.Transcript(_thread);
        File.WriteAllLines(path, [CleanupRig.Call("t1"), $$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"{{{Convert.ToBase64String(Noise(40_000))}}}"}]}}"""]);
        await _rig.PassAsync(3);
        Assert.Equal(CleanupState.TakenBack, Assert.Single(_rig.Duty.Records).State);
        static byte[] Noise(int bytes) { var b = new byte[bytes]; new Random(3).NextBytes(b); return b; }
    }

    [SkippableFact]
    public async Task AFolderCutOffInTheMiddle_IsFinishedByTheNextServer()
    {
        var folder = _rig.Leave("old/file");
        var record = await CutOffAsync(folder);
        // Moved aside, half removed.
        Directory.Move(folder, TemporaryFolders.TrashOf(folder, record.Id));
        _rig.Restart();
        await _rig.PassAsync();
        Assert.Equal(CleanupState.Freed, Last.State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_rig.Temporary));
        Assert.Equal(record.Bytes, _rig.Duty.Total);
    }

    /// <summary>Ends the server when it has only written down what it is to remove.</summary>
    private async Task<CleanupRecord> CutOffAsync(string folder)
    {
        var asked = 0;
        _rig.Asked = () => { if (++asked == 2) throw new ServerEnded(); };
        await Assert.ThrowsAsync<ServerEnded>(() => _rig.PassAsync());
        _rig.Asked = null;
        Assert.True(Directory.Exists(folder));
        Assert.Equal(CleanupState.Planned, Last.State);
        return Last;
    }

    [SkippableFact]
    public async Task AFolderThatWasOnlyPlanned_IsJudgedAgain()
    {
        var folder = _rig.Leave("old/file");
        await CutOffAsync(folder);
        _rig.Opened.Add(folder);
        _rig.Restart();
        Assert.Empty(await _rig.PassAsync());
        Assert.True(Directory.Exists(folder));
        Assert.Equal(CleanupState.TakenBack, Last.State);
    }

    [SkippableFact]
    public async Task ATranscriptCutOffBeforeTheExchange_IsTakenBack()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        var asked = 0;
        _rig.Asked = () => { if (++asked == 2) throw new ServerEnded(); };
        await Assert.ThrowsAsync<ServerEnded>(() => _rig.PassAsync());
        _rig.Asked = null;
        Assert.NotEmpty(Beside(path));
        _rig.Chat(_thread);
        _rig.Restart();
        _rig.Time.Advance(DiskCleanup.Interval);
        await _rig.PassAsync();
        Assert.Equal((CleanupState.TakenBack, before), (Last.State, File.ReadAllText(path)));
        Assert.Empty(Beside(path));
        Assert.Empty(Directory.GetFiles(_rig.Originals));
    }

    [SkippableFact]
    public async Task ALateLine_IsTakenOver_Once()
    {
        var path = _rig.Transcript(_thread);
        // Whoever had the file open before the exchange writes to the old one.
        _rig.Duty.Transcripts.Did = _ => File.AppendAllText(Assert.Single(Beside(path)), CleanupRig.Word("late") + "\n");
        await _rig.PassAsync();
        await File.AppendAllTextAsync(path, CleanupRig.Word("new") + "\n");
        await _rig.PassAsync(2);
        Assert.Equal([CleanupRig.Word("new"), CleanupRig.Word("late")], File.ReadLines(path).TakeLast(2));
        Assert.Empty(Beside(path));
    }

    [SkippableFact]
    public async Task Undo_PutsTheOriginalBack_WithWhatWasWrittenSince()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        await _rig.PassAsync(2);
        await File.AppendAllTextAsync(path, CleanupRig.Word("since") + "\n");
        await _rig.Duty.UndoAsync(_thread, CancellationToken.None);
        Assert.Equal(before + CleanupRig.Word("since") + "\n", File.ReadAllText(path));
        _rig.Time.Advance(DiskCleanup.Interval);
        await _rig.PassAsync();
        Assert.Equal((CleanupState.PutBack, 0L), (Last.State, _rig.Duty.Total));
        Assert.Empty(Directory.GetFiles(_rig.Originals));
        // A person wanted it whole: it is not trimmed again.
        _rig.Time.Advance(TimeSpan.FromDays(3));
        Assert.Empty(await _rig.PassAsync(2));
        Assert.Equal(CleanupVerdict.Stays, (await _rig.VerdictAsync(path))!.Verdict);
    }

    /// <summary>The accounts of one user may share their projects by links: each transcript is one, by its real path.</summary>
    [SkippableFact]
    public async Task ATranscriptThatSeveralAccountsShare_IsOne()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        foreach (var account in new[] { "one", "two" })
            _rig.OtherConfigs.Add(Path.GetDirectoryName(_rig.LinkTo(Path.Combine(_rig.Config, "projects"), $"{account}/projects"))!);
        var byLink = Path.Combine(_rig.OtherConfigs[0], "projects", "-work-app", _thread + ".jsonl");
        Assert.Equal(path, Assert.Single((await _rig.Duty.LookAsync(true, CancellationToken.None)).Items).Path);
        _rig.Settings = _rig.Settings with { Keep = [new(byLink, "mine")] };
        Assert.Equal(CleanupVerdict.Stays, (await _rig.VerdictAsync(path))!.Verdict);
        _rig.Settings = _rig.Settings with { Keep = [] };
        _rig.Opened.Add(path);
        Assert.Equal(CleanupVerdict.Stays, (await _rig.VerdictAsync(path))!.Verdict);
        _rig.Opened.Clear();
        await _rig.PassAsync(2);
        Assert.Single(_rig.Duty.Records);
        await _rig.Duty.UndoAsync(byLink, CancellationToken.None);
        await _rig.PassAsync(4);
        Assert.Equal((CleanupState.PutBack, before), (Last.State, File.ReadAllText(path)));
    }

    /// <summary>The folder of the projects may be called anything: whose thread a transcript is must not hang on its name.</summary>
    [SkippableFact]
    public async Task ATranscriptBehindALinkOfAnotherName_StillHasItsThread()
    {
        var real = Path.Combine(_rig.Data, "claude-threads");
        Directory.CreateDirectory(Path.Combine(real, "-work-app"));
        Directory.CreateDirectory(_rig.Config);
        Directory.CreateSymbolicLink(Path.Combine(_rig.Config, "projects"), real);
        _rig.Transcript(_thread);
        _rig.Chat(_thread);
        Assert.Equal(CleanupVerdict.Stays, (await _rig.VerdictAsync(Path.Combine(real, "-work-app", _thread + ".jsonl")))!.Verdict);
    }

    [SkippableFact]
    public async Task Undo_RightAfterTheTrim_NeedsNoOtherPass()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        await _rig.Duty.PassAsync(CancellationToken.None);
        Assert.Equal("in-use", (await Assert.ThrowsAsync<CleanupRefusedException>(() => _rig.Duty.UndoAsync(_thread, CancellationToken.None))).Reason);
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        await _rig.Duty.UndoAsync(_thread, CancellationToken.None);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [SkippableFact]
    public async Task ATranscriptRemovedAfterTheTrim_DoesNotComeBackByItself()
    {
        var path = _rig.Transcript(_thread);
        await _rig.PassAsync();
        File.Delete(path);
        await _rig.PassAsync();
        Assert.False(File.Exists(path));
        Assert.Empty(Beside(path));
        Assert.Equal(CleanupState.Trimmed, Last.State);
    }

    [SkippableFact]
    public async Task AFolderMovedAside_ThatAProcessHasOpen_GetsItsNameBack()
    {
        var folder = _rig.Leave("old/file");
        var record = await CutOffAsync(folder);
        var trash = TemporaryFolders.TrashOf(folder, record.Id);
        Directory.Move(folder, trash);
        _rig.Opened.Add(Path.Combine(trash, "file"));
        _rig.Restart();
        // Something else has the name by now: it stays aside, and whole.
        _rig.Leave("old/new");
        await _rig.PassAsync();
        Assert.True(File.Exists(Path.Combine(trash, "file")));
        Directory.Delete(folder, recursive: true);
        await _rig.PassAsync();
        Assert.True(File.Exists(Path.Combine(folder, "file")));
        Assert.Equal(0, _rig.Duty.Total);
    }

    [SkippableFact]
    public async Task AFolderMovedAside_ThatWasWrittenToSince_GetsItsNameBack()
    {
        var folder = _rig.Leave("old/file");
        var record = await CutOffAsync(folder);
        var trash = TemporaryFolders.TrashOf(folder, record.Id);
        Directory.Move(folder, trash);
        var result = Path.Combine(trash, "result");
        File.WriteAllText(result, "x");
        File.SetLastWriteTimeUtc(result, _rig.Time.GetUtcNow().AddMinutes(1).UtcDateTime);
        _rig.Restart();
        await _rig.PassAsync();
        Assert.True(File.Exists(Path.Combine(folder, "result")));
        Assert.Equal(0, _rig.Duty.Total);
    }

    /// <summary>A pass leaves what did not work alone for some hours. A person who mended it does not wait.</summary>
    [SkippableFact]
    public async Task WhatDidNotWork_IsTriedAgainByHand()
    {
        var folder = _rig.Leave("old/file");
        var asked = 0;
        _rig.Asked = () => { if (++asked == 2) throw new IOException("made up"); };
        Assert.Empty(await _rig.PassAsync());
        _rig.Asked = null;
        Assert.Empty(await _rig.PassAsync(2));
        Assert.True(Directory.Exists(folder));
        Assert.Equal(folder, Assert.Single(await _rig.Duty.RunNowAsync(CancellationToken.None)).Path);
    }

    [SkippableFact]
    public async Task Undo_OfATranscriptThatIsGone_BringsItBack()
    {
        var path = _rig.Transcript(_thread);
        var before = File.ReadAllText(path);
        await _rig.PassAsync(2);
        File.Delete(path);
        await _rig.Duty.UndoAsync(path, CancellationToken.None);
        _rig.Time.Advance(DiskCleanup.Interval);
        await _rig.PassAsync();
        Assert.Equal((CleanupState.PutBack, before), (Last.State, File.ReadAllText(path)));
    }

    [SkippableFact]
    public async Task Undo_ThatCantBeProven_ChangesNothing()
    {
        var path = _rig.Transcript(_thread);
        await _rig.PassAsync(2);
        var kept = Assert.Single(Directory.GetFiles(_rig.Originals));
        var original = File.ReadAllBytes(kept);

        async Task RefusedAsync(string reason, string what)
        {
            var now = File.ReadAllText(path);
            Assert.Equal(reason, (await Assert.ThrowsAsync<CleanupRefusedException>(() => _rig.Duty.UndoAsync(what, CancellationToken.None))).Reason);
            Assert.Equal((CleanupState.Trimmed, now), (Last.State, File.ReadAllText(path)));
            Assert.Empty(Beside(path));
        }

        await RefusedAsync("not-found", CleanupRig.NewThread());
        var panel = _rig.Chat(_thread);
        await RefusedAsync("in-use", _thread);
        File.Delete(panel);
        using (var zip = new GZipStream(File.Create(kept), CompressionLevel.Fastest)) zip.Write("something else"u8);
        await RefusedAsync("failed", _thread);
        File.WriteAllBytes(kept, original[..100]);
        await RefusedAsync("failed", _thread);
        File.WriteAllBytes(kept, original);
        File.WriteAllText(path, CleanupRig.Word("rewritten") + "\n");
        await RefusedAsync("failed", _thread);
    }

    [SkippableFact]
    public async Task AnOriginalNoRecordKnows_IsRemoved()
    {
        Directory.CreateDirectory(_rig.Originals);
        File.WriteAllText(Path.Combine(_rig.Originals, "stray.gz"), "x");
        await _rig.PassAsync();
        Assert.Empty(Directory.GetFiles(_rig.Originals));
    }
}
