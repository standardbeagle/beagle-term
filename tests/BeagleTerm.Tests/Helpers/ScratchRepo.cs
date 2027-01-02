using BeagleTerm.PowerShell.Git;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A throwaway repository on branch <c>feature</c>, one commit above nothing, that no git config of this machine reaches.</summary>
internal sealed class ScratchRepo : IDisposable
{
    private readonly TestTempDir _temp;

    /// <param name="name">Helps a reader of a leftover.</param>
    /// <param name="commits">Commits on <c>feature</c>: <c>a</c> adds <c>a.txt</c> with the line <c>a</c>.</param>
    public ScratchRepo(string name, params string[] commits) : this(name, commits.Select(c => PreparedCommit.On("feature", c))) { }

    /// <param name="commits">On top of the one of <c>main</c>, which has <c>shared.txt</c>.</param>
    public ScratchRepo(string name, IEnumerable<PreparedCommit> commits)
    {
        InstalledGit.SkipUnlessItPreviews();
        _temp = TestTempDir.Create(name);
        PreparedCommit[] all = [PreparedCommit.Base("shared\n"), .. commits];
        var hashes = PreparedRepo.Copy(Path, "feature", [("core.hooksPath", ".git/hooks")], all);
        foreach (var (commit, hash) in all.Zip(hashes)) _hashes[commit.Subject] = hash;
    }

    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

    /// <summary>The hash of a commit that was there when the test began or that <see cref="Commit"/> made, by its subject.</summary>
    public string HashOf(string subject) => _hashes[subject];

    public string Path => System.IO.Path.Combine(_temp.Path, "repo");
    public string Beside(string name) => System.IO.Path.Combine(_temp.Path, name);

    public void Dispose()
    {
        // git writes loose objects read-only; Windows refuses those on delete.
        foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        _temp.Dispose();
    }

    public void Write(string path, string text) => File.WriteAllText(System.IO.Path.Combine(Path, path), text);

    public string Commit(string subject, params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files) Write(path, text);
        if (files.Length > 0) Git(["add", "--", .. files.Select(f => f.Path)]);
        // "[feature 1234...] subject", and "(root-commit)" can stand before the hash.
        return _hashes[subject] = Git("-c", "core.abbrev=no", "commit", "--allow-empty", "-m", subject).Split(']')[0].Split(' ')[^1];
    }

    /// <summary>A hook that git runs with <c>sh</c>.</summary>
    public void Hook(string name, string script)
    {
        var file = System.IO.Path.Combine(Path, ".git", "hooks", name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "#!/bin/sh\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>For a filter: what kills the git that runs it, in the middle of the checkout of an Apply.</summary>
    /// <remarks>To the <c>sh</c> of Git for Windows its parent has no process id, so there it is the one that names the commit.</remarks>
    public string KillsTheApply()
    {
        if (!OperatingSystem.IsWindows()) return "kill -9 $PPID";
        var script = Beside("kill.ps1");
        File.WriteAllText(script, """
            param([Parameter(Mandatory)][ValidateLength(40, 64)][string]$Commit)
            Get-CimInstance Win32_Process -Filter "Name = 'git.exe'" | Where-Object { $_.CommandLine -like "*$Commit*" } |
                ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
            """);
        return $"powershell -NoProfile -ExecutionPolicy Bypass -File '{script.Replace('\\', '/')}' \"$(git for-each-ref '--format=%(objectname)' {GitHistoryApplyService.ApplyingRefs})\"";
    }

    /// <summary>Where a branch is, for what a test hands in. What it checks it asks git.</summary>
    public string TipOf(string branch) => File.ReadAllText(System.IO.Path.Combine(Path, ".git", "refs", "heads", branch)).Trim();

    public string Git(params string[] args)
    {
        var (code, output) = Run(args);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
        return output.Trim();
    }

    /// <summary>git in another folder, with the same settings.</summary>
    public string GitIn(string folder, params string[] args) => Git(["-C", folder, .. args]);

    public (int Code, string Output) Run(params string[] args) => InstalledGit.Run(Path, args);
}
