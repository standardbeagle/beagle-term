namespace BeagleTerm.Tests.Perf;

/// <summary>
/// Where a probe keeps its numbers after the run: <c>test-results/perf/&lt;name&gt;</c> in the tree
/// (gitignored), because a passing test's output is not kept. Never the shared temp directory (R9 in
/// <c>.claude/rules/test-hygiene.md</c>): a fixed name there is shared by every run on the machine. Outside
/// a source tree (no <c>BeagleTerm.sln</c> above the test output) the numbers are in the test output only.
/// </summary>
internal static class ProbeReport
{
    private static readonly string? Dir = RepoRoot() is { } repo ? Path.Combine(repo, "test-results", "perf") : null;

    /// <summary>The report file's path, or null when there is no tree to keep it in.</summary>
    public static string? PathOf(string name) => Dir is null ? null : Path.Combine(Dir, name);

    public static void Append(string name, IEnumerable<string> lines) => Write(name, path => File.AppendAllLines(path, lines));

    public static void Replace(string name, string text) => Write(name, path => File.WriteAllText(path, text));

    private static void Write(string name, Action<string> write)
    {
        if (PathOf(name) is not { } path) return;
        try
        {
            Directory.CreateDirectory(Dir!);
            write(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the test output has it */ }
    }

    private static string? RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        return null;
    }
}
