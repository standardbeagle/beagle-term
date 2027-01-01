using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Cleanup;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>What of a temporary folder goes, and each reason for which something stays.</summary>
public sealed class TemporaryFoldersTests : IDisposable
{
    private readonly CleanupRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private async Task StaysAsync(string path, CleanupVerdict verdict = CleanupVerdict.Stays)
    {
        Assert.Equal(verdict, (await _rig.VerdictAsync(path))!.Verdict);
        Assert.DoesNotContain(await _rig.PassAsync(), r => r.Path == path);
        Assert.True(Path.Exists(path));
    }

    private async Task GoesAsync(string path)
    {
        Assert.Contains(await _rig.PassAsync(), r => r.Path == path && r.State == CleanupState.Freed);
        Assert.False(Path.Exists(path));
    }

    /// <summary>Sets the clock to so long after the files were made.</summary>
    private void After(TimeSpan time) => _rig.Time.AdjustTime(DateTimeOffset.UtcNow + time);

    [SkippableFact]
    public async Task AnOldFolder_AndAnOldFile_Go()
    {
        var (folder, file) = (_rig.Leave("old/deep/file"), _rig.Leave("old.log"));
        var done = await _rig.PassAsync();
        Assert.Equal(new[] { folder, file }.Order(), done.Select(r => r.Path).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_rig.Temporary));
        Assert.True(_rig.Duty.Total >= 100_000);
        Assert.Equal(_rig.Duty.Total, _rig.Duty.Hours.Sum(h => h.Bytes));
    }

    [SkippableFact]
    public async Task AReadOnlyFolder_Goes()
    {
        var path = _rig.Leave("mod/pkg/file");
        File.SetUnixFileMode(Path.Combine(path, "pkg"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await GoesAsync(path);
    }

    [SkippableFact]
    public async Task WhatIsNew_Stays()
    {
        After(TimeSpan.FromHours(11));
        await StaysAsync(_rig.Leave("new/file"), CleanupVerdict.Early);
    }

    [SkippableFact]
    public async Task OnAFullDisk_TheShorterAgeCounts()
    {
        After(TimeSpan.FromHours(4));
        var path = _rig.Leave("old/file");
        await StaysAsync(path, CleanupVerdict.Early);
        _rig.Full = 80;
        await GoesAsync(path);
    }

    [SkippableFact]
    public async Task WhatAProcessHasOpen_Stays()
    {
        var path = _rig.Leave("old/file");
        _rig.Opened.Add(Path.Combine(path, "file"));
        await StaysAsync(path);
        _rig.Opened.Clear();
        _rig.Locked.Add(FileFacts.Of(Path.Combine(path, "file"))!.Value.Inode);
        await StaysAsync(path);
    }

    [SkippableFact]
    public async Task WhatAProcessOpensAtTheLastMoment_GetsItsNameBack()
    {
        var path = _rig.Leave("old/file");
        // Seen only once it is moved aside: the process has the folder, whatever its name.
        _rig.Asked = () =>
        {
            _rig.Opened.Clear();
            if (!Path.Exists(path)) _rig.Opened.AddRange(Directory.GetDirectories(_rig.Temporary));
        };
        Assert.Empty(await _rig.PassAsync());
        Assert.True(File.Exists(Path.Combine(path, "file")));
        Assert.Equal(CleanupState.TakenBack, Assert.Single(_rig.Duty.Records).State);
    }

    [SkippableFact]
    public async Task TheKeepList_KeepsAFolder_AndOneThatHoldsSomethingOfIt()
    {
        var (kept, holds) = (_rig.Leave("kept/file"), _rig.Leave("holds/inner/file"));
        _rig.Settings = _rig.Settings with { Keep = [new(kept, "mine"), new(Path.Combine(holds, "inner"), "mine")] };
        await StaysAsync(kept);
        await StaysAsync(holds);
    }

    [SkippableFact]
    public async Task TheFolderOfADeadRun_GoesMinutesAfterIt_AndOfALiveOneNever()
    {
        After(TimeSpan.FromMinutes(20));
        string[] paths = [.. new[] { "dead", "alive", "reused", "elsewhere" }.Select(n => _rig.Leave($"{n}/file"))];
        var start = DateTime.UtcNow.Ticks;
        void Owner(int i, int pid, string machine) => File.WriteAllText(Path.Combine(paths[i], "owner.json"), JsonSerializer.Serialize(new { pid, startTicks = start, machine }));
        Owner(0, 1, Environment.MachineName);
        Owner(1, 2, Environment.MachineName);
        Owner(2, 3, Environment.MachineName);
        Owner(3, 1, "another-machine");
        _rig.Processes[2] = new ProcessBirth(5, start + TimeSpan.TicksPerSecond);
        _rig.Processes[3] = new ProcessBirth(5, start + TimeSpan.TicksPerHour); // another process has the number now
        Assert.Equal([paths[0]], (await _rig.PassAsync()).Select(r => r.Path));
        After(TimeSpan.FromHours(30));
        // Whether the third one's process is another, or the clock was set, can't be told: it goes by its age.
        await GoesAsync(paths[2]);
        await StaysAsync(paths[1]);
    }

    [SkippableFact]
    public async Task AnOwnerInPlainLines_CountsToo()
    {
        After(TimeSpan.FromMinutes(20));
        var (dead, alive) = (_rig.Leave("dead/file"), _rig.Leave("alive/file"));
        File.WriteAllText(Path.Combine(dead, "owner"), "pid=7\nstart=100\n");
        File.WriteAllText(Path.Combine(alive, "owner"), "pid=8\nstart=100\n");
        _rig.Processes[7] = new ProcessBirth(200, null);
        _rig.Processes[8] = new ProcessBirth(100, null);
        await GoesAsync(dead);
        await StaysAsync(alive);
    }

    [SkippableFact]
    public async Task TheRecordOfWhoseItIs_ComesBeforeTheAge()
    {
        var (needed, outlives, ended) = (_rig.Leave("needed/file"), _rig.Leave("outlives/file"), _rig.Leave("ended/file"));
        var gone = new ProcessIdentity(int.MaxValue, 1);
        void Record(string path, LifetimeEnd end, ProcessIdentity by, params Thing[] needs) =>
            _rig.Lifetimes.Write(new LifetimeRecord(Thing.Folder(path), LifetimeOwner.Server, end, _rig.Time.GetUtcNow().AddHours(-20), by) { Needs = needs });
        Record(needed, new LifetimeEnd(EndKind.WithOwner), gone);
        Record(outlives, new LifetimeEnd(EndKind.Outlives), gone);
        Record(ended, new LifetimeEnd(EndKind.WithOwner), gone);
        // Something that is still there can't do without the first.
        Record(_rig.Data, new LifetimeEnd(EndKind.Outlives), ProcessIdentity.This, Thing.Folder(needed));
        await StaysAsync(needed);
        await StaysAsync(outlives);
        Assert.False(Path.Exists(ended));
    }

    [SkippableFact]
    public async Task InACache_OnlyTheOldFilesGo()
    {
        After(TimeSpan.FromHours(30));
        var cache = _rig.Leave("node-compile-cache/v1/old");
        var open = Path.Combine(cache, "v1", "open");
        File.WriteAllText(open, "x");
        _rig.Opened.Add(open);
        var done = Assert.Single(await _rig.PassAsync());
        Assert.Equal((CleanupKind.Cache, CleanupState.Freed), (done.Kind, done.State));
        Assert.Equal([open], Directory.GetFiles(cache, "*", SearchOption.AllDirectories));
    }

    [SkippableFact]
    public async Task AFolderNamedByALink_IsHeldAgainstWhatIsOpenByItsRealPath()
    {
        var path = _rig.Leave("old/file");
        _rig.Settings = _rig.Settings with { Folders = [new(_rig.LinkTo(_rig.Temporary, "elsewhere/linked"))] };
        _rig.Opened.Add(Path.Combine(path, "file"));
        await StaysAsync(path);
    }

    [SkippableFact]
    public async Task ALink_Goes_AndWhatItLeadsToStays()
    {
        var target = Path.Combine(_rig.Data, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "file"), "x");
        var link = Path.Combine(_rig.Temporary, "latest");
        Directory.CreateSymbolicLink(link, target);
        await GoesAsync(link);
        Assert.True(File.Exists(Path.Combine(target, "file")));
    }

    [SkippableFact]
    public async Task WhatTheSystemPutsThere_Stays()
    {
        foreach (var name in new[] { "systemd-private-1-x.service-2/tmp/f", ".X99-lock", ".X11-unix/X99" }) await StaysAsync(_rig.Leave(name));
    }

    [SkippableFact]
    public async Task AKeptPathWithASpaceInIt_Stays()
    {
        var path = _rig.Leave("my notes/file");
        _rig.Settings = CleanupSettings.Set(_rig.Settings, "keep", $"{path} they matter");
        await StaysAsync(path);
    }

    /// <summary>What goes by its age alone is the sign of a maker that does not clean up: it is told, and counted apart.</summary>
    [SkippableFact]
    public async Task WhatNobodyOwns_IsToldAndCountedApart()
    {
        _rig.Leave("nobody/file");
        var owned = _rig.Leave("owned/file");
        File.WriteAllText(Path.Combine(owned, "owner"), "pid=7\nstart=100\n");
        var done = await _rig.PassAsync();
        Assert.Equal(["nobody"], done.Where(r => r.ByAge).Select(r => Path.GetFileName(r.Path)));
        var hour = Assert.Single(_rig.Duty.Hours);
        Assert.Equal((done.Single(r => r.ByAge).Bytes, done.Sum(r => r.Bytes)), (hour.ByAge, hour.Bytes));
        Assert.Equal(1, hour.CountByAge);
        var flag = Assert.Single(_rig.Flags);
        Assert.Equal(_rig.Temporary, flag.Path);
        Assert.StartsWith("1 things in it go by their age alone, such as nobody", flag.Why, StringComparison.Ordinal);
    }

    /// <summary>Claude Code can be told to make its folder in another: that one's sessions are judged one by one too.</summary>
    [SkippableFact]
    public async Task ClaudesFolderInAnother_IsNotOneThing()
    {
        var (used, old) = (CleanupRig.NewThread(), CleanupRig.NewThread());
        string Of(string id) => Path.Combine(_rig.Temporary, "scratch", $"claude-{FileFacts.Me}", "-work-app", id);
        foreach (var id in new[] { used, old }) _rig.Leave($"scratch/claude-{FileFacts.Me}/-work-app/{id}/1.output");
        _rig.Chat(used);
        await StaysAsync(Of(used));
        Assert.False(Path.Exists(Of(old)));
    }

    /// <summary>A folder nobody may enter, as the system's own are, must not end the look at the others.</summary>
    [SkippableFact]
    public async Task AFolderThatCantBeEntered_StopsNothing()
    {
        var (closed, other) = (_rig.Leave("closed/file"), _rig.Leave("other/file"));
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            await GoesAsync(other);
            Assert.Equal(CleanupVerdict.Unproven, (await _rig.VerdictAsync(closed))!.Verdict);
        }
        finally { File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>Everything else knows a session's folder by its real path, so it is not judged by one that goes through a link.</summary>
    [SkippableFact]
    public async Task ALinkToWhereClaudesFolderIs_IsNotGoneThrough()
    {
        var session = Path.Combine(_rig.Data, "scratch", $"claude-{FileFacts.Me}", "s", "1");
        Directory.CreateDirectory(session);
        var file = Path.Combine(session, "file");
        File.WriteAllText(file, "x");
        var link = Path.Combine(_rig.Temporary, "cs");
        Directory.CreateSymbolicLink(link, Path.Combine(_rig.Data, "scratch"));
        _rig.Opened.Add(file);
        await StaysAsync(link);
        _rig.Opened.Clear();
        await GoesAsync(link);
        Assert.True(File.Exists(file));
    }

    /// <summary>What says whose a folder is speaks for all in it, Claude's sessions too.</summary>
    [SkippableFact]
    public async Task ClaudesFolderInOneWithAnOwner_StaysAndGoesWithIt()
    {
        var run = _rig.Leave($"run/claude-{FileFacts.Me}/-work-app/{CleanupRig.NewThread()}/1.output");
        File.WriteAllText(Path.Combine(run, "owner"), "pid=7\nstart=100\n");
        _rig.Processes[7] = new(100, null);
        await StaysAsync(run);
        Assert.Single(Directory.GetFiles(run, "1.output", SearchOption.AllDirectories));
        _rig.Processes.Clear();
        await GoesAsync(run);
    }

    [SkippableFact]
    public async Task AKeptPathWithASpace_BehindALink_Stays()
    {
        var path = _rig.Leave("my notes/file");
        var link = _rig.LinkTo(_rig.Temporary, "elsewhere/linked");
        var settings = _rig.Settings;
        _rig.Settings = CleanupSettings.Set(settings, "keep", $"{link}/my notes matter");
        await StaysAsync(path);
        // The same where the last name is the link, with a reason and without one.
        var named = _rig.LinkTo(path, "elsewhere/their notes");
        foreach (var line in new[] { $"{named} matter", named })
        {
            _rig.Settings = CleanupSettings.Set(settings, "keep", line);
            await StaysAsync(path);
        }
    }

    private string ClaudeFolder(string rest) => Path.Combine(_rig.Temporary, $"claude-{FileFacts.Me}", rest);

    [SkippableFact]
    public async Task InClaudesFolder_EachSessionIsJudgedByItself()
    {
        var (used, old) = (CleanupRig.NewThread(), CleanupRig.NewThread());
        foreach (var id in new[] { used, old }) _rig.Leave($"claude-{FileFacts.Me}/-work-app/{id}/tasks/1.output");
        _rig.Chat(used);
        await StaysAsync(ClaudeFolder($"-work-app/{used}"));
        Assert.False(Path.Exists(ClaudeFolder($"-work-app/{old}")));
    }

    [SkippableFact]
    public async Task AScratchFolder_StaysWhileTheSessionRuns_ThatNamesIt()
    {
        var thread = CleanupRig.NewThread();
        foreach (var name in new[] { "1111", "2222" }) _rig.Leave($"claude-{FileFacts.Me}/s/{name}/scratchpad/notes");
        _rig.Transcript(thread, more: JsonSerializer.Serialize(new { type = "system", scratchpadDirectory = ClaudeFolder("s/1111/scratchpad") }));
        Directory.CreateDirectory(Path.Combine(_rig.Config, "sessions"));
        File.WriteAllText(Path.Combine(_rig.Config, "sessions", "5.json"), JsonSerializer.Serialize(new { pid = 5, sessionId = thread }));
        _rig.Running.Add(new ClaudeProcess(5, _rig.Time.GetUtcNow(), [], "/work/app", Named: false));
        await StaysAsync(ClaudeFolder("s/1111"));
        Assert.False(Path.Exists(ClaudeFolder("s/2222")));
    }

    [SkippableFact]
    public async Task ASessionThatNamesNoFolder_KeepsAllThatIsNewerThanIt()
    {
        _rig.Leave($"claude-{FileFacts.Me}/s/1111/scratchpad/notes");
        _rig.Running.Add(new ClaudeProcess(5, DateTimeOffset.UtcNow.AddHours(-1), [], "/work/app", Named: false));
        await StaysAsync(ClaudeFolder("s/1111"));
    }
}
