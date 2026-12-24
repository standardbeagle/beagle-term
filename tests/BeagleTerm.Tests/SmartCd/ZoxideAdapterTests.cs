using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>
/// With a <c>zoxide</c> on PATH the smart cd uses it as the database — query, list, add — and never touches the user's
/// real one here: the PATH handed to the engine holds only a fake that logs its arguments.
/// </summary>
public sealed class ZoxideAdapterTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("smartcd-zoxide");
    private string Bin => Path.Combine(_dir.Path, "bin");
    private string Log => Path.Combine(_dir.Path, "calls.log");

    public void Dispose()
    {
        _dir.Dispose();
    }

    /// <summary>A zoxide that logs each call's arguments (one per line, then a blank line) and answers queries.</summary>
    private string InstallFakeZoxide()
    {
        Directory.CreateDirectory(Bin);
        var script = Path.Combine(Bin, "zoxide");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            for a in "$@"; do printf '%s\n' "$a" >> '{{Log}}'; done
            printf '\n' >> '{{Log}}'
            case "$1 $2" in
              "query --list") printf '  24.0 /srv/work/agnt\n   2.5 /srv/old/agnt\n' ;;
              "query --exclude"|"query --") printf '/srv/work/agnt\n' ;;
              "add --") ;;
              *) exit 1 ;;
            esac
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private List<string[]> Calls() => File.Exists(Log)
        ? File.ReadAllText(Log).Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToList()
        : [];

    [SkippableFact]
    public void Locate_FindsZoxideOnPath_AndNothingWhenAbsent()
    {
        Skip.If(OperatingSystem.IsWindows(), "the fake is a POSIX shell script");
        Assert.Null(ZoxideClient.Locate(Bin));
        var script = InstallFakeZoxide();
        Assert.Equal(script, ZoxideClient.Locate(string.Join(Path.PathSeparator, "/nonexistent", Bin)));
    }

    [SkippableFact]
    public async Task List_ParsesScoresBestFirst_AndPassesKeywordsAfterDoubleDash()
    {
        Skip.If(OperatingSystem.IsWindows(), "the fake is a POSIX shell script");
        var zoxide = new ZoxideClient(InstallFakeZoxide());
        var matches = await zoxide.ListAsync(["-rf", "agnt"], "/srv/here", 9, TestTimeouts.HangToken().Token);
        Assert.Equal([("/srv/work/agnt", 24.0), ("/srv/old/agnt", 2.5)], matches.Select(m => (m.Path, m.Score)));
        Assert.Equal(["query", "--list", "--score", "--exclude", "/srv/here", "--", "-rf", "agnt"], Calls().Single());
    }

    [SkippableFact]
    public async Task Query_ReturnsTheBestPath()
    {
        Skip.If(OperatingSystem.IsWindows(), "the fake is a POSIX shell script");
        var zoxide = new ZoxideClient(InstallFakeZoxide());
        Assert.Equal("/srv/work/agnt", await zoxide.QueryAsync(["agnt"], null, TestTimeouts.HangToken().Token));
    }

    [SkippableFact]
    public async Task Engine_UsesZoxide_ForLookupsAndVisits_WhenInstalled()
    {
        Skip.If(OperatingSystem.IsWindows(), "the fake is a POSIX shell script");
        InstallFakeZoxide();
        var visited = Directory.CreateDirectory(Path.Combine(_dir.Path, "visited")).FullName;
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => Bin, home: "/nohome")
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        Assert.Equal("zoxide", engine.Backend);

        var candidates = await engine.CandidatesAsync(["agnt"], null, 9, TestTimeouts.HangToken().Token);
        Assert.Equal("/srv/work/agnt", candidates[0].Path);

        engine.NoteVisit(visited);
        await WaitForAsync(() => Calls().Any(c => c[0] == "add"));
        Assert.Contains(Calls(), c => c.SequenceEqual(["add", "--", visited]));
        // The built-in record is kept beside it (the setting is On), for a lookup from another host.
        Assert.True(engine.Store.ScoreOfPath(visited) > 0);
    }

    [SkippableFact]
    public async Task Engine_ZoxideOnly_WithoutZoxide_DoesNothing()
    {
        Skip.If(OperatingSystem.IsWindows(), "the fake is a POSIX shell script");
        var visited = Directory.CreateDirectory(Path.Combine(_dir.Path, "visited")).FullName;
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => Bin, home: "/nohome") { Mode = SmartCdMode.ZoxideOnly };
        Assert.Equal("none", engine.Backend);
        Assert.False(engine.Enabled);
        engine.NoteVisit(visited);
        Assert.True(engine.WaitForVisits(TestTimeouts.Hang));
        Assert.Equal(0, engine.Store.Count);
        Assert.Empty(await engine.CandidatesAsync(["visited"], null, 9, CancellationToken.None));
    }

    [Fact]
    public async Task Engine_UsesTheBuiltInRecord_WithoutZoxide()
    {
        var visited = Directory.CreateDirectory(Path.Combine(_dir.Path, "visited")).FullName;
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => Path.Combine(_dir.Path, "empty-bin"), home: "/nohome")
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        Assert.Equal("builtin", engine.Backend);
        engine.NoteVisit(visited);
        await WaitForAsync(() => engine.Store.Count == 1);
        var candidates = await engine.CandidatesAsync(["visited"], null, 9, CancellationToken.None);
        Assert.Equal(visited, candidates.Single().Path);
    }

    [Fact]
    public void Off_RecordsAndOffersNothing()
    {
        var visited = Directory.CreateDirectory(Path.Combine(_dir.Path, "visited")).FullName;
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => null, home: "/nohome") { Mode = SmartCdMode.Off };
        engine.NoteVisit(visited);
        Assert.True(engine.WaitForVisits(TestTimeouts.Hang));
        Assert.Equal(0, engine.Store.Count);
        Assert.Equal("none", engine.Backend);
    }

    [Fact]
    public void ParseList_SkipsLinesItCannotRead()
    {
        var parsed = ZoxideClient.ParseList("  3.0 /a b/c\r\nnonsense\n\n  x /d\n 1 /e\n", 10);
        Assert.Equal([("/a b/c", 3.0), ("/e", 1.0)], parsed.Select(m => (m.Path, m.Score)));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cts = TestTimeouts.HangToken();
        while (!condition())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, cts.Token);
        }
    }
}
