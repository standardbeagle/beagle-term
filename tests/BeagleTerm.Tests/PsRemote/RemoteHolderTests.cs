using System.Management.Automation;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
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
    private const string Password = "not-a-real-password-71";
    private static readonly PsRemoteTransportConfig Config = PsRemoteTransportConfig.ParseUri("psremote://user@host.example?transport=wsman");

    private readonly ShortSocketDir _temp = ShortSocketDir.Create("rhold");
    private readonly FakeRemoteTarget _target = new();
    private readonly List<PSCredential?> _dialled = [];
    private readonly List<bool> _agreed = [];
    private RemoteTerminalSource _source = null!;
    private BoundedLineLog _log = null!;
    private Task _running = Task.CompletedTask;

    private string Pipe => OperatingSystem.IsWindows() ? "bprt-test-" + Path.GetFileName(_temp.Path) : Path.Combine(_temp.Path, "p");
    private string LogFile => Path.Combine(_temp.Path, "log");

    public Task InitializeAsync()
    {
        _log = new BoundedLineLog(LogFile, "test", 1, 1);
        _source = new RemoteTerminalSource(RemoteHolderKey.For(Config, "user"), _log.Write, (_, credential, mayCompile) =>
        {
            _dialled.Add(credential);
            _agreed.Add(mayCompile);
            return _target;
        });
        _running = new PtyHostServer(Pipe, _log, TimeSpan.FromSeconds(1), PtyHostProtocol.Version, RemoteHolderMain.Features, source: _source).RunAsync();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // With no terminal and no session server it ends by itself.
        (_target.Hold, _target.Broken) = (null, false);
        foreach (var id in _target.Terminals.Keys.ToList()) await _target.KillAsync(id, CancellationToken.None);
        if (!_running.IsCompleted && await PtyHostClient.ConnectAsync(Pipe, TimeSpan.FromSeconds(1), CancellationToken.None) is { } last)
            await using (last)
            {
                foreach (var s in await last.ListAsync(CancellationToken.None))
                    last.SendControl(new JsonObject { ["op"] = "close", ["session"] = s.Session });
                await last.ListAsync(CancellationToken.None); // answered after them: leaving at once would take them back
            }
        await _running.WaitAsync(TestTimeouts.Hang);
        await _source.DisposeAsync();
        _log.Dispose();
        _temp.Dispose();
    }

    private static PSCredential Credential()
    {
        var password = new SecureString();
        foreach (var c in Password) password.AppendChar(c);
        return new PSCredential("user", password);
    }

    private async Task<PtyHostClient> ServerAsync() =>
        await PtyHostClient.ConnectAsync(Pipe, TestTimeouts.Hang, CancellationToken.None) ?? throw new IOException("no holder");

    private async Task<(PtyHostClient, HostPtyConnection)> OpenAsync()
    {
        var server = await ServerAsync();
        await RemoteHolderLauncher.OpenConnectionAsync(server, Config, Credential(), mayCompile: false, CancellationToken.None);
        return (server, await server.SpawnAsync(Options, CancellationToken.None, ownEnvironment: false));
    }

    private static PtyOptions Options => new() { App = "cmd.exe", CommandLine = [], Cwd = "", Cols = 80, Rows = 24 };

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
        var (first, _) = await OpenAsync();
        await first.DisposeAsync();
        _target.Broken = true;
        _target.Write("0123456789");
        _target.Only.KeptFrom = 6;

        await using var second = await ServerAsync();
        var again = await second.AttachAsync(Assert.Single(await second.ListAsync(CancellationToken.None)).Session, 0, 0, CancellationToken.None);
        Assert.Equal("6789", await ReadAsync(again, 4));
        await Until(() => again.State?["missing"]?.GetValue<long>() == 6);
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
        _target.Hold = null;
        answer.SetResult();
        await using var next = await ServerAsync();
        await EventWaiters.WaitForConditionAsync(() => _target.Starts == 1, TestTimeouts.Hang);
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
