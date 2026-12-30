using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Tmds.Ssh;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A host name with several addresses connects through whichever answers. The race is driven with
/// made-up addresses and a fake clock; what Tmds.Ssh does with it is <see cref="SshAddressDialSshTests"/>'s.
/// </summary>
public sealed class SshAddressDialTests
{
    internal static readonly IPAddress Silent = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress Refusing = IPAddress.Parse("192.0.2.2");
    private static readonly IPAddress Answering = IPAddress.Parse("192.0.2.3");

    private readonly FakeTimeProvider _clock = new();
    private readonly ConcurrentQueue<IPAddress> _tried = new();
    private readonly SemaphoreSlim _started = new(0);

    private SshAddressDial Dial(Func<IPAddress, CancellationToken, Task<Socket>>? connect = null) => new(
        (_, _) => throw new InvalidOperationException("nothing to resolve"),
        (endPoint, ct) =>
        {
            _tried.Enqueue(endPoint.Address);
            _started.Release();
            return (connect ?? Answer)(endPoint.Address, ct);
        }, _clock);

    private static async Task<Socket> Answer(IPAddress address, CancellationToken ct)
    {
        if (address.Equals(Refusing)) throw new SocketException((int)SocketError.ConnectionRefused);
        if (address.Equals(Silent)) await Task.Delay(Timeout.Infinite, ct);
        return new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    }

    private async Task Started() => Assert.True(await _started.WaitAsync(TestTimeouts.Hang));

    [Fact]
    public void TheLibraryStillHasTheConnectThatIsReplaced()
        // Fails when an update of Tmds.Ssh moved it: hosts with a silent first address are then
        // unreachable again. Look for a public seam first, else bring SshAddressDial up to date.
        => Assert.True(SshAddressDial.EnsureInstalled());

    [Fact]
    public async Task AnIPv4AddressInIPv6Form_IsDialledAsIPv4()
    {
        using var hang = TestTimeouts.HangToken();
        Assert.Equal([Answering], await Dial().AddressesAsync("::ffff:192.0.2.3", hang.Token));
    }

    [Fact]
    public async Task ASilentFirstAddress_IsPassedAfterTheStagger_AndNotBefore()
    {
        using var hang = TestTimeouts.HangToken();
        var race = Dial().RaceAsync([Silent, Answering], 22, hang.Token);
        await Started();
        _clock.Advance(SshAddressDial.Stagger - TimeSpan.FromMilliseconds(1));
        Assert.Equal([Silent], _tried);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        var outcome = await race.WaitAsync(TestTimeouts.Hang);
        using var socket = outcome.Socket;
        Assert.NotNull(socket);
        Assert.Equal(Answering, outcome.Address);
    }

    [Fact]
    public async Task AnAddressThatFails_GivesItsTurnAwayAtOnce()
    {
        // The clock never moves.
        using var hang = TestTimeouts.HangToken();
        var outcome = await Dial().RaceAsync([Refusing, Answering], 22, hang.Token).WaitAsync(TestTimeouts.Hang);
        using var socket = outcome.Socket;
        Assert.Equal(Answering, outcome.Address);
    }

    [Fact]
    public async Task AFirstAddressThatAnswers_IsTheOnlyOneTried()
    {
        using var hang = TestTimeouts.HangToken();
        var outcome = await Dial().RaceAsync([Answering, Silent], 22, hang.Token).WaitAsync(TestTimeouts.Hang);
        using var socket = outcome.Socket;
        Assert.Equal([Answering], _tried);
    }

    [Fact]
    public async Task TheEndOfTheLimit_EndsTheRace_AndARefusalIsWhatIsReported()
    {
        using var limit = new CancellationTokenSource();
        var race = Dial().RaceAsync([Silent, Refusing], 22, limit.Token);
        await Started();
        _clock.Advance(SshAddressDial.Stagger);
        await Started();
        limit.Cancel();

        var outcome = await race.WaitAsync(TestTimeouts.Hang);
        Assert.Null(outcome.Socket);
        Assert.Equal(Refusing, outcome.Failure.Address);
        Assert.IsType<SocketException>(outcome.Failure.Error);
    }

    [Fact]
    public async Task AConnectionThatOpensAfterTheRace_IsClosed()
    {
        using var hang = TestTimeouts.HangToken();
        var late = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = Dial((address, ct) => address.Equals(Silent) ? late.Task : Answer(address, ct))
            .RaceAsync([Silent, Answering], 22, hang.Token);
        await Started();
        _clock.Advance(SshAddressDial.Stagger);
        using var winner = (await race.WaitAsync(TestTimeouts.Hang)).Socket;

        var loser = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        late.SetResult(loser);
        while (!loser.SafeHandle.IsClosed) await Task.Delay(5, hang.Token);
        Assert.False(winner!.SafeHandle.IsClosed);
    }
}

/// <summary>
/// The dial under a real Tmds.Ssh client and a real SSH server. The host is
/// <c>typed-name.invalid</c>, which only the test's resolver knows, with a first address that never answers.
/// </summary>
[Collection("ProcessEnvironment")] // sets BEAGLETERM_SSH_CONFIG and BEAGLETERM_SSH_KNOWN_HOSTS
public sealed class SshAddressDialSshTests : IDisposable
{
    private const string Typed = "typed-name.invalid";
    private readonly TestTempDir _tmp = TestTempDir.Create("ssh-dial");
    private readonly string? _oldConfig = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable);
    private readonly string? _oldKnownHosts = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestKnownHostsEnvironmentVariable);
    private readonly ConcurrentQueue<string> _resolved = new();
    private readonly string _knownHosts;

    public SshAddressDialSshTests()
    {
        _knownHosts = Path.Combine(_tmp.Path, "known_hosts");
        var config = Path.Combine(_tmp.Path, "config");
        // In the file as well as the variables: Tmds.Ssh gives a bastion the config files but not the
        // options, so without this it would offer the user's own keys and write their known_hosts.
        File.WriteAllText(config, $"""
            Host *
                IdentityFile {Path.Combine(_tmp.Path, "login_key")}
                IdentitiesOnly yes
                UserKnownHostsFile {_knownHosts}
                GlobalKnownHostsFile /dev/null
                StrictHostKeyChecking accept-new

            """);
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, config);
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestKnownHostsEnvironmentVariable, _knownHosts);
        HostKeyApprovals.ClearForTests();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, _oldConfig);
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestKnownHostsEnvironmentVariable, _oldKnownHosts);
        HostKeyApprovals.ClearForTests();
        _tmp.Dispose();
    }

    /// <summary>Set in the test itself: it follows the test's async flow.</summary>
    private SshAddressDial SilentFirst() => new(
        (host, _) =>
        {
            _resolved.Enqueue(host);
            return host == Typed
                ? Task.FromResult<IPAddress[]>([SshAddressDialTests.Silent, IPAddress.Loopback])
                : throw new SocketException((int)SocketError.HostNotFound);
        },
        async (endPoint, ct) =>
        {
            if (endPoint.Address.Equals(SshAddressDialTests.Silent)) await Task.Delay(Timeout.Infinite, ct);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endPoint, ct);
            return socket;
        });

    private async Task<LocalSshd> Server(string passphrase = "")
    {
        var server = await LocalSshd.TryStart(_tmp.Path, passphrase);
        Skip.If(server is null, "OpenSSH's server is not installed here");
        return server!;
    }

    private static WorkspaceTransportConfig Host(LocalSshd server, bool ask = false) => new()
    {
        Hostname = Typed, Port = server.Port, Username = Environment.UserName,
        AuthMethod = SshAuthMethod.KeyFile, IdentityFiles = [server.LoginKey], AskBeforeTrustingNewHostKey = ask,
    };

    private void AssertRecordedUnderTheTypedName(LocalSshd server)
    {
        var line = Assert.Single(File.ReadAllLines(_knownHosts), l => l.Length > 0);
        Assert.StartsWith($"[{Typed}]:{server.Port} ", line);
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("secret")] // a key with a passphrase takes the explicit-settings path
    public async Task TheConnect_ReachesTheSecondAddress_AndRecordsTheKeyUnderTheTypedName(string passphrase)
    {
        using var server = await Server(passphrase);
        SshAddressDial.Current = SilentFirst();
        using var hang = TestTimeouts.HangToken();
        using var dialer = new SshClientDialer(Host(server), WorkspaceConnection.SshAuthTimeoutMs, WorkspaceConnection.SshTcpConnectTimeoutMs);
        dialer.AskThrough(null, (_, _) => Task.FromResult(passphrase), CredentialPrompter.DefaultPromptTimeoutMs);

        using var client = await dialer.CreateClientAsync(hang.Token);
        await dialer.ConnectAsync(client, Typed, hang.Token);

        AssertRecordedUnderTheTypedName(server);
    }

    [SkippableFact]
    public async Task ATypedHost_IsAskedAbout_Trusted_AndConnected_UnderItsName()
    {
        using var server = await Server();
        SshAddressDial.Current = SilentFirst();
        using var hang = TestTimeouts.HangToken();
        var host = Host(server, ask: true);

        var reach = await ConnectionDoctor.CheckReachAsync(Typed, server.Port, ConnectionDoctor.ReachTimeout, hang.Token);
        Assert.Equal($"{Typed} (127.0.0.1) answers on port {server.Port}", reach.Message);

        var asked = await ConnectionDoctor.CheckHostKeyAsync(host, hang.Token);
        Assert.StartsWith(ConnectionDoctor.TrustHostKeyAction, asked.FixAction);
        HostKeyApprovals.Approve(Typed, server.Port, asked.FixAction![ConnectionDoctor.TrustHostKeyAction.Length..]);

        (await ConnectionDoctor.ConnectSshAsync(host, hang.Token)).Dispose();
        AssertRecordedUnderTheTypedName(server);

        var known = await ConnectionDoctor.CheckHostKeyAsync(host, hang.Token);
        Assert.Equal(DiagnosticStatus.Ok, known.Status);
    }

    [SkippableFact]
    public async Task AChangedKeyUnderTheTypedName_IsStillRefused()
    {
        using var server = await Server();
        SshAddressDial.Current = SilentFirst();
        using var hang = TestTimeouts.HangToken();
        // The login key stands in for the host's former key.
        var other = File.ReadAllText(server.LoginKey + ".pub").Split(' ');
        File.WriteAllText(_knownHosts, $"[{Typed}]:{server.Port} {other[0]} {other[1]}\n");

        await Assert.ThrowsAnyAsync<SshConnectionException>(() => ConnectionDoctor.ConnectSshAsync(Host(server), hang.Token));
    }

    [SkippableFact]
    public async Task ABastionIsDialledFromHere_TheHostBehindItIsNeverResolvedHere()
    {
        using var server = await Server();
        SshAddressDial.Current = SilentFirst();
        using var hang = TestTimeouts.HangToken();
        // The bastion opens "localhost" itself: the same server, reached through it.
        var behind = Host(server) with { Hostname = "localhost", ProxyJump = $"{Environment.UserName}@{Typed}:{server.Port}" };

        (await ConnectionDoctor.ConnectSshAsync(behind, hang.Token)).Dispose();

        Assert.Equal([Typed], _resolved);
        Assert.Contains(File.ReadAllLines(_knownHosts), l => l.StartsWith($"[{Typed}]:{server.Port} ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheTcpLimitCoversTheWholeRace_AndEndsWithIt()
    {
        // A server that accepts and says nothing: the watch must close when the second address
        // answers, or a slow handshake would be cut short as an unreachable host.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        SshAddressDial.Current = SilentFirst();
        Assert.True(SshAddressDial.EnsureInstalled());
        using var watch = new SshTcpConnectWatch(TimeSpan.FromMinutes(1));
        using var client = new SshClient(
            new SshClientSettings($"nobody@{Typed}:{((IPEndPoint)listener.LocalEndpoint).Port}"), watch);
        using var hang = TestTimeouts.HangToken();
        var connect = client.ConnectAsync(hang.Token);

        await watch.TcpConnectReturned.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, watch.ConnectAttempts);
        Assert.False(connect.IsCompleted);
        hang.Cancel();
        await Record.ExceptionAsync(() => connect.WaitAsync(TestTimeouts.Hang));
    }
}
