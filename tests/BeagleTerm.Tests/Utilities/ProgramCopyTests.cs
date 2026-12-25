using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.ServerImages;

/// <summary>
/// The folders BeagleTerm runs its own programs from (<see cref="ProgramCopy"/>), with Windows refusing the rename that puts a new one
/// in place. On Windows the refusal is a real one: a copied file is held open during the rename, as a virus scanner does. Elsewhere,
/// where such a rename succeeds, the step is refused by the test. Model: program-copy.kdl.
/// </summary>
public sealed class ProgramCopyTests : IDisposable
{
    private const string Entry = "App.dll";
    private static readonly string[] Files = [Entry, "Lib.dll", "Modules/M/M.psd1", "z.json"];

    private readonly TestTempDir _tmp = TestTempDir.Create("program-copy");
    private readonly List<TimeSpan> _waits = [];
    private readonly List<string> _log = [];
    private int _renames;

    private string Source => Path.Combine(_tmp.Path, "source");
    private string Copies => Path.Combine(_tmp.Path, "copies");
    private string Target => Path.Combine(Copies, "0123456789abcdef");
    private string Staging => Path.Combine(Copies, ".staging-test");

    public ProgramCopyTests()
    {
        foreach (var rel in Files) Write(Source, rel, $"content of {rel}");
        Directory.CreateDirectory(Copies);
    }

    public void Dispose() => _tmp.Dispose();

    private static void Write(string root, string rel, string text)
    {
        var path = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>The first <paramref name="times"/> renames meet a copied file that another program has open.</summary>
    private ProgramCopy.Steps Held(int times = int.MaxValue) => new((from, to) =>
    {
        if (++_renames > times)
        {
            Directory.Move(from, to);
            return;
        }
        using var scanner = File.OpenRead(Directory.EnumerateFiles(from, "*.dll").First());
        if (!OperatingSystem.IsWindows()) throw new UnauthorizedAccessException($"Access to the path '{from}' is denied.");
        Directory.Move(from, to);
    }, _waits.Add);

    private void Make(ProgramCopy.Steps? steps = null) => ProgramCopy.Make(Source, Files, Entry, Target, Staging, _log.Add, steps: steps);

    private void AssertWhole()
    {
        Assert.True(ProgramCopy.IsWhole(Target, Source, Files));
        foreach (var rel in Files) Assert.Equal($"content of {rel}", File.ReadAllText(Path.Combine(Target, rel)));
        Assert.Equal([Target], Directory.GetDirectories(Copies));
    }

    [SkippableFact]
    public void Windows_RefusesToRenameAFolder_WhileAFileInItIsOpen()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "elsewhere a folder with an open file is renamed");
        using (File.OpenRead(Path.Combine(Source, "Lib.dll")))
        {
            var refusal = Assert.ThrowsAny<Exception>(() => Directory.Move(Source, Target));
            Assert.True(HeldRename.MayPass(refusal), refusal.ToString());
        }
        Directory.Move(Source, Target);
    }

    [Fact]
    public void AFileHeldOpenForAMoment_IsWaitedFor()
    {
        Make(Held(times: 2));

        AssertWhole();
        Assert.Equal(3, _renames);
        Assert.Equal(HeldRename.Waits.Take(2), _waits);
        Assert.Empty(_log);
    }

    [Fact]
    public void AFileThatStaysOpen_IsNoReasonToHaveNoCopy()
    {
        Make(Held());

        AssertWhole();
        Assert.Equal(HeldRename.Waits.Take(ProgramCopy.RenameRetries), _waits);
        Assert.Contains(_log, l => l.Contains("would not rename"));
        Assert.False(ProgramCopy.IsBeingFilled(Target));
    }

    [Fact]
    public void AFolderFilledInPlace_GetsTheProgramItselfLast()
    {
        // A build from before the marker takes a folder with the program in it for a whole copy.
        var order = new List<string>();
        Make(Held() with { Filled = order.Add });
        Assert.Equal(["Lib.dll", "Modules/M/M.psd1", "z.json", Entry], order);
    }

    [Fact]
    public void AHalfWrittenFolder_IsNotUsed_AndIsCompleted()
    {
        // What a killed start leaves: some files, one of them with its full size and not its bytes, and no marker.
        Write(Target, Entry, $"content of {Entry}");
        Write(Target, "Lib.dll", new string('\0', "content of Lib.dll".Length));
        var kept = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(Target, Entry), kept);
        Assert.False(ProgramCopy.IsWhole(Target, Source, Files));

        Make(Held());

        AssertWhole();
        Assert.Equal(0, _renames);
        Assert.Equal(kept, File.GetLastWriteTimeUtc(Path.Combine(Target, Entry))); // equal, so not written again: a program may run from it
    }

    [Fact]
    public void AFillThatFails_LeavesNothingItWrote_AndTheNextStartSucceeds()
    {
        Write(Target, "z.json", "content of z.json");
        var full = new IOException("There is not enough space on the disk.");

        Assert.Same(full, Assert.Throws<IOException>(() => Make(Held() with { Filled = rel => { if (rel.StartsWith("Modules")) throw full; } })));

        Assert.False(ProgramCopy.IsWhole(Target, Source, Files));
        Assert.Equal(["z.json"], Directory.GetFiles(Target, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetFileName(f)).Where(f => !ProgramCopy.IsOwnFile(f)));
        Make();
        AssertWhole();
    }

    [Theory]
    [InlineData(Entry)]
    [InlineData("Lib.dll")]
    public void AMarkedCopyThatLostAFile_IsRepaired(string lost)
    {
        Make();
        File.Delete(Path.Combine(Target, lost)); // a scanner put it in quarantine
        Assert.False(ProgramCopy.IsWhole(Target, Source, Files));
        Make();
        AssertWhole();
    }

    [Fact]
    public void ARepairThatIsCutShort_LeavesNoCopyThatSaysItIsWhole()
    {
        Make();
        File.Delete(Path.Combine(Target, Entry));
        var marked = new List<bool>();
        Make(Held() with { Filled = _ => marked.Add(File.Exists(Path.Combine(Target, ProgramCopy.DoneMarker))) });
        Assert.Equal([false, false, false, false], marked);
        AssertWhole();
    }

    [Fact]
    public void AFile_HasItsNameOnlyWhenAllOfItIsThere()
    {
        // What a process killed in the middle of a file leaves.
        Write(Target, ProgramCopy.Unfinished, "content of");
        Make();
        AssertWhole();
        Assert.False(File.Exists(Path.Combine(Target, ProgramCopy.Unfinished)));
    }

    [Fact]
    public void AnUpdateDuringARefusedRename_IsNotCopiedUnderTheOldBuildsName()
    {
        Make(new ProgramCopy.Steps((_, _) =>
        {
            foreach (var rel in Files) Write(Source, rel, $"CONTENT of {rel}"); // the next build, in the same place
            throw new UnauthorizedAccessException("Access to the path is denied.");
        }, _waits.Add));
        AssertWhole();
    }

    [Fact]
    public void AFolderThisUserMayNotWriteIn_IsSaidAtOnce()
    {
        // The lock's name taken by a folder: opening it is "access denied", as in a folder that may not be written.
        Directory.CreateDirectory(Path.Combine(Target, ProgramCopy.FillingLock));
        Assert.Throws<UnauthorizedAccessException>(() => Make(Held()));
        Assert.Empty(_waits);
    }

    [Fact]
    public void AStartThatWaitsForAnother_GivesUpInTime()
    {
        Directory.CreateDirectory(Target);
        using (new FileStream(Path.Combine(Target, ProgramCopy.FillingLock), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => Make(Held()));
        Assert.Equal(ProgramCopy.MostWaiting, TimeSpan.FromTicks(_waits.Sum(w => w.Ticks)));
    }

    [Fact]
    public void ASecondStart_WaitsForTheOneThatFills_AndUsesItsCopy()
    {
        var written = 0;
        var second = Held() with { Filled = _ => written++ };
        Directory.CreateDirectory(Target);
        using (var first = new FileStream(Path.Combine(Target, ProgramCopy.FillingLock), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(ProgramCopy.IsBeingFilled(Target));
            Make(second with
            {
                Sleep = wait =>
                {
                    _waits.Add(wait);
                    if (_waits.Count < 3) return;
                    foreach (var rel in Files) Write(Target, rel, $"content of {rel}");
                    File.WriteAllText(Path.Combine(Target, ProgramCopy.DoneMarker), "");
                    first.Dispose();
                }
            });
        }
        AssertWhole();
        Assert.Equal(3, _waits.Count);
        Assert.Equal(0, written);
    }

    [Fact]
    public void ACopyOfACopy_DoesNotCarryTheMarker()
    {
        Write(Source, ProgramCopy.DoneMarker, "");
        Write(Source, ProgramCopy.FillingLock, "");
        Write(Source, ServerImage.SourceMarker, "the install");
        Write(Source, "BeagleTerm.exe", "gui");
        Assert.DoesNotContain(ServerImage.FilesOf(Source), f => f.Relative == ServerImage.SourceMarker);
        Assert.DoesNotContain(ServerImage.FilesOf(Source), f => ProgramCopy.IsOwnFile(f.Relative));
        Assert.DoesNotContain(RunspaceHostLauncher.FilesToCopy(Source), ProgramCopy.IsOwnFile);
    }

    [Fact]
    public void ASweep_LeavesAFolderThatIsBeingFilled()
    {
        Write(Target, "Lib.dll", "half");
        var runspace = new RunspaceHostLauncher.Options(4, 512, 60, Source, Copies, []);
        using (new FileStream(Path.Combine(Target, ProgramCopy.FillingLock), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            ServerImage.Sweep(Copies, keep: "another");
            RunspaceHostLauncher.PruneCopies(runspace);
            Assert.True(File.Exists(Path.Combine(Target, "Lib.dll")));
        }
        ServerImage.Sweep(Copies, keep: "another");
        Assert.False(Directory.Exists(Target));
    }

    [Theory]
    [InlineData("server image")]
    [InlineData("terminal host")]
    [InlineData("session host")]
    public void EveryProgramCopy_IsHadWithAFileHeldOpen_AndFoundAgain(string which)
    {
        foreach (var name in new[] { "BeagleTerm.SessionServer.dll", "BeagleTerm.PtyHost.dll", "BeagleTerm.exe" }) Write(Source, name, name);
        Func<ProgramCopy.Steps?, string> install = which switch
        {
            "server image" => steps => ServerImage.Prepare(Source, Copies, _log.Add, steps),
            "terminal host" => steps => PtyHostRouting.Install(new PtyHostRouting.Options("unused", Source, Copies, null, []), steps),
            _ => steps => RunspaceHostLauncher.Install(new RunspaceHostLauncher.Options(4, 512, 60, Source, Copies, []), steps),
        };

        var dir = install(Held());

        Assert.Equal(ProgramCopy.RenameRetries + 1, _renames);
        Assert.Equal("content of Modules/M/M.psd1", File.ReadAllText(Path.Combine(dir, "Modules", "M", "M.psd1")));
        Assert.Equal(dir, install(Held()));
        Assert.Equal(ProgramCopy.RenameRetries + 1, _renames); // the second start found it
        Assert.Equal([dir], Directory.GetDirectories(Copies));

        // Half a copy is not one, whichever program it is for.
        File.Delete(Path.Combine(dir, ProgramCopy.DoneMarker));
        File.Delete(Path.Combine(dir, "Modules", "M", "M.psd1"));
        Assert.Equal(dir, install(Held()));
        Assert.True(File.Exists(Path.Combine(dir, "Modules", "M", "M.psd1")));
    }
}
