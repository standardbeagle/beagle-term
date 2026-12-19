using System.Management.Automation;
using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer;

/// <summary>
/// How a command run in BASH mode ended: the one rule behind its ✓/✗ and its exit code.
///
/// <para>
/// ps-bash keeps bash's status in <c>$LASTEXITCODE</c> and nowhere else. <c>false</c>, a <c>grep</c> that matched
/// nothing, <c>bash -c 'exit 3'</c> and a failed <c>cd</c> all set it nonzero and leave PowerShell's <c>$?</c> true:
/// a ps-bash builtin is a cmdlet or a sub-expression that succeeded at being run. ps-bash itself reads the status that
/// way (<c>a &amp;&amp; b</c> is emitted as <c>-not $? -or $global:LASTEXITCODE -ne 0</c>, <c>$?</c> as
/// <c>$global:LASTEXITCODE</c>). The PowerShell rule, which trusts <c>$?</c> first, therefore reported every one of
/// those as success while the next <c>echo $?</c> printed 1, 1, 3 and 1.
/// </para>
/// <para>
/// So in bash mode: if anything in this command SET <c>$LASTEXITCODE</c> (a ps-bash builtin, a native program, an
/// emitted <c>exit N</c>), that value is the status, whatever <c>$?</c> says; a ps-bash command that wrote a warning
/// and exited 0 is a success here, and the error record is <see cref="CommandFailureVerdict"/>'s to report. If
/// nothing set it — a line of PowerShell cmdlets only, such as <c>Get-Item /nope</c> — there is no bash status, and
/// PowerShell's <c>$?</c> decides: 0 or 1.
/// </para>
/// <para>
/// "Set in this command" is told by identity, not value. A plain reset to 0 before each command would end the leak
/// of a stale code from an earlier program (which showed <c>Get-Item /nope</c> as ✗ 4), but it would also break
/// <c>echo $?</c>, which reads <c>$LASTEXITCODE</c> and must print the PREVIOUS command's status. Instead
/// <see cref="Mark"/> stores the same value in a box only this class holds; every writer — PowerShell for a native
/// program, ps-bash's cmdlets, emitted assignments — stores a box of its own, so the variable still holding the mark
/// afterwards means nobody wrote it. After the command the variable is left holding the status reported, so the next
/// <c>echo $?</c> agrees with the badge.
/// </para>
/// <para>PowerShell mode does not come here: its <c>$LASTEXITCODE</c> is the user's, with PowerShell's meaning.</para>
/// </summary>
internal static class BashExitStatus
{
    public const string Variable = "LASTEXITCODE";

    /// <summary>
    /// Stores the current <c>$LASTEXITCODE</c> (0 when it holds none) back in a fresh box and returns that box: what
    /// <see cref="Read"/> compares against. The value is unchanged, so the command's <c>echo $?</c> still reads it.
    /// </summary>
    public static object Mark(PowerShellHost host)
    {
        object mark = CodeOf(host.GetVariable(Variable)) ?? 0;
        host.SetVariable(Variable, mark);
        return mark;
    }

    /// <summary>
    /// The command's status. <paramref name="current"/> is <c>$LASTEXITCODE</c> after it ran;
    /// <paramref name="succeeded"/> is its captured <c>$?</c>, or null when the command ended before the capture ran
    /// (a top-level <c>exit</c> or <c>return</c>).
    /// </summary>
    public static int Read(object mark, object? current, bool? succeeded)
    {
        if (!ReferenceEquals(mark, current) && CodeOf(current) is { } code)
            return code;
        return succeeded == true ? 0 : 1;
    }

    /// <summary>Runs <see cref="Read"/> and leaves <c>$LASTEXITCODE</c> holding its answer.</summary>
    public static int Settle(PowerShellHost host, object mark, bool? succeeded)
    {
        var status = Read(mark, host.GetVariable(Variable), succeeded);
        host.SetVariable(Variable, status);
        return status;
    }

    private static int? CodeOf(object? value) =>
        (value is PSObject wrapped ? wrapped.BaseObject : value) is int code ? code : null;
}
