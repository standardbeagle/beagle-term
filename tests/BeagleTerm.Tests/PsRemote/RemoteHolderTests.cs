using System.IO.Pipes;
using System.Management.Automation;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// The holder of remote terminals and the session servers that come and go, over its real pipe; the other computer is
/// <see cref="FakeRemoteTarget"/>. Model: tests/Statewalk/models/checked/remote-terminal-holder.kdl.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemoteHolderTests : IAsyncLifetime
{
    private const string Password = TestRemoteHolder.Password;
    private static readonly PsRemoteTransportConfig Config = PsRemoteTransportConfig.ParseUri("psremote://user@host.example?transport=wsman");

    private readonly TestRemoteHolder _holder = new(Config);
    private ShortSocketDir _temp => _holder.Temp;
    private FakeRemoteTarget _target => _holder.Target;
    private List<PSCredential?> _dialled => _holder.Dialled;
    private List<bool> _agreed => _holder.Agreed;
    private Task _running => _holder.Running;
    private string LogFile => _holder.LogFile;

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _holder.DisposeAsync().AsTask();

    private static PSCredential Credential() => TestRemoteHolder.Credential();
    private Task<PtyHostClient> ServerAsync() => _holder.ServerAsync();
    private Task<(PtyHostClient, HostPtyConnection)> OpenAsync() => _holder.OpenAsync();
    private static PtyOptions Options => TestRemoteHolder.Options;

    private static async Task<string> ReadAsync(HostPtyConnection terminal, int bytes)
    {
        using var hang = TestTimeouts.HangToken();
        var buffer = new byte[bytes];
        await terminal.ReaderStream.ReadExactlyAsync(buffer, hang.Token);
        return Encoding.UTF8.GetString(buffer);
    }

    private static Task Until(Func<bool> what) => EventWaiters.WaitForConditionAsync(what, TestTimeouts.Hang);

    [Fact]
    public async Task AServerThatGoes_LeavesTheTerminalToTheNextOne()
    {
        var (first, terminal) = await OpenAsync();
        _target.Write("one ");
        Assert.Equal("one ", await ReadAsync(terminal, 4));
        Assert.True(await first.NoteAsync(terminal.Session, "note", CancellationToken.None));
        await first.DisposeAsync();
        _target.Write("two ");
        await Task.Delay(TimeSpan.FromSeconds(2)); // longer than a holder without a terminal stays

        await using var second = await ServerAsync();
        var info = await RemoteHolderLauncher.OpenConnectionAsync(second, Config, Credential(), mayCompile: false, CancellationToken.None);
        Assert.Equal(7200, info.KeptForSeconds);
        var held = Assert.Single(await second.ListAsync(CancellationToken.None));
        var again = await second.AttachAsync(held.Session, 4, 0, CancellationToken.None);
        Assert.Equal("two ", await ReadAsync(again, 4));
        again.WriterStream.Write("k"u8);
        await Until(() => _target.Only.Typed.ToString() == "k");
        Assert.Equal(1, _target.Opened);
        Assert.Equal(1, _target.Starts);
    }

    [Fact]
    public async Task WhatHappenedWhileNoServerWasThere_IsSaidToTheNextOne()
    {
        var (first, terminal) = await OpenAsync();
        Assert.True(await first.NoteAsync(terminal.Session, "note", CancellationToken.None));
        await first.DisposeAsync();
        _target.Broken = true;
        _target.Write("0123456789");
        _target.Only.KeptFrom = 6;

        await using var second = await ServerAsync();
        var again = await second.AttachAsync(Assert.Single(await second.ListAsync(CancellationToken.None)).Session, 0, 0, CancellationToken.None);
        Assert.Equal("6789", await ReadAsync(again, 4));
        await Until(() => again.State?["missing"]?.GetValue<long>() == 6);
    }

    /// <summary>
    /// A server that closes its last terminal leaves, and the end of the terminal gets there first: else the program would run on over
    /// there, or the holder for ever (tests/Statewalk/models/checked/remote-holder-connection.kdl).
    /// </summary>
    [Fact]
    public async Task TheLastTerminalClosed_EndsItsProgram_AndThenTheHolder()
    {
        var (server, terminal) = await OpenAsync();
        await using var _ = server;
        server.LeavesWithLast = true;
        var second = await server.SpawnAsync(Options, CancellationToken.None, ownEnvironment: false);

        second.Dispose();
        await server.ListAsync(CancellationToken.None);
        Assert.False(server.IsClosed); // it has another one

        terminal.Dispose();
        await _running.WaitAsync(TestTimeouts.Hang);
        Assert.True(server.IsClosed);
        Assert.Equal(2, _target.Ended.Count);
    }

    /// <summary>
    /// The last terminal is closed while another one is being opened, and that one is given up: the connection was looked at once,
    /// was still in use, and stayed for ever, with the holder and the sign-in in its memory.
    /// </summary>
    [Fact]
    public async Task AServerThatCouldNotLeaveAtOnce_LeavesLater()
    {
        var (server, terminal) = await OpenAsync();
        await using var _ = server;
        server.LeavesWithLast = true;
        var answer = new TaskCompletionSource();
        _target.Hold = ("start", answer.Task);
        using var givenUp = new CancellationTokenSource();
        var opening = server.SpawnAsync(Options, givenUp.Token, ownEnvironment: false);

        terminal.Dispose();
        // The other computer takes one request at a time: the end waits behind the start that is held.
        await server.ListAsync(CancellationToken.None);
        await server.ListAsync(CancellationToken.None); // the server has had its own answer before this one
        Assert.False(server.IsClosed);

        givenUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        _target.Hold = null;
        answer.SetResult();
        await _running.WaitAsync(TestTimeouts.Hang);
        Assert.True(server.IsClosed);
        Assert.Equal((2, 2), (_target.Starts, _target.Ended.Count)); // the late one was ended first
    }

    /// <summary>
    /// The server goes while the other computer still starts the program (a live upgrade cuts such a request off): nobody knows of the
    /// terminal, and no note names it. It ran on there unseen, and kept the holder.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalThatOpensAfterItsServerGaveUp_IsEnded(bool serverGoes)
    {
        await using var server = await ServerAsync();
        await RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: false, CancellationToken.None);
        var answer = new TaskCompletionSource();
        _target.Hold = ("start", answer.Task);
        using var givenUp = new CancellationTokenSource();
        var opening = server.SpawnAsync(Options, givenUp.Token, ownEnvironment: false);
        await server.ListAsync(CancellationToken.None); // answered after the start was read
        if (serverGoes) await server.DisposeAsync();
        else
        {
            givenUp.Cancel();
            server.LeaveWhenAnswered();
        }
        await Assert.ThrowsAnyAsync<Exception>(() => opening);

        _target.Hold = null;
        answer.SetResult();
        await _running.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((1, 1), (_target.Starts, _target.Ended.Count));
    }

    /// <summary>
    /// The program runs, and its server goes before it has written a note: no other server would find it
    /// (tests/Statewalk/models/checked/remote-terminal-unnoted.kdl). One with a note stays (<see cref="AServerThatGoes_LeavesTheTerminalToTheNextOne"/>).
    /// </summary>
    [Fact]
    public async Task ATerminalWithoutANote_EndsWithItsServer()
    {
        var (server, _) = await OpenAsync();
        await server.DisposeAsync();
        await _running.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((1, 1), (_target.Starts, _target.Ended.Count));
    }

    [Fact]
    public async Task ALostTerminal_SaysWhy()
    {
        var (server, terminal) = await OpenAsync();
        await using var _ = server;
        _target.Found = false;
        _target.Broken = true;
        terminal.WriterStream.Write("k"u8);
        Assert.True(terminal.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
        Assert.Equal("lost", terminal.State!["link"]!.GetValue<string>());
        Assert.False(terminal.HostLost);
    }

    [Fact]
    public async Task WhileATerminalIsBeingOpened_TheHolderAnswers_AndStays()
    {
        var server = await ServerAsync();
        await RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: false, CancellationToken.None);
        var answer = new TaskCompletionSource();
        _target.Hold = ("start", answer.Task);
        var opening = server.SpawnAsync(Options, CancellationToken.None, ownEnvironment: false);
        Assert.Empty(await server.ListAsync(CancellationToken.None));
        await server.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => opening);
        await Task.Delay(TimeSpan.FromSeconds(2)); // longer than a holder without a terminal stays
        Assert.False(_running.IsCompleted);
        // Before the start is let go: its terminal is ended, and the holder may leave at its next look, under a server that comes then.
        await using var next = await ServerAsync();
        _target.Hold = null;
        answer.SetResult();
        await EventWaiters.WaitForConditionAsync(() => _target.Starts == 1, TestTimeouts.Hang);
    }

    /// <summary>The next one is started then; it was an error for whoever opened a terminal at that moment.</summary>
    [Fact]
    public async Task AHolderThatGoesAsAServerComes_IsNoHolder()
    {
        await using var leaving = new NamedPipeServerStream(_holder.Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var hang = TestTimeouts.HangToken();
        var connected = leaving.WaitForConnectionAsync(hang.Token);
        var finding = RemoteHolderLauncher.FindAsync(_holder.Pipe, CancellationToken.None);
        // A server has 250 ms to connect. A machine that stands still longer uses them up, and nobody has come: the next one does.
        while (await Task.WhenAny(connected, finding) == finding && !connected.IsCompleted && !hang.IsCancellationRequested)
        {
            Assert.Null(await finding);
            finding = RemoteHolderLauncher.FindAsync(_holder.Pipe, CancellationToken.None);
        }
        await connected;
        await leaving.DisposeAsync();
        Assert.Null(await finding.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ARefusal_ComesInItsOwnWords_AndNoPasswordIsWritten()
    {
        _target.RefuseOpen = new RemoteTerminalRefusedException(RemoteTerminalRefusedException.CompileRefused, "host refused it.");
        await using var server = await ServerAsync();
        var no = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(() =>
            RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: false, CancellationToken.None));
        Assert.Equal(("host refused it.", RemoteTerminalRefusedException.CompileRefused), (no.Message, no.Reason));
        Assert.Equal(Password, Assert.Single(_dialled)!.GetNetworkCredential().Password);
        Assert.DoesNotContain(Password, await File.ReadAllTextAsync(LogFile));
    }

    [Fact]
    public async Task CompilingThere_WaitsForAYes_AndCanBeAskedForAgain()
    {
        _target.RefuseOpen = new RemoteTerminalRefusedException(RemoteTerminalRefusedException.CompileNotAgreed, WsmanTarget.CompileQuestion("host"));
        await using var server = await ServerAsync();
        var question = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(() =>
            RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: false, CancellationToken.None));
        Assert.Equal(RemoteTerminalRefusedException.CompileNotAgreed, question.Reason);

        _target.RefuseOpen = null;
        await RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: true, CancellationToken.None);
        Assert.Equal([false, true], _agreed);
    }

    [Theory]
    [InlineData("5.1.26100.1591", true)]
    [InlineData("7.4.6", false)]
    [InlineData("7.6.0-preview.2", false)]
    [InlineData(null, true)]
    public void OnlyWindowsPowerShell_WritesFilesToCompile(string? version, bool writes) =>
        Assert.Equal(writes, WsmanTarget.WritesFiles(version));

    [Fact]
    public async Task AnotherConnection_IsNotServed()
    {
        await using var server = await ServerAsync();
        var loose = Config with { UseSsl = true, SkipCaCheck = true };
        var no = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(() =>
            RemoteHolderLauncher.OpenConnectionAsync(server, loose, Credential(), mayCompile: false, CancellationToken.None));
        Assert.Equal("OtherConnection", no.Reason);
        Assert.Empty(_dialled);
    }

    [Fact]
    public void TheName_TellsConnectionsApart()
    {
        var key = RemoteHolderKey.For(Config, "user");
        Assert.Equal(key, RemoteHolderKey.For(Config with { Hostname = "HOST.example", OpenTimeoutSeconds = 5 }, "USER"));
        // Without a credential it is the signed-in user who comes, whatever name the address has.
        Assert.NotEqual(key, RemoteHolderKey.For(Config, null));
        PsRemoteTransportConfig[] others =
        [
            Config with { Hostname = "other.example" }, Config with { Port = 1 }, Config with { UseSsl = true }, Config with { SkipCaCheck = true },
            Config with { SkipCnCheck = true }, Config with { SkipRevocationCheck = true }, Config with { ConfigurationName = "Other" }, Config with { Username = "x" },
        ];
        Assert.Equal(others.Length + 1, others.Select(o => RemoteHolderKey.For(o, "user")).Append(key).Distinct().Count());
        Assert.DoesNotContain("host", RemoteHolderKey.PipeName(key));
    }

    [Fact]
    public void OnlyRunningHolders_Count()
    {
        string Lock(string key) => Path.Combine(_temp.Path, $"remote-{key}.lock");
        File.WriteAllText(Lock("left"), "");
        using var own = new FileStream(Lock("own"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var other = new FileStream(Lock("other"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(1, RemoteHolderLauncher.RunningHolders(_temp.Path, Lock("own")));
        Assert.Equal(new[] { "other", "own" }.Select(k => HostPipeEndpoint.For(RemoteHolderKey.PipeName(k))).Order(StringComparer.Ordinal),
            RemoteHolderLauncher.Running(_temp.Path).Order(StringComparer.Ordinal));
        Assert.Empty(RemoteHolderLauncher.Running(Path.Combine(_temp.Path, "none")));
        Assert.True(File.Exists(Lock("left")));
    }

    [Fact]
    public void ClearingAFolder_TakesOursAlone()
    {
        DirectoryInfo Folder(string name, params string[] files)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, name));
            foreach (var file in files) File.WriteAllText(Path.Combine(folder.FullName, file), "");
            return folder;
        }
        void Clear(DirectoryInfo folder)
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.AddScript(WsmanTarget.ClearScript).AddArgument(folder).Invoke();
            Assert.Empty(ps.Streams.Error);
        }

        var ours = Folder("ours", "abcd1234.0.cs", "abcd1234.dll", "CSC1A2B.TMP");
        Clear(ours);
        Assert.False(Directory.Exists(ours.FullName));

        var foreign = Folder("foreign", "kernel32.dll", "letter.docx");
        Clear(foreign);
        Assert.Equal(2, foreign.GetFiles().Length);

        var nested = Folder("nested", "abcd1234.dll");
        nested.CreateSubdirectory("more");
        Clear(nested);
        Assert.Single(nested.GetFiles());

        // As a newer .NET Framework leaves them: one folder deeper.
        var deeper = Folder("deeper", "RES1A2B.tmp");
        Folder(Path.Combine("deeper", "mt0vki3h"), "mt0vki3h.0.cs", "mt0vki3h.dll", "mt0vki3h.cmdline",
            "mt0vki3h.out", "mt0vki3h.err", "mt0vki3h.tmp", "CSC1A2B.TMP");
        Folder(Path.Combine("deeper", "abcd1234"));
        Clear(deeper);
        Assert.False(Directory.Exists(deeper.FullName));

        foreach (var (name, file) in new[] { ("mt0vki3h", "letter.docx"), (Path.Combine("mt0vki3h", "mt0vki3h"), "mt0vki3h.dll"), ("notes", "mt0vki3h.dll") })
        {
            var other = Folder("other", "abcd1234.dll");
            var kept = Folder(Path.Combine("other", name), file);
            Clear(other);
            Assert.Single(other.GetFiles());
            Assert.Single(kept.GetFiles());
            other.Delete(recursive: true);
        }

        if (OperatingSystem.IsWindows()) return; // a link needs a right there
        var place = Folder("place", "abcd1234.dll");
        // Looked at while it was a folder of its own, and a link by the time it is cleared.
        var swapped = Folder("swapped");
        _ = swapped.Attributes;
        Directory.Delete(swapped.FullName);
        Directory.CreateSymbolicLink(swapped.FullName, place.FullName);
        Clear(swapped);
        Assert.Single(place.GetFiles());

        var linked = Folder("linked", "abcd1234.dll");
        Directory.CreateSymbolicLink(Path.Combine(linked.FullName, "mt0vki3h"), place.FullName);
        Clear(linked);
        Assert.Single(linked.GetFiles());
        Assert.Single(place.GetFiles());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(1326)]
    [InlineData(1330)]
    [InlineData(unchecked((int)0x8009030C))]
    public void ARefusedSignIn_IsKnownByItsNumber_InAnyLanguage(int code)
    {
        var refused = new System.Management.Automation.Remoting.PSRemotingTransportException("Der Benutzername oder das Kennwort ist falsch.") { ErrorCode = code };
        Assert.Equal(BeagleTerm.PowerShell.Remoting.PsRemoteFailure.AuthFailed,
            BeagleTerm.PowerShell.Remoting.PsRemoteConnector.Classify(refused, Config, Credential()).Reason);
    }
}
