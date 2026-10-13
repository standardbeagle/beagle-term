using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// sshd runs an exec request in the account's login shell, which need not be POSIX. The SSH
/// bootstrap scripts are POSIX sh, so each is handed to <c>sh -c</c> as ONE quoted argument —
/// the form any login shell (bash, zsh, fish, tcsh) parses the same way.
/// </summary>
public sealed class WorkspaceLoginShellWrapTests
{
    [Fact]
    public void Script_IsHandedToShAsOneQuotedArgument()
    {
        const string script = "trap '' TERM; _SRV=\"$HOME/x\"; echo ${XDG_RUNTIME_DIR:+set}";

        var wrapped = WorkspaceConnection.WrapForLoginShell(script);

        Assert.Equal("sh -c " + PosixShell.Quote(script), wrapped);
        // Nothing of the script is left outside the quotes for the login shell to interpret:
        // the single quotes inside it are escaped, and it ends on the closing quote.
        Assert.StartsWith("sh -c '", wrapped);
        Assert.EndsWith("'", wrapped);
        Assert.Contains("'\\''", wrapped);
    }
}
