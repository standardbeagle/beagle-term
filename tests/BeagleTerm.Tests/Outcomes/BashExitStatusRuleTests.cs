using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Outcomes;

/// <summary>
/// <see cref="BashExitStatus.Read"/> as a pure rule (the runspace cases are in <c>BashModeExitStatusTests</c>): a
/// status written during the command is bash's answer whatever <c>$?</c> says; none written means PowerShell's
/// <c>$?</c> decides; the mark is recognised by identity, so a writer storing the same VALUE still counts as writing.
/// </summary>
public class BashExitStatusRuleTests
{
    [Theory]
    [InlineData(1, true, 1)]   // false, grep with no match: $? true, the status says 1
    [InlineData(3, true, 3)]   // bash -c 'exit 3'
    [InlineData(2, false, 2)]  // ls /missing: both agree
    [InlineData(0, false, 0)]  // a ps-bash command that warned and exited 0: success, the error record is reported apart
    [InlineData(3, null, 3)]   // an emitted `exit 3` ended the line before the capture ran
    public void AStatusWrittenDuringTheCommand_IsTheAnswer(int written, bool? succeeded, int expected)
    {
        object mark = 0;
        object current = written;
        Assert.Equal(expected, BashExitStatus.Read(mark, current, succeeded));
    }

    [Theory]
    [InlineData(true, 0)]   // Write-Output ok
    [InlineData(false, 1)]  // Get-Item /nope: never a stale code from an earlier program
    [InlineData(null, 1)]   // a raw `exit` / `return` that ended the line: never reported as success
    public void NothingWritten_PowerShellsSuccessDecides(bool? succeeded, int expected)
    {
        object mark = 4; // a stale code an earlier program left
        Assert.Equal(expected, BashExitStatus.Read(mark, mark, succeeded));
    }

    [Fact]
    public void TheSameValueWrittenAgain_StillCountsAsWritten()
    {
        object mark = 1;
        object rewritten = 1; // a fresh box: `false` after `false`
        Assert.Equal(1, BashExitStatus.Read(mark, rewritten, succeeded: true));
    }

    [Fact]
    public void AWrappedStatus_IsRead()
    {
        object mark = 0;
        Assert.Equal(5, BashExitStatus.Read(mark, System.Management.Automation.PSObject.AsPSObject(5), succeeded: true));
    }

    [Theory]
    [InlineData("cd ../no/such/story")]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("exit 3")]
    public void ABuiltinTheTranspilerWritesInline_IsTranspiled(string line)
    {
        // These carry no Invoke-Bash call, and ran as ps-bash's module-mode aliases instead: a failed cd then
        // reported 0. Their inline `$global:LASTEXITCODE = N` is the evidence.
        var transpiled = PowerShellHost.TranspileBashStatic(line);
        Assert.NotNull(transpiled);
        Assert.Contains("$global:LASTEXITCODE", transpiled);
    }

    [Theory]
    [InlineData("$global:LASTEXITCODE = 0")]
    [InlineData("$global:LASTEXITCODE = 3; Get-Item x")]
    public void APowerShellAssignmentToTheStatus_IsStillNotTranspiled(string line)
    {
        Assert.Null(PowerShellHost.TranspileBashStatic(line));
    }
}
