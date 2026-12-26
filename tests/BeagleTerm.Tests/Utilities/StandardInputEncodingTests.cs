using System.Security.Cryptography;
using System.Text;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Review;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.ProcessStdin;

/// <summary>
/// Text written to a program's stdin arrives as UTF-8 without a byte order mark. Left unset, .NET takes the
/// console's code page on Windows, which drops or replaces what it does not have; these fail there only.
/// The program is git, which every machine that runs the suite has: it hashes, or says back, the bytes it read.
/// </summary>
public sealed class StandardInputEncodingTests : IDisposable
{
    // In the usual Windows code pages (ï), in some (ő), in none (日, 🦴).
    private const string Text = "naïve ő 日本 🦴";

    private readonly TestTempDir _temp = TestTempDir.Create("stdin-utf8");
    private string Repo => _temp.Path;

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            _temp.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the run's temp root goes with the run
    }

    private static readonly string[] HashStdin = ["hash-object", "--stdin"];

    /// <summary>What <c>git hash-object --stdin</c> prints for the UTF-8 bytes of <paramref name="text"/>.</summary>
    private static string BlobId(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {body.Length}\0"), .. body]));
    }

    private async Task<string> Git(string? stdin, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git", args, CancellationToken.None, new ProcessRunner.Options
        {
            WorkingDirectory = Repo, Timeout = TestTimeouts.Hang, OutputEncoding = Encoding.UTF8, NullStandardInput = true, StandardInput = stdin,
        });
        Assert.True(r.ExitCode == 0, $"git {args[0]}: {r.Stderr}");
        return r.Stdout;
    }

    private async Task InitAsync()
    {
        await Git(null, "init", "-q");
        foreach (var (key, value) in new[] { ("user.email", "t@example.com"), ("user.name", "t"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
            await Git(null, "config", key, value);
        File.WriteAllText(Path.Combine(Repo, "a.txt"), "one\ntwo\n");
        await Git(null, "add", ".");
        await Git(null, "commit", "-q", "-m", "init");
    }

    [Fact]
    public async Task ProcessRunner_WritesUtf8WithoutAByteOrderMark()
        => Assert.Equal(BlobId(Text), (await Git(Text, HashStdin)).Trim());

    [Fact]
    public async Task ACommitMessageOnStdin_IsKeptAsWritten()
    {
        await InitAsync();
        var commit = (await Git(Text + "\n", "commit-tree", "HEAD^{tree}", "-F", "-")).Trim();
        Assert.Equal(Text, (await Git(null, "log", "-1", "--format=%B", commit)).Trim());
    }

    [Fact]
    public async Task StageHunk_StagesTheTextOfTheFile()
    {
        await InitAsync();
        var changed = $"one\n{Text}\n";
        File.WriteAllText(Path.Combine(Repo, "a.txt"), changed);

        var result = await new GitStatusService().StageHunk(Repo, await Git(null, "diff")).WaitAsync(TestTimeouts.Hang);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(changed, await Git(null, "show", ":a.txt"));
    }

    [Fact]
    public async Task AnIgnoredFile_IsFoundByItsOwnName()
    {
        await InitAsync();
        File.WriteAllText(Path.Combine(Repo, ".gitignore"), "/日本.txt\n/naïve*\n");
        var probe = new ProjectProbe();

        Assert.True(await probe.AllIgnoredAsync(Repo, ["日本.txt", "naïve 🦴.txt"], CancellationToken.None));
        Assert.False(await probe.AllIgnoredAsync(Repo, ["ő.txt"], CancellationToken.None));
    }

    [Fact]
    public async Task AChangedFile_IsNamedAsItIs()
    {
        await InitAsync();
        File.WriteAllText(Path.Combine(Repo, "naïve 日本.txt"), "x");

        Assert.Equal(["naïve 日本.txt"], await new ProjectProbe().ChangedFilesAsync(Repo, CancellationToken.None));
    }

    [Fact]
    public async Task AFleetScript_ArrivesAsUtf8()
        => Assert.Equal(BlobId(Text), (await ProcChain.RunShAsync("git", HashStdin, Text, TestTimeouts.Hang, CancellationToken.None))?.Trim());

    [Fact]
    public async Task AFleetProgram_GetsUtf8()
    {
        using var process = TmanExec.Start("git", HashStdin);
        Assert.NotNull(process);
        await process.StandardInput.WriteAsync(Text);
        process.StandardInput.Close();
        Assert.Equal(BlobId(Text), (await process.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang)).Trim());
    }

    [Fact]
    public async Task AQuestionForTheModel_ArrivesAsUtf8()
    {
        // The alias ends in a comment, so the CLI's own arguments that follow are not git's.
        var model = new ClaudeCliStateModel("git", "any", () => null, timeout: TestTimeouts.Hang,
            leading: ["-c", "alias.ask=!git hash-object --stdin #", "ask"]);
        Assert.Equal(BlobId(Text), (await model.AskAsync("system", Text, CancellationToken.None))?.Trim());
    }

    [Fact]
    public async Task AMessageToAnAgent_ArrivesAsUtf8()
    {
        await InitAsync();
        using var session = new SessionServer.AiSession("s", "git", ["cat-file", "--batch-check"], Repo);
        var line = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OutputReceived += (_, text) => line.TrySetResult(text);
        session.Start();

        session.Write(Text + "\n");

        Assert.Equal(Text + " missing", await line.Task.WaitAsync(TestTimeouts.Hang)); // git repeats the name it was asked for
    }
}
