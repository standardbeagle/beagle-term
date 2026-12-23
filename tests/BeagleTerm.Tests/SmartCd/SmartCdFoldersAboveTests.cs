using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>Which folder a plain word names in the directories above, on a real tree in a temp folder.</summary>
public sealed class SmartCdFoldersAboveTests : IDisposable
{
    private readonly TestTempDir _root = TestTempDir.Create("smartcd-above");

    public void Dispose() => _root.Dispose();

    /// <summary>Looks from <paramref name="cwd"/> up to this test's own tree and no further: what else is in the temp
    /// directory must not count. Nothing here is about the time limit but the test that says so.</summary>
    private SmartCdFoldersAbove AboveFrom(string cwd) => new()
    {
        Limit = TestTimeouts.Hang,
        Levels = Path.GetRelativePath(_root.Path, cwd).Split(Path.DirectorySeparatorChar).Length,
    };

    private string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root.Path, .. parts])).FullName;

    private async Task<IReadOnlyList<string>> Find(string word, string cwd, bool all = false) =>
        await AboveFrom(cwd).FindAsync([word], cwd, all, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task AFolderBesideAnAncestor_IsFound()
    {
        var cwd = Dir("work", "core", "dev-setup");
        var personal = Dir("work", "personal");
        Assert.Equal([personal], await Find("personal", cwd));
    }

    [Fact]
    public async Task TheNearestOneWins_AndAPickerGetsAll()
    {
        var cwd = Dir("a", "b", "c");
        var far = Dir("smartcd-notes");
        var near = Dir("a", "smartcd-notes");
        Assert.Equal([near], await Find("smartcd-notes", cwd));
        Assert.Equal([near, far], await Find("smartcd-notes", cwd, all: true));
    }

    [Fact]
    public async Task AnAncestorItself_IsFound_TheCurrentDirectoryNever()
    {
        var cwd = Dir("outer-x", "inner-x");
        Assert.Equal([Path.GetDirectoryName(cwd)!], await Find("outer-x", cwd));
        Assert.Empty(await Find("inner-x", cwd));
    }

    [Fact]
    public async Task OnlyDirectoriesCount_AndOnlyBesideTheWayUp()
    {
        var cwd = Dir("a", "b");
        File.WriteAllText(Path.Combine(_root.Path, "smartcd-file"), "");
        Dir("other", "smartcd-deep");
        Assert.Empty(await Find("smartcd-file", cwd));
        Assert.Empty(await Find("smartcd-deep", cwd));
    }

    [SkippableFact]
    public async Task TheExactCase_WinsFromFurtherUp_AndIgnoringCaseNeedsASingleOne()
    {
        Skip.If(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "the file system ignores case itself");
        var cwd = Dir("a", "b", "c");
        var one = Dir("a", "SmartCdNotes");
        Assert.Equal([one], await Find("smartcdnotes", cwd));
        Dir("SmartCDNOTES");
        Assert.Empty(await Find("smartcdnotes", cwd));
        Assert.Equal(2, (await Find("smartcdnotes", cwd, all: true)).Count);
        var exact = Dir("smartcdnotes");
        Assert.Equal([exact], await Find("smartcdnotes", cwd));
    }

    [SkippableFact]
    public async Task AHiddenFolder_IsFoundOnlyByItsExactName()
    {
        Skip.If(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "the file system ignores case itself");
        var cwd = Dir("a", "b");
        var hidden = Dir(".smartcd-Hidden");
        Assert.Equal([hidden], await Find(".smartcd-Hidden", cwd));
        Assert.Empty(await Find(".smartcd-hidden", cwd));
        Assert.Empty(await Find("smartcd-Hidden", cwd));
        Assert.Empty(await AboveFrom(cwd).StartingWithAsync(".smartcd", cwd, 8, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("-")]
    [InlineData("-P")]
    [InlineData("~")]
    [InlineData("~me")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:")]
    [InlineData("a*")]
    [InlineData("a\0b")]
    public void NotAPlainName(string word) => Assert.False(SmartCdFoldersAbove.IsPlainName(word));

    [Fact]
    public async Task SeveralWords_OrNoDirectory_FindNothing()
    {
        var cwd = Dir("a", "b");
        Dir("x");
        Assert.Empty(await AboveFrom(cwd).FindAsync(["x", "b"], cwd, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.Empty(await AboveFrom(cwd).FindAsync(["x"], null, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.Empty(await AboveFrom(cwd).FindAsync([], cwd, true, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ADirectoryWithTooManyEntries_IsNoProofThatOneFolderIsTheOnlyOne()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return; // no search ignoring case there
        var cwd = Dir("a", "b");
        Dir("a", "SmartCdNotes");
        for (var i = 0; i <= SmartCdFoldersAbove.MaxEntries; i++) File.WriteAllText(Path.Combine(_root.Path, $"f{i}"), "");
        Assert.Empty(await Find("smartcdnotes", cwd));
    }

    [Fact]
    public async Task ADiskThatDoesNotAnswer_IsLeftBehindAfterTheLimit_AndOnlySoManyWaitForIt()
    {
        using var answers = new ManualResetEventSlim();
        using var asked = new SemaphoreSlim(0);
        var time = new FakeTimeProvider();
        var looks = 0;
        var above = new SmartCdFoldersAbove(_ =>
        {
            Interlocked.Increment(ref looks);
            asked.Release();
            answers.Wait(TestTimeouts.Hang);
            return false;
        }, time);
        var cwd = Path.Combine(Path.GetPathRoot(_root.Path)!, "net");
        try
        {
            for (var i = 0; i < SmartCdFoldersAbove.MaxInFlight; i++)
            {
                var looking = above.FindAsync(["zz-smartcd"], cwd, false, CancellationToken.None);
                Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
                Assert.False(looking.IsCompleted);
                time.Advance(SmartCdFoldersAbove.DefaultLimit);
                Assert.Empty(await looking.WaitAsync(TestTimeouts.Hang));
            }
            // Every slot waits for the disk: the next answer is "none" at once, without another thread behind it.
            var refused = above.FindAsync(["zz-smartcd"], cwd, false, CancellationToken.None);
            Assert.True(refused.IsCompleted);
            Assert.Empty(await refused);
            Assert.Equal(SmartCdFoldersAbove.MaxInFlight, Volatile.Read(ref looks));
        }
        finally { answers.Set(); }
    }

    /// <summary>Tab reads directories a dead mount may hold; the <c>cd</c> typed next still has its own places.</summary>
    [Fact]
    public async Task TabsHeldByADeadDisk_LeaveTheCdsTheirPlaces()
    {
        var cwd = Dir("work", "core");
        var personal = Dir("work", "smartcd-personal");
        var above = AboveFrom(cwd);
        for (var i = 0; i < SmartCdFoldersAbove.MaxInFlight; i++) Assert.True(await above.TabPlaces.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(await above.StartingWithAsync("smartcd-per", cwd, 8, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.Equal([personal], await above.FindAsync(["smartcd-personal"], cwd, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task Tab_OffersTheFoldersAbove_AfterTheNativeOnes()
    {
        var cwd = Dir("work", "core", "dev-setup");
        var personal = Dir("work", "smartcd-personal");
        var perf = Dir("Smartcd-perf");
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => null, home: "/nohome", foldersAbove: AboveFrom(cwd))
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        var request = SmartCdCompletions.Parse("cd smartcd-per", 14)!.Value;
        var items = await SmartCdCompletions.AboveItemsAsync(engine, request, cwd, new SmartCdPowerShellService(() => engine, "/nohome"),
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal([personal, perf], items.Select(i => i.CompletionText));

        var native = new TabCompletionResult
        {
            ReplacementIndex = 3, ReplacementLength = 11,
            Completions = [new TabCompletionItem { CompletionText = "smartcd-permits", ListItemText = "smartcd-permits", ResultType = "providerContainer" }],
        };
        var merged = SmartCdCompletions.Merge(request, [], native, items)!;
        Assert.Equal(["smartcd-permits", personal, perf], merged.Completions.Select(c => c.CompletionText));
        Assert.Equal(2, SmartCdCompletions.Merge(request, [], null, items)!.Completions.Count);
    }

    [Fact]
    public async Task TheEngine_LeavesThemOut_WhenTheSmartCdIsOff()
    {
        var cwd = Dir("a", "b");
        Dir("smartcd-x");
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => null, home: "/nohome", foldersAbove: AboveFrom(cwd))
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        Assert.Equal(SmartCdVerdict.Go, (await engine.ResolveAsync(["smartcd-x"], cwd, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Verdict);
        engine.Mode = SmartCdMode.Off;
        Assert.Equal(SmartCdVerdict.None, (await engine.ResolveAsync(["smartcd-x"], cwd, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Verdict);
    }
}
