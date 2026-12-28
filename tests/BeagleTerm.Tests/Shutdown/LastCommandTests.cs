using BeagleTerm.SessionServer.Shutdown;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary><see cref="LastCommand"/>: what it reads off a screen, and what it leaves alone.</summary>
public sealed class LastCommandTests
{
    [Theory]
    [InlineData("me@box:~/src$ npm test\nok\nme@box:~/src$", false, "npm test")]
    [InlineData("\u001b[32mme@box\u001b[0m:\u001b[34m~\u001b[0m$ ls\na b\nme@box:~$ ", false, "ls")]
    [InlineData("[me@box src]$ make\n[me@box src]$", false, "make")]
    [InlineData("PS C:\\src> dotnet test\nPassed\nPS C:\\src>", false, "dotnet test")]
    [InlineData("C:\\src>dir\nC:\\src>", false, "dir")]
    [InlineData("(venv) me@box:~$ pytest -q\n(venv) me@box:~$", false, "pytest -q")]
    [InlineData("~/src main\n❯ cargo run\nhello\n~/src main\n❯", false, "cargo run")]
    [InlineData("me@box:~$ npm run dev\nlistening", true, "npm run dev")]
    [InlineData("me@box:~$ sleep 100", true, "sleep 100")]
    // Typed and never entered.
    [InlineData("me@box:~$ ls\nme@box:~$ rm -rf build", false, "ls")]
    [InlineData("me@box:~$ rm -rf build", false, null)]
    // Not a prompt: a comment, a sum, a page, a mail address.
    [InlineData("# a heading\n$ 5 each\n<b>x</b>\nme@box.example is here", true, null)]
    [InlineData("", false, null)]
    public void TheLastCommand(string rows, bool running, string? expected) => Assert.Equal(expected, LastCommand.In(rows, running).Command);

    [Fact]
    public void ACommandWithACredential_IsNotRepeated_AndNoOlderOneStandsInForIt() =>
        Assert.Equal((true, null), LastCommand.In("me@box:~$ ls\nme@box:~$ curl https://me:hunter2secret@example.com/x\nme@box:~$", running: false));

    [Fact]
    public void ALongOne_IsCut() => Assert.Equal(LastCommand.MaxChars + 1, LastCommand.In("me@box:~$ " + new string('a', 9).PadRight(900, '-') + "\nme@box:~$", false).Command!.Length);
}
