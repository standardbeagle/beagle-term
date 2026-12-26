using System.Management.Automation;
using System.Security;
using System.Text;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// Terminals on another computer while the connection to it is cut, silent or loses answers.
/// Model: tests/Statewalk/models/checked/remote-terminal-holder.kdl.
/// </summary>
public sealed class RemoteTerminalConnectionTests : IAsyncLifetime
{
    private readonly FakeRemoteTarget _target = new();
    private RemoteTerminalConnection _connection = null!;

    public Task InitializeAsync()
    {
        _connection = new RemoteTerminalConnection("host", _ => { }, new CompressedTimeProvider(10));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private async Task<RemotePtyConnection> OpenAsync()
    {
        await _connection.ConnectAsync(() => _target, null, CancellationToken.None);
        return await _connection.OpenAsync("cmd.exe", null, 80, 24, CancellationToken.None);
    }

    private static Task Until(Func<bool> what) => EventWaiters.WaitForConditionAsync(what, TestTimeouts.Hang);

    private static async Task<string> ReadAsync(IPtyConnection terminal, int bytes)
    {
        using var hang = TestTimeouts.HangToken();
        var buffer = new byte[bytes];
        await terminal.ReaderStream.ReadExactlyAsync(buffer, hang.Token);
        return Encoding.UTF8.GetString(buffer);
    }

    private static ValueTask Type(IPtyConnection terminal, string keys) => terminal.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(keys));

    [Fact]
    public async Task OutputLostOnTheWay_IsAskedForAgain()
    {
        var terminal = await OpenAsync();
        _target.Write("one ");
        _target.Write("two ", lostOnTheWay: true);
        _target.Write("three");
        Assert.Equal("one two three", await ReadAsync(terminal, 13));
        Assert.Equal(0, terminal.State!["missing"]!.GetValue<long>());
    }

    [Fact]
    public async Task AnInputWhoseAnswerWasLost_ArrivesOnce()
    {
        var terminal = await OpenAsync();
        _target.LoseAnswerOf = "input";
        await Type(terminal, "dir\r");
        await Until(() => _target.LoseAnswerOf is null);
        await Type(terminal, "next");
        await Until(() => _target.Only.Typed.ToString().EndsWith("next", StringComparison.Ordinal));
        Assert.Equal("dir\rnext", _target.Only.Typed.ToString());
    }

    [Fact]
    public async Task AStartWhoseAnswerWasLost_StartsOneProgram()
    {
        _target.LoseAnswerOf = "start";
        await OpenAsync();
        Assert.Equal(1, _target.Starts);
    }

    [Fact]
    public async Task TheSameSessionAfterACut_GoesOnWhereItWas()
    {
        var terminal = await OpenAsync();
        _target.Write("before ");
        Assert.Equal("before ", await ReadAsync(terminal, 7));
        _target.Found = null;
        _target.Broken = true;
        _target.Write("meanwhile ");
        await Type(terminal, "k");
        await Until(() => terminal.State!["link"]!.GetValue<string>() == "silent");
        _target.Found = true;
        Assert.Equal("meanwhile ", await ReadAsync(terminal, 10));
        await Until(() => _target.Only.Typed.ToString() == "k" && terminal.State!["link"]!.GetValue<string>() == "up");
        Assert.Null(terminal.LostBecause);
    }

    [Fact]
    public async Task WhatWasNotKeptThere_IsCountedAndTheScreenDrawnAgain()
    {
        var terminal = await OpenAsync();
        _target.Broken = true;
        _target.Write("0123456789");
        _target.Only.KeptFrom = 6;
        await Type(terminal, "k");
        Assert.Equal("6789", await ReadAsync(terminal, 4));
        Assert.Equal(6, terminal.State!["missing"]!.GetValue<long>());
        await Until(() => _target.Only.Sizes.Count == 2);
        Assert.Equal([(79, 24), (80, 24)], _target.Only.Sizes);
    }

    [Fact]
    public async Task DrawingTheScreenAgain_IsRepeatedWhenItFailed()
    {
        await OpenAsync();
        _target.LoseAnswerOf = "resize";
        _target.Only.KeptFrom = 6;
        _target.Write("0123456789");
        await Until(() => _target.Only.Sizes.Count == 4);
        Assert.Equal([(79, 24), (80, 24), (79, 24), (80, 24)], _target.Only.Sizes);
    }

    [Fact]
    public async Task ASessionThatIsGone_IsSaid_AndTheNextOneIsNew()
    {
        var terminal = await OpenAsync();
        string? saidAtTheEnd = null;
        terminal.ProcessExited += (_, _) => saidAtTheEnd = terminal.State!["link"]!.GetValue<string>();
        _target.Found = false;
        _target.Broken = true;
        await Type(terminal, "k");
        await Until(() => saidAtTheEnd is not null);
        Assert.Equal("lost", saidAtTheEnd);
        Assert.Contains("host no longer has this terminal", terminal.State!["reason"]!.GetValue<string>());
        await Until(() => _target.Disposed);

        var next = new FakeRemoteTarget();
        await _connection.ConnectAsync(() => next, null, CancellationToken.None);
        var second = await _connection.OpenAsync("cmd.exe", null, 80, 24, CancellationToken.None);
        Assert.NotEqual(terminal.Id, second.Id);
        Assert.Equal("up", second.State!["link"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARefusedSignIn_IsNotRepeated_AndTheNextPasswordIsTaken()
    {
        var terminal = await OpenAsync();
        _target.RefuseSignIn = new PsRemoteException(PsRemoteFailure.AuthFailed, "host refused the password.");
        _target.Broken = true;
        await Type(terminal, "k");
        await Until(() => terminal.State!["silentBecause"]?.GetValue<string>() == "host refused the password.");
        Assert.True(terminal.State!["signInRefused"]!.GetValue<bool>()); // the window must not say that it is tried again
        await Task.Delay(TimeSpan.FromSeconds(2)); // 20 s of the connection's time: it would have tried four times more
        Assert.Equal(1, _target.Reattached);
        var no = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(() => _connection.OpenAsync("cmd.exe", null, 80, 24, CancellationToken.None));
        Assert.Equal("host refused the password.", no.Message);
        // The same one again is one more try, and its refusal is told to who asked.
        await Assert.ThrowsAsync<PsRemoteException>(() => _connection.ConnectAsync(() => new FakeRemoteTarget(), null, CancellationToken.None));
        Assert.Equal(2, _target.Reattached);

        await _connection.ConnectAsync(() => throw new InvalidOperationException("the session is still there"), Credential("new"), CancellationToken.None);
        await Until(() => _target.Only.Typed.ToString() == "k" && terminal.State!["link"]!.GetValue<string>() == "up");
        Assert.False(terminal.State!["signInRefused"]!.GetValue<bool>());
        Assert.Null(terminal.LostBecause);
    }

    [Fact]
    public async Task ASessionThatIsGoneByTheNextPassword_IsReplacedByANewOne()
    {
        var terminal = await OpenAsync();
        _target.RefuseSignIn = new PsRemoteException(PsRemoteFailure.AuthFailed, "host refused the password.");
        _target.Broken = true;
        await Type(terminal, "k");
        await Until(() => terminal.State!["silentBecause"] is not null);
        _target.Found = false;
        var next = new FakeRemoteTarget();
        await Until(() => _target.Reattached == 1);
        await _connection.ConnectAsync(() => next, Credential("new"), CancellationToken.None);
        Assert.Equal("lost", terminal.State!["link"]!.GetValue<string>());
        Assert.Equal(1, next.Opened);
    }

    private static PSCredential Credential(string word)
    {
        var password = new SecureString();
        foreach (var c in word) password.AppendChar(c);
        return new PSCredential("user", password);
    }

    [Fact]
    public async Task WhatWasNotKeptThere_CountsAsTaken()
    {
        var terminal = await OpenAsync();
        _target.Only.KeptFrom = 6;
        _target.Write("0123456789");
        await Until(() => terminal.State!["missing"]!.GetValue<long>() == 6);
        Assert.Equal(6, terminal.Taken); // the four that came are unread; without this the other computer waits for the six for ever
        await ReadAsync(terminal, 4);
        Assert.Equal(10, terminal.Taken);
    }

    [Fact]
    public async Task AClosedTerminal_IsEndedThere_AlsoWhenTheConnectionWasCut()
    {
        var terminal = await OpenAsync();
        _target.Found = null;
        _target.Broken = true;
        terminal.Dispose();
        Assert.True(_connection.Busy);
        _target.Found = true;
        await Until(() => _target.Ended.Count == 1);
        Assert.Equal(terminal.Id, _target.Ended[0]);
        await Until(() => !_connection.Busy);
    }

    [Fact]
    public async Task TheLastOutput_ComesBeforeTheEnd()
    {
        var terminal = await OpenAsync();
        _target.Write("last words", lostOnTheWay: true);
        _target.Exit(7);
        Assert.Equal("last words", await ReadAsync(terminal, 10));
        Assert.Equal(0, await terminal.ReaderStream.ReadAsync(new byte[1]));
        Assert.True(terminal.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
        Assert.Equal(7, terminal.ExitCode);
    }

    [Fact]
    public async Task ARequestWithoutAnAnswer_IsSaidWhileItLasts()
    {
        var clock = new FakeTimeProvider();
        await using var connection = new RemoteTerminalConnection("host", _ => { }, clock);
        await connection.ConnectAsync(() => _target, null, CancellationToken.None);
        var terminal = await connection.OpenAsync("cmd.exe", null, 80, 24, CancellationToken.None);
        var answer = new TaskCompletionSource();
        _target.Hold = ("input", answer.Task);
        await Type(terminal, "k");
        await Until(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return terminal.State!["link"]!.GetValue<string>() == "silent";
        });
        _target.Hold = null;
        answer.SetResult();
        await Until(() => terminal.State!["link"]!.GetValue<string>() == "up");
        Assert.Equal("k", _target.Only.Typed.ToString());
    }

    [Theory]
    [InlineData("cmd.exe", new[] { "/k", "echo a b" }, false, "cmd.exe /k \"echo a b\"")]
    [InlineData(@"C:\Program Files\x.exe", new[] { @"C:\a b\", "say \"hi\"" }, false, "\"C:\\Program Files\\x.exe\" \"C:\\a b\\\\\" \"say \\\"hi\\\"\"")]
    [InlineData("cmd.exe", new[] { "/c dir \"a b\"" }, true, "cmd.exe /c dir \"a b\"")]
    public void ACommandLine_IsQuotedAsWindowsTakesItApart(string app, string[] args, bool verbatim, string expected) =>
        Assert.Equal(expected, RemoteTerminalSource.CommandLine(new PtyOptions { App = app, CommandLine = args, VerbatimCommandLine = verbatim }));

    /// <summary>Windows PowerShell compiles it with the .NET Framework's compiler, which knows C# 5 and nothing newer.</summary>
    [Fact]
    public void TheSourceSentToTheOtherComputer_IsCSharp5_AndCompiles()
    {
        using var stream = typeof(RemoteTerminalSource).Assembly.GetManifestResourceStream("RemoteTerminal.cs")!;
        using var reader = new StreamReader(stream);
        var tree = CSharpSyntaxTree.ParseText(reader.ReadToEnd(), new CSharpParseOptions(LanguageVersion.CSharp5));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => Path.GetFileName(f) is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "System.Collections.dll"
                or "Microsoft.Win32.Primitives.dll" or "System.Threading.dll" or "System.Threading.Thread.dll" or "System.Runtime.InteropServices.dll")
            .Select(f => MetadataReference.CreateFromFile(f));
        var errors = CSharpCompilation.Create("remote", [tree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(errors);
    }
}
