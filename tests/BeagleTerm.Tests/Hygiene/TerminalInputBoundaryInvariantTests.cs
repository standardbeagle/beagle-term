using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Every write into a process's terminal goes through <c>TerminalInputWriter</c>, the daemon's one owner
/// of the guards (activity gate, agent-prompt rule, holder and consent, the user's draft, one-line
/// sanitising, encoding, write failures). This fails on a call to <c>WriteInput(</c> or
/// <c>WriteTurnStart(</c> anywhere else under <c>src/</c>, with comments and strings stripped, so a new
/// writer cannot skip them by calling the process directly.
///
/// <para>Allowed: the writer itself, and the classes that define the methods. <see cref="Allowlist"/>
/// holds what must stay outside, keyed by file and normalized statement (never a line number), with why.
/// An entry that no longer matches fails too, so the list only shrinks.</para>
/// </summary>
public class TerminalInputBoundaryInvariantTests
{
    private static readonly Regex DirectWrite = new(@"\b(WriteInput|WriteInputUnless|WriteTurnStart)\s*\(", RegexOptions.Compiled);

    /// <summary>Files that own the write: the writer, and the process classes defining it.</summary>
    private static readonly HashSet<string> Owners = new(StringComparer.Ordinal)
    {
        "src/BeagleTerm.SessionServer/TerminalInputWriter.cs",
        "src/BeagleTerm.SessionServer/ManagedProcess.cs",
        "src/BeagleTerm.SessionServer/ManagedProcess.Input.cs",
        "src/BeagleTerm.SessionServer/ManagedSession.cs",
    };

    /// <summary><c>&lt;relpath&gt;::&lt;normalized line&gt;</c> → why it may stay.</summary>
    private static readonly Dictionary<string, string> Allowlist = new(StringComparer.Ordinal)
    {
        ["src/BeagleTerm.SessionServer/SessionRpcHandler.cs::session.WriteInput(data);"] =
            "session.input writes to a ManagedSession (the session.* id-space), which has no activity classifier and " +
            "no draft tracker; its one guard, OwnershipGuard.RefuseIfForeignAsync, is applied right before it.",
    };

    [Fact]
    public void NothingWritesIntoATerminal_ButTheInputWriter()
    {
        var root = RepoRoot();
        var found = new List<(string Key, string Where)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)) continue;
            if (Owners.Contains(rel)) continue;
            var src = File.ReadAllText(file);
            var stripped = SourceStrippers.CSharp(src);
            var codeLines = stripped.Code.Split('\n');
            var skeletonLines = stripped.Skeleton.Split('\n');
            for (var i = 0; i < skeletonLines.Length; i++)
            {
                if (!DirectWrite.IsMatch(skeletonLines[i])) continue;
                var normalized = Regex.Replace(codeLines[i].Trim(), @"\s+", " ");
                found.Add(($"{rel}::{normalized}", $"{rel}:{i + 1}: {normalized}"));
            }
        }

        var fresh = found.Where(f => !Allowlist.ContainsKey(f.Key)).Select(f => f.Where).ToList();
        var stale = Allowlist.Keys.Where(k => found.All(f => f.Key != k)).ToList();
        Assert.True(fresh.Count == 0,
            "A direct terminal write outside TerminalInputWriter skips its guards (activity, agent prompt, holder and " +
            "consent, the user's draft, sanitising). Call ProcessRpcHandler.Input.WriteAsync with an InputPolicy instead:\n  "
            + string.Join("\n  ", fresh));
        Assert.True(stale.Count == 0, "Allowlist entries that no longer match (delete them):\n  " + string.Join("\n  ", stale));
    }

    [Fact]
    public void TheScan_SeesADirectWrite_AndNotOneInACommentOrString()
    {
        Assert.Matches(DirectWrite, SourceStrippers.CSharp("x.WriteInput(data);").Skeleton);
        Assert.DoesNotMatch(DirectWrite, SourceStrippers.CSharp("// x.WriteInput(data);").Skeleton);
        Assert.DoesNotMatch(DirectWrite, SourceStrippers.CSharp("var s = \"WriteInput(\";").Skeleton);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
