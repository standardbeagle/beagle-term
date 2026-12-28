using System.Collections.Concurrent;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The repository a test starts from: branch <c>feature</c> on top of <c>main</c>. Git builds each kind once per test host, and
/// every test gets a copy. Built for each test it took about twenty git starts to get to the test's first line, and a start is
/// dear on Windows, where the virus scanner looks at the program each time.
/// </summary>
internal static class PreparedRepo
{
    private static readonly ConcurrentDictionary<string, Lazy<string>> Made = new();

    /// <param name="folder">Where the copy goes; it is made.</param>
    /// <param name="shared">What <c>shared.txt</c> holds in the one commit of <c>main</c>.</param>
    /// <param name="settings">The repository's config, on top of what every test needs.</param>
    /// <param name="commits">Commits on <c>feature</c>: <c>a</c> adds <c>a.txt</c> with the line <c>a</c>.</param>
    public static void Copy(string folder, string shared, (string Key, string Value)[] settings, params string[] commits)
    {
        var kind = string.Join('\0', [shared, .. settings.Select(s => $"{s.Key}={s.Value}"), "", .. commits]);
        var from = Made.GetOrAdd(kind, _ => new Lazy<string>(() => Build(shared, settings, commits))).Value;

        Directory.CreateDirectory(folder);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(folder, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(folder, Path.GetRelativePath(from, file)));
        // The index knows a file by more than its content (inode, creation time): until git has looked at the copies, a command
        // that does not look by itself calls each of them changed.
        Git(folder, "update-index", "-q", "--refresh");
    }

    /// <summary>In the run's temp root, which goes with the test host.</summary>
    private static string Build(string shared, (string Key, string Value)[] settings, string[] commits)
    {
        var folder = TestTemp.CreateSubdirectory("prepared-").FullName;
        // Without git's template: its example hooks never run, and would be a dozen files more in every copy.
        Git(folder, "init", "-q", "-b", "main", "--template=");
        foreach (var name in new[] { "hooks", "info" }) Directory.CreateDirectory(Path.Combine(folder, ".git", name));
        foreach (var (key, value) in ((string, string)[])
        [
            ("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("core.autocrlf", "false"),
            .. settings,
        ]) Git(folder, "config", key, value);
        Commit("Base", "shared.txt", shared);
        Git(folder, "checkout", "-q", "-b", "feature");
        foreach (var name in commits) Commit(name, name + ".txt", name + "\n");
        // git writes loose objects read-only, and Windows then refuses to remove the temp root at exit.
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        return folder;

        void Commit(string subject, string file, string text)
        {
            File.WriteAllText(Path.Combine(folder, file), text);
            Git(folder, "add", "--", file);
            // Maintenance goes on in the background after a commit: a copy could get half of it, or its lock.
            Git(folder, "-c", "maintenance.auto=false", "commit", "-q", "-m", subject);
        }
    }

    private static void Git(string folder, params string[] args)
    {
        var (code, output) = InstalledGit.Run(folder, args);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
    }
}
