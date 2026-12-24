using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every timer and thread-pool work item in <c>src/</c> runs behind <c>CallbackGuard</c>: an exception that leaves one
/// ends the process, in the session server with every terminal in it.
/// <para>
/// The call that makes the callback must hold <c>CallbackGuard.ForTimer(...)</c>, <c>CallbackGuard.Run(...)</c> or a
/// guard's <c>…Guard.Invoke(...)</c>. A callback that handles its own errors is listed, with why, in
/// <c>tools/lint/callback-guard-allowlist.txt</c>.
/// </para>
/// </summary>
public class CallbackGuardInvariantTests
{
    private const string Allowlist = "tools/lint/callback-guard-allowlist.txt";

    private static readonly Regex Makes = new(
        @"(?<!\bITimer\s)\b(?:new\s+(?:System\.Threading\.|System\.Timers\.)?Timer|CreateTimer|(?:Unsafe)?QueueUserWorkItem|RegisterWaitForSingleObject)\s*(?:<[^>()]*>)?\s*\(|\bTimer\??\s+\w+\s*=\s*new\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex Guarded = new(
        @"\bCallbackGuard\s*\.\s*(?:ForTimer|Run)\s*\(|Guard\s*\.\s*Invoke\s*\(", RegexOptions.Compiled);

    [Theory]
    [InlineData("_t = new Timer(_ => Tick(), null, a, b);", true)]
    [InlineData("_t = _time.CreateTimer(_ => Tick(), null, a, b);", true)]
    [InlineData("ThreadPool.QueueUserWorkItem(_ => Tick());", true)]
    [InlineData("private Timer _t = new(_ => Tick());", true)]
    [InlineData("_t = new Timer(CallbackGuard.ForTimer(\"x\", log, Tick), null, a, b);", false)]
    [InlineData("_t = _time.CreateTimer(_ =>\n    _tickGuard.Invoke(() => Tick()), null, a, b);", false)]
    [InlineData("// new Timer(_ => Tick())", false)]
    [InlineData("public override ITimer CreateTimer(TimerCallback c, object? s, TimeSpan d, TimeSpan p) => x;", false)]
    public void The_scan_finds_unguarded_callbacks(string code, bool hit) =>
        Assert.Equal(hit, Unguarded(code).Any());

    [Fact]
    public void Src_starts_no_callback_that_can_end_the_process()
    {
        var root = RepoRoot();
        var allowed = File.ReadAllLines(Path.Combine(root, Allowlist))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split("  #", 2)[0].Trim())
            .ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/") || rel.Contains("/obj/") || rel.Contains("/node_modules/")
                || rel.EndsWith("/CallbackGuard.cs", StringComparison.Ordinal))
                continue;
            foreach (var line in Unguarded(File.ReadAllText(file)))
            {
                var key = $"{rel}::{line}";
                if (allowed.Contains(key)) used.Add(key);
                else hits.Add(key);
            }
        }
        Assert.True(hits.Count == 0,
            "A timer or work item whose exception would end the process. Wrap it in CallbackGuard, or, if it handles "
            + $"every error itself, add to {Allowlist} with the reason:\n  " + string.Join("\n  ", hits));
        var stale = allowed.Except(used).ToList();
        Assert.True(stale.Count == 0, $"Entries in {Allowlist} that match nothing; delete them:\n  " + string.Join("\n  ", stale));
    }

    /// <summary>The first line, trimmed, of each callback-making call with no guard inside its parentheses.</summary>
    private static IEnumerable<string> Unguarded(string source)
    {
        source = source.Replace("\r\n", "\n");
        var code = SourceStrippers.CSharp(source).Skeleton;
        foreach (Match m in Makes.Matches(code))
        {
            var end = m.Index + m.Length; // just past the opening parenthesis
            for (var depth = 1; end < code.Length && depth > 0; end++)
                depth += code[end] == '(' ? 1 : code[end] == ')' ? -1 : 0;
            if (Guarded.IsMatch(code[m.Index..end])) continue;
            var from = source.LastIndexOf('\n', m.Index) + 1;
            var to = source.IndexOf('\n', m.Index);
            yield return source[from..(to < 0 ? source.Length : to)].Trim();
        }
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
