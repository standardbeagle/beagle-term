using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// No <c>Debug.Write*</c> / <c>Debug.Print</c> / <c>Trace.Write*</c> / <c>Trace.Trace*</c> in <c>src/**/*.cs</c>.
/// <para>
/// Release builds compile <c>Debug.*</c> out, so a failure noted that way never reached the log of the app a user
/// runs; and a Debug build on Linux and macOS sends it to syslog when no debugger is attached (with the emulator's
/// notes, ~680 journal lines a gate run on a CI runner, 2026-12-21). A failure a caller cannot be told about goes to
/// the process's own log: <c>CoreLog.Note</c> in BeagleTerm.Core, <c>DiagnosticLog</c> in the GUI, <c>ServerLog</c>
/// in the daemon. The vendored emulator has its own switch (<c>XTermTrace</c>) and is not scanned here. Comments and
/// strings are stripped first, so prose that names the API does not count.
/// </para>
/// </summary>
public class DebugWriteLineInvariantTests
{
    private static readonly Regex Forbidden = new(
        @"\b(?:Debug\s*\.\s*(?:Write\w*|Print)|Trace\s*\.\s*(?:Write\w*|Trace\w+))\s*\(", RegexOptions.Compiled);

    [Theory]
    [InlineData("System.Diagnostics.Debug.WriteLine(x);", true)]
    [InlineData("Debug.Print(\"a\");", true)]
    [InlineData("Trace.TraceError(\"a\");", true)]
    [InlineData("Debug.Assert(ok);", false)]
    [InlineData("CoreLog.Note(\"X\", m);", false)]
    [InlineData("// was Debug.WriteLine(m)", false)]
    [InlineData("var s = \"Debug.WriteLine(\";", false)]
    public void The_pattern_matches_writes_only_in_code(string line, bool hit) =>
        Assert.Equal(hit, Forbidden.IsMatch(SourceStrippers.CSharp(line).Skeleton));

    [Fact]
    public void Src_writes_no_debug_or_trace_output()
    {
        var root = RepoRoot();
        var src = Path.Combine(root, "src");
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/") || rel.Contains("/obj/") || rel.Contains("/node_modules/"))
                continue;
            var lines = SourceStrippers.CSharp(File.ReadAllText(file)).Skeleton.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (Forbidden.IsMatch(lines[i]))
                    hits.Add($"{rel}:{i + 1}");
        }
        Assert.True(hits.Count == 0,
            "Debug/Trace output in src (gone in Release, syslog in a Unix Debug build): use CoreLog.Note, DiagnosticLog or ServerLog:\n  "
            + string.Join("\n  ", hits));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
