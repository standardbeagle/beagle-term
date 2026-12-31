using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A command run in BASH mode is judged by bash's status, PowerShell mode by PowerShell's (<see cref="BashExitStatus"/>).
/// Each case here showed ✓ in a real window while the next <c>echo $?</c> printed its real status: <c>false</c> (1), a
/// <c>grep</c> that matched nothing (1), <c>bash -c 'exit 3'</c> (3), and a failed <c>cd</c> (1) that printed
/// PowerShell's "Cannot find path" and left the folder where it was. And <c>Get-Item /nope</c> showed ✗ 4, a code an
/// earlier program had left in <c>$LASTEXITCODE</c>.
///
/// <para>The commands go through <see cref="SessionManagerInstance.TranspileBash"/> first, exactly as
/// <c>sm.exec {bashMode: true}</c> runs them.</para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class BashModeExitStatusTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("bash-status");
    private string _dir => _temp.Path;

    public void Dispose()
    {
        // A `cd` here moves the process directory too (the runspace's `Set-Location`). Left in the folder deleted below,
        // the process has no directory on Unix, and the next nested `bash -c` cannot run in this process.
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        _temp.Dispose();
    }

    private sealed class Run
    {
        public readonly List<string> Lines = [];
        public readonly List<string> Errors = [];
        public string Text => string.Join("\n", Lines.Select(l => l.TrimEnd()));
    }

    private static async Task<Run> BashAsync(SessionManagerInstance sm, string line)
    {
        var run = new Run();
        var command = sm.TranspileBash(line) ?? line;
        await sm.ExecuteAsync(command, o => { lock (run) run.Lines.Add(o.Content); },
            o => { lock (run) run.Lines.Add(o.DisplayName); },
            e => { lock (run) run.Errors.Add(e); }, bashMode: true).WaitAsync(TestTimeouts.Hang);
        return run;
    }

    private static async Task<Run> PowerShellAsync(SessionManagerInstance sm, string line)
    {
        var run = new Run();
        await sm.ExecuteAsync(line, o => { lock (run) run.Lines.Add(o.Content); },
            o => { lock (run) run.Lines.Add(o.DisplayName); },
            e => { lock (run) run.Errors.Add(e); }).WaitAsync(TestTimeouts.Hang);
        return run;
    }

    private static string FailingNativeCommand(int code) =>
        OperatingSystem.IsWindows() ? $"cmd /c exit {code}" : $"/bin/sh -c \"exit {code}\"";

    /// <summary>`x=5; echo $((x*2))` printed 0 in the window and 10 in ps-bash.</summary>
    [Theory]
    [InlineData("x=5; echo $((x*2))", "10")]
    [InlineData("X=5; echo $((X*2))", "10")]
    [InlineData("qty=5; echo $((qty*2))", "10")]
    [InlineData("export qty=5; echo $((qty*2))", "10")]
    [InlineData("qty=5; echo $((qty*2)) $qty", "10 5")]
    [InlineData("qty=5; echo $(( $qty * 2 ))", "10")]
    [InlineData("qty=5; (( qty > 3 )) && echo more", "more")]
    public async Task AVariableInArithmetic_HasItsValue(string line, string expected)
    {
        using var sm = new SessionManagerInstance("bash-arithmetic", "test");

        var run = await BashAsync(sm, line);

        Assert.True(expected == run.Text, $"{line} printed '{run.Text}' ({string.Join("; ", run.Errors)}), run as: {sm.TranspileBash(line)}");
    }

    /// <summary>What a ps-bash command writes, the session reads, and the reverse; none of it leaves the session.</summary>
    [Theory]
    [InlineData("read btv_a <<< hello; echo $btv_a", "hello")]
    [InlineData("printf -v btv_a '%03d' 7; echo $btv_a", "007")]
    [InlineData("btv_a=1; [[ -v btv_a ]] && echo set", "set")]
    [InlineData("btv_a=1; (( btv_a++ )); echo $btv_a", "2")]
    [InlineData("btv_a=1; unset btv_a; echo ${btv_a-gone}", "gone")]
    public async Task AShellVariable_IsOneVariable_InsideItsSessionOnly(string line, string expected)
    {
        using var sm = new SessionManagerInstance("bash-variables", "test");
        using var other = new SessionManagerInstance("bash-variables-other", "test");

        var run = await BashAsync(sm, line);
        var seen = await BashAsync(other, "echo \"[${btv_a-unset}]\"");

        Assert.True(expected == run.Text, $"{line} printed '{run.Text}' ({string.Join("; ", run.Errors)}), run as: {sm.TranspileBash(line)}");
        Assert.Equal("[unset]", seen.Text);
        Assert.Null(Environment.GetEnvironmentVariable("btv_a"));
    }

    [Fact]
    public async Task False_IsAFailure_AndEchoStatusAgrees()
    {
        using var sm = new SessionManagerInstance("bash-status-false", "test");

        await BashAsync(sm, "false");
        Assert.Equal(1, sm.LastExitCode);

        // `$?` still reads the previous command's status: nothing reset it before this command ran.
        var echo = await BashAsync(sm, "echo \"status=$?\"");
        Assert.Contains("status=1", echo.Text);
        Assert.Equal(0, sm.LastExitCode);

        await BashAsync(sm, "true");
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task GrepWithNoMatch_IsAFailure()
    {
        using var sm = new SessionManagerInstance("bash-status-grep", "test");
        var file = Path.Combine(_dir, "words.txt");
        await File.WriteAllTextAsync(file, "alpha\nbeta\n");
        var path = file.Replace('\\', '/');

        await BashAsync(sm, $"grep zzz '{path}'");
        Assert.Equal(1, sm.LastExitCode);

        // A match succeeds (its row may arrive as an object, so only the status is asserted).
        await BashAsync(sm, $"grep beta '{path}'");
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task ExitThreeInANestedShell_ReportsThree()
    {
        using var sm = new SessionManagerInstance("bash-status-exit3", "test");

        await BashAsync(sm, "bash -c 'exit 3'");
        Assert.Equal(3, sm.LastExitCode);

        var echo = await BashAsync(sm, "echo \"status=$?\"");
        Assert.Contains("status=3", echo.Text);
    }

    [Fact]
    public async Task AFailedCd_IsAFailure_AndStaysPut()
    {
        using var sm = new SessionManagerInstance("bash-status-cd", "test");
        var start = Directory.CreateDirectory(Path.Combine(_dir, "agnt")).FullName;
        await BashAsync(sm, $"cd '{start.Replace('\\', '/')}'");
        Assert.Equal(0, sm.LastExitCode);
        var before = sm.Cwd;

        var failed = await BashAsync(sm, "cd ../no/such/story");

        Assert.Equal(1, sm.LastExitCode);
        Assert.Equal(Path.GetFullPath(before), Path.GetFullPath(sm.Cwd));
        // The plain cd's own error, through the smart cd (SmartCdFunctions.ps1 sets the failed status).
        Assert.Contains(failed.Errors, e => e.Contains("no/such/story") || e.Contains("no\\such\\story"));

        // A good cd afterwards succeeds and moves.
        await BashAsync(sm, "cd ..");
        Assert.Equal(0, sm.LastExitCode);
        Assert.Equal(Path.GetFullPath(_dir), Path.GetFullPath(sm.Cwd));
    }

    /// <summary>
    /// A line of PowerShell cmdlets only sets no bash status: PowerShell's <c>$?</c> decides, and a code an earlier
    /// program left behind is never reported for it.
    /// </summary>
    [Fact]
    public async Task AStaleLastExitCode_NeverLeaksIntoALaterCommand()
    {
        using var sm = new SessionManagerInstance("bash-status-stale", "test");

        await BashAsync(sm, FailingNativeCommand(4));
        Assert.Equal(4, sm.LastExitCode);

        await BashAsync(sm, $"Get-Item '{Path.Combine(_dir, "nope").Replace('\\', '/')}'");
        Assert.Equal(1, sm.LastExitCode);

        await BashAsync(sm, FailingNativeCommand(4));
        await BashAsync(sm, $"Get-Item '{_dir.Replace('\\', '/')}'");
        Assert.Equal(0, sm.LastExitCode);

        // `false` left 1; a cmdlet that succeeds after it is a success, not a second failure.
        await BashAsync(sm, "false");
        await BashAsync(sm, "Write-Output ok");
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task PowerShellMode_KeepsPowerShellSemantics()
    {
        using var sm = new SessionManagerInstance("bash-status-psmode", "test");

        var failed = await PowerShellAsync(sm, $"Get-Item '{Path.Combine(_dir, "nope")}'");
        Assert.NotEmpty(failed.Errors);
        Assert.Equal(1, sm.LastExitCode);

        await PowerShellAsync(sm, "Write-Output ok");
        Assert.Equal(0, sm.LastExitCode);

        // $LASTEXITCODE is the user's in PowerShell mode: a native failure's code stays readable by the next command.
        await PowerShellAsync(sm, FailingNativeCommand(5));
        Assert.Equal(5, sm.LastExitCode);
        var read = await PowerShellAsync(sm, "\"code=$LASTEXITCODE\"");
        Assert.Contains("code=5", read.Text);
        Assert.Equal(0, sm.LastExitCode);
    }
}
