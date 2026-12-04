using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// process.resolvePath: a path a terminal printed names a file relative to the program that printed
/// it. An agent started in one directory and working in another prints paths relative to the second.
/// </summary>
public class PrintedPathResolverTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\w" : "/w";
    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    [Fact]
    public void ARelativePath_IsTheFirstDirectoryWhereItExists_DeepestProcessFirst()
    {
        var files = new HashSet<string> { P("core", "track", "docs", "x.md") };
        var (path, exists) = PrintedPathResolver.Resolve(Path.Combine("docs", "x.md"),
            [P("core", "track"), P("personal", "story")], "/home/u", files.Contains);
        Assert.True(exists);
        Assert.Equal(P("core", "track", "docs", "x.md"), path);
    }

    [Fact]
    public void AFileInBoth_IsTheDeepestProcesss()
    {
        var files = new HashSet<string> { P("a", "f.ts"), P("b", "f.ts") };
        Assert.Equal(P("b", "f.ts"), PrintedPathResolver.Resolve("f.ts", [P("b"), P("a")], "/home/u", files.Contains).Path);
    }

    [Fact]
    public void ParentSegments_AreFolded()
    {
        var target = Path.GetFullPath(P("tmp", "s.md"));
        var (path, exists) = PrintedPathResolver.Resolve(Path.Combine("..", "..", "tmp", "s.md"), [P("core", "track")], "/home/u",
            p => p == target);
        Assert.True(exists);
        Assert.Equal(target, path);
    }

    [Fact]
    public void NowhereFound_AnswersTheDeepestGuess_AsNotExisting()
    {
        var (path, exists) = PrintedPathResolver.Resolve("nope.md", [P("b"), P("a")], "/home/u", _ => false);
        Assert.False(exists);
        Assert.Equal(P("b", "nope.md"), path);
    }

    [Fact]
    public void RelativeBasesAndBlanks_AreIgnored()
    {
        var (path, exists) = PrintedPathResolver.Resolve("x.md", ["", "rel", P("a")], "/home/u", p => p == P("a", "x.md"));
        Assert.True(exists);
        Assert.Equal(P("a", "x.md"), path);
    }

    [Fact]
    public void AnAbsoluteOrHomePath_IsTakenAsWritten()
    {
        var abs = P("etc", "hosts");
        Assert.Equal((abs, true), PrintedPathResolver.Resolve(abs, [P("x")], "/home/u", p => p == abs));
        var home = OperatingSystem.IsWindows() ? @"C:\Users\u" : "/home/u";
        Assert.Equal(Path.GetFullPath(Path.Combine(home, "notes.md")),
            PrintedPathResolver.Resolve("~/notes.md", [], home, _ => false).Path);
    }

    [Fact]
    public void Descendants_AreOrderedByDepth_AndBounded()
    {
        // 10 -> 11 -> 13 (claude) ; 10 -> 12 ; an unrelated 20 -> 21.
        var parents = new Dictionary<int, int> { [11] = 10, [12] = 10, [13] = 11, [21] = 20, [10] = 1 };
        Assert.Equal([10, 11, 12, 13], ProcessDirectories.DescendantsByDepth(10, parents));

        var chain = Enumerable.Range(2, 2000).ToDictionary(i => i, i => i - 1);
        Assert.Equal(512, ProcessDirectories.DescendantsByDepth(1, chain).Count);
    }

    [SkippableFact]
    public void WorkingDirectories_ReadsWhereEachProcessStands_ChildFirst()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "reads /proc");
        var top = Directory.CreateTempSubdirectory("bt-cwd-").FullName;
        var sub = Directory.CreateDirectory(Path.Combine(top, "sub")).FullName;
        using var sh = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "(cd sub && exec sleep 30) & wait" },
            WorkingDirectory = top,
        })!;
        try
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            IReadOnlyList<string> dirs = [];
            while (DateTime.UtcNow < deadline && (dirs = ProcessDirectories.WorkingDirectories(sh.Id)).Count < 2)
                Thread.Sleep(50);
            Assert.Equal([sub, top], dirs);
        }
        finally
        {
            sh.Kill(entireProcessTree: true);
            try { Directory.Delete(top, recursive: true); } catch (IOException) { }
        }
    }
}
