using System.Collections.Concurrent;
using System.Text;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A commit that is there before a test begins. A file without a text is deleted.</summary>
internal sealed record PreparedCommit(string Branch, string Subject, params (string Path, string? Text)[] Files)
{
    /// <summary>For the first one of a branch: the subject of the commit it begins at, if not the first of all.</summary>
    public string? From { get; init; }
    public static PreparedCommit Base(string shared) => new("main", "Base", ("shared.txt", shared));
    /// <summary><c>a</c> adds <c>a.txt</c> with the line <c>a</c>.</summary>
    public static PreparedCommit On(string branch, string name) => new(branch, name, (name + ".txt", name + "\n"));
}

/// <summary>
/// The repository a test starts from, with one of its branches checked out. Git builds each kind once per test host, all commits
/// in one go, and every test gets a copy. Built for each test it took git two starts for a commit, and a start is dear on Windows,
/// where the virus scanner looks at the program each time.
/// </summary>
internal static class PreparedRepo
{
    private static readonly ConcurrentDictionary<string, Lazy<(string Folder, string[] Hashes)>> Made = new();

    /// <param name="folder">Where the copy goes; it is made.</param>
    /// <param name="branch">The one that is checked out.</param>
    /// <param name="settings">The repository's config, on top of what every test needs.</param>
    /// <returns>The hash of each of <paramref name="commits"/>.</returns>
    public static IReadOnlyList<string> Copy(string folder, string branch, (string Key, string Value)[] settings, params PreparedCommit[] commits)
    {
        var kind = string.Join('\0', [branch, .. settings.Select(s => $"{s.Key}={s.Value}"),
            .. commits.SelectMany(c => new[] { "", c.Branch, c.Subject, c.From ?? "" }.Concat(c.Files.Select(f => $"{f.Path}\u0001{f.Text ?? "\u0002"}")))]);
        var (from, hashes) = Made.GetOrAdd(kind, _ => new(() => Build(branch, settings, commits))).Value;

        CopyTree(from, folder);
        // Here and not in the prepared one: the index knows a file by more than its content (inode, creation time), and would
        // call each copy changed.
        Git(folder, null, "reset", "-q", "--hard");
        return hashes;
    }

    /// <summary>A repository without a commit.</summary>
    private static readonly Lazy<string> Empty = new(() =>
    {
        var folder = TestTemp.CreateSubdirectory("prepared-").FullName;
        // Without git's template: its example hooks never run, and would be a dozen files more in every copy.
        Git(folder, null, "init", "-q", "--template=");
        foreach (var name in new[] { "hooks", "info" }) Directory.CreateDirectory(Path.Combine(folder, ".git", name));
        return folder;
    });

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    /// <summary>In the run's temp root, which goes with the test host.</summary>
    private static (string Folder, string[] Hashes) Build(string branch, (string Key, string Value)[] settings, PreparedCommit[] commits)
    {
        var folder = TestTemp.CreateSubdirectory("prepared-").FullName;
        CopyTree(Empty.Value, folder);
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), $"ref: refs/heads/{branch}\n");
        (string Key, string Value)[] all =
            [("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("core.autocrlf", "false"), .. settings];
        File.AppendAllLines(Path.Combine(folder, ".git", "config"), all.Select(s => s.Key.Split('.') is var key ? $"[{key[0]}]\n\t{key[1]} = {s.Value}" : ""));

        var marks = Path.Combine(folder, ".git", "marks");
        Git(folder, History(branch, commits), "-c", "fastimport.unpackLimit=0", "fast-import", "--quiet", "--export-marks=" + marks);
        // ":<number of the commit> <hash>".
        var hashes = File.ReadLines(marks).Select(l => l.Split(' ')).OrderBy(l => int.Parse(l[0][1..])).Select(l => l[1]).ToArray();
        File.Delete(marks);
        // git writes its objects read-only, and Windows then refuses to remove the temp root at exit.
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        return (folder, hashes);
    }

    /// <summary>What <c>git fast-import</c> reads.</summary>
    private static string History(string branch, PreparedCommit[] commits)
    {
        var text = new StringBuilder();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var begun = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < commits.Length; i++)
        {
            var (on, subject, files) = commits[i];
            var from = commits[i].From is { } first ? Array.FindIndex(commits, c => c.Subject == first) + 1 : 1;
            text.Append($"commit refs/heads/{on}\nmark :{i + 1}\ncommitter Test <test@example.com> {now} +0000\n{Data(subject + "\n")}");
            if (begun.Add(on) && i > 0) text.Append($"from :{from}\n");
            foreach (var (path, content) in files) text.Append(content is null ? $"D {path}\n" : $"M 100644 inline {path}\n{Data(content)}");
        }
        if (!begun.Contains(branch)) text.Append($"reset refs/heads/{branch}\nfrom :1\n");
        return text.ToString();

        static string Data(string content) => $"data {Encoding.UTF8.GetByteCount(content)}\n{content}\n";
    }

    private static void Git(string folder, string? input, params string[] args)
    {
        var (code, output) = InstalledGit.Run(folder, args, input: input);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
    }
}
