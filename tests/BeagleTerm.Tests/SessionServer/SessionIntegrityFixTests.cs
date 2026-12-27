using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A command must not run somewhere, or with tools, the pane did not ask for.
/// Wrong-directory execution (a failed cwd change swallowed) and PATH fallback (a bare native
/// command absent from the pane's PATH resolved from the daemon's).
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SessionIntegrityFixTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly TestTempDir _temp = TestTempDir.Create("integrity");
    private string _root => _temp.Path;

    public void Dispose()
    {
        _temp.Dispose();
    }

    private static async Task<(List<string> Out, List<string> Errors)> RunAsync(
        SessionManagerInstance sm, string command, string? syncCwd = null)
    {
        var output = new List<string>();
        var errors = new List<string>();
        await sm.ExecuteAsync(command, o => output.Add(o.Content), _ => { }, errors.Add, syncCwd: syncCwd)
            .WaitAsync(Bound);
        return (output, errors);
    }

    [Fact]
    public async Task AMissingDirectoryRefusesTheCommand_AndNothingIsWrittenInTheOldOne()
    {
        using var sm = new SessionManagerInstance("integrity-missing-cwd", "test");
        await RunAsync(sm, $"Set-Location -LiteralPath '{_root}'");

        var ex = await Assert.ThrowsAsync<CwdSyncException>(() =>
            RunAsync(sm, "Set-Content -Path marker.txt -Value x", syncCwd: Path.Combine(_root, "missing-project")));

        Assert.Contains("The command was not run", ex.Message);
        Assert.False(File.Exists(Path.Combine(_root, "marker.txt")));
        Assert.Equal(Path.GetFullPath(_root), Path.GetFullPath(sm.Cwd), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task ADirectoryNamedWithBracketsIsEnteredLiterally()
    {
        using var sm = new SessionManagerInstance("integrity-bracket-cwd", "test");
        var project = Directory.CreateDirectory(Path.Combine(_root, "[project]")).FullName;

        var run = await RunAsync(sm, "Set-Content -LiteralPath marker.txt -Value x", syncCwd: project);

        Assert.True(File.Exists(Path.Combine(project, "marker.txt")),
            $"cwd={sm.Cwd}; errors={string.Join('|', run.Errors)}; out={string.Join('|', run.Out)}");
        Assert.Null(sm.SyncCwdFromClient(_root));
    }

    [Fact]
    public async Task SyncingToAMissingDirectoryReportsWhy_InsteadOfSucceedingSilently()
    {
        using var sm = new SessionManagerInstance("integrity-sync-report", "test");

        Assert.NotNull(sm.SyncCwdFromClient(Path.Combine(_root, "gone")));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ABareNativeCommandAbsentFromThePanesPathFailsLookup()
    {
        using var sm = new SessionManagerInstance("integrity-path", "test");
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty-path")).FullName;
        // Not whoami/uname/printenv: ps-bash defines or aliases those (printenv -> Invoke-BashEnv),
        // so they never reach native lookup — and their rows arrive as objects, not text, so this
        // test failed on Linux at "before" for a reason unrelated to PATH. getconf is not shadowed.
        var tool = OperatingSystem.IsWindows() ? "hostname.exe" : "getconf PAGESIZE";

        var before = await RunAsync(sm, tool);
        Assert.Empty(before.Errors);
        // Seen once on a Windows CI runner: no output and no error. The exit codes tell a tool that failed
        // from output lost on the way; LASTEXITCODE unset means the tool never ran.
        Assert.True(before.Out.Count > 0,
            $"{tool} gave no output and no error; LastExitCode={sm.LastExitCode} "
            + $"LASTEXITCODE={sm.GetRunspace().SessionStateProxy.GetVariable("LASTEXITCODE") ?? "unset"} "
            + $"launcher={sm.Env.DiffersFromProcess}");

        await RunAsync(sm, $"$env:PATH = '{empty}'");
        var after = await RunAsync(sm, tool);

        Assert.True(after.Errors.Count > 0 && after.Out.Count == 0,
            $"errors={string.Join('|', after.Errors)}; out={string.Join('|', after.Out)}");
    }
}
