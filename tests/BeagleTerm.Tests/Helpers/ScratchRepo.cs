using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A throwaway repository on branch <c>feature</c>, one commit above nothing, that no git config of this machine reaches.</summary>
internal sealed class ScratchRepo : IDisposable
{
    private readonly TestTempDir _temp;

    public ScratchRepo(string name)
    {
        InstalledGit.SkipUnlessItPreviews();
        _temp = TestTempDir.Create(name);
        Directory.CreateDirectory(Path);
        Git("init", "-q", "-b", "main");
        foreach (var (key, value) in new[]
        {
            ("user.name", "Test"), ("user.email", "test@example.com"), ("commit.gpgsign", "false"), ("core.autocrlf", "false"),
            ("core.hooksPath", ".git/hooks"),
        }) Git("config", key, value);
        Commit("Base", ("shared.txt", "shared\n"));
        Git("checkout", "-q", "-b", "feature");
    }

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
        foreach (var (path, text) in files)
        {
            Write(path, text);
            Git("add", "--", path);
        }
        Git("commit", "-q", "--allow-empty", "-m", subject);
        return Git("rev-parse", "HEAD");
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

    public string Git(params string[] args)
    {
        var (code, output) = Run(args);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
        return output.Trim();
    }

    /// <summary>git in another folder, with the same settings.</summary>
    public string GitIn(string folder, params string[] args) => Git(["-C", folder, .. args]);

    public (int Code, string Output) Run(params string[] args)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = Path, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            // Git writes UTF-8; without this a Windows console's own code page decodes it.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["GIT_CONFIG_GLOBAL"] = Beside("no-config");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_EDITOR"] = "true";
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(TestTimeouts.Hang);
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
