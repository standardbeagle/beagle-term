using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tmds.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The TCP connect's own budget inside ssh:connect. A blackholed host used to take the whole 15s
/// handshake-and-auth budget to fail (15.0s); it now
/// fails at <see cref="WorkspaceConnection.SshTcpConnectTimeoutMs"/> as HostUnreachable. The
/// clock-driven tests use a fake clock; the two that drive a real Tmds.Ssh client pin the logging
/// contract the watch depends on, with short budgets and bounded waits.
/// </summary>
public sealed class SshTcpConnectWatchTests(ITestOutputHelper output)
{
    private static readonly EventId HostConnect = new(1, "HostConnect");
    private static readonly EventId LocalVersion = new(3, "LocalVersion");
    private static readonly EventId CouldNotConnect = new(0, "CouldNotConnect");

    [Fact]
    public void UnansweredConnect_ExpiresAtTheBudget_NotBefore()
    {
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(WorkspaceConnection.SshTcpConnectTimeoutMs), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        Emit(log, HostConnect);
        clock.Advance(TimeSpan.FromMilliseconds(WorkspaceConnection.SshTcpConnectTimeoutMs - 1));
        Assert.False(watch.HasExpired);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watch.HasExpired);
        Assert.Equal(1, watch.ConnectAttempts);
    }

    [Fact]
    public void AnsweredConnect_DisarmsTheBudget()
    {
        // LocalVersion is logged only after the socket connect returned: the host answered, so
        // the handshake and auth that follow are the stage budget's business, not this one's.
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        Emit(log, HostConnect);
        clock.Advance(TimeSpan.FromSeconds(1));
        Emit(log, LocalVersion);
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.False(watch.HasExpired);
        Assert.True(watch.TcpConnectReturned.IsCompleted);
    }

    [Fact]
    public void FailedConnect_DisarmsTheBudget()
    {
        // A refused connect is reported by the library at once (CouldNotConnect); it must surface
        // as that failure, never be overtaken by this budget.
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        Emit(log, HostConnect);
        Emit(log, CouldNotConnect, LogLevel.Error);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(watch.HasExpired);
    }

    [Fact]
    public void WithoutHostConnect_NeverArms()
    {
        // The drift case: a library that renamed the event leaves the stage budget in charge,
        // which is the behaviour before this watch existed — slow, never wrong.
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        Emit(log, new EventId(1, "SomethingElse"));
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(watch.HasExpired);
        Assert.Equal(0, watch.ConnectAttempts);
    }

    [Fact]
    public void EachHop_GetsItsOwnBudget()
    {
        // ProxyJump: the bastion's socket connect, then (after its handshake) nothing more for
        // this watch. A second HostConnect restarts the window rather than inheriting the first.
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        Emit(log, HostConnect);
        clock.Advance(TimeSpan.FromSeconds(4));
        Emit(log, HostConnect);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(watch.HasExpired);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(watch.HasExpired);
        Assert.Equal(2, watch.ConnectAttempts);
    }

    [Fact]
    public void Stopped_CannotBeRearmed_AndIgnoresTrace()
    {
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");

        // Trace is per-packet logging: enabling it would format every packet for nobody.
        Assert.False(log.IsEnabled(LogLevel.Trace));
        Assert.True(log.IsEnabled(LogLevel.Information));

        watch.Stop();
        Emit(log, HostConnect);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(watch.HasExpired);
        Assert.False(log.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public async Task UnansweredConnect_FailsAsHostUnreachable_AtTheTcpBudget()
    {
        // The whole path below the transport: a connect that logs HostConnect and is then never
        // answered fails at 5s of machine time, as HostUnreachable in ssh:connect — the
        // Failed(hostunreachable) state connection-timeout.spec accepts — instead of the 15s
        // generic stage Timeout.
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(WorkspaceConnection.SshTcpConnectTimeoutMs), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");
        var started = clock.GetTimestamp();
        var dialled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connect = WorkspaceConnection.ConnectWithinTcpBudgetAsync(
            async ct =>
            {
                Emit(log, HostConnect);
                dialled.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
            watch, "192.0.2.1:22", "testuser@192.0.2.1", CancellationToken.None);

        await dialled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMilliseconds(WorkspaceConnection.SshTcpConnectTimeoutMs));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => connect.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ConnectionFailureReason.HostUnreachable, ex.Reason);
        Assert.Equal("ssh:connect", ex.Stage);
        Assert.Contains("not responding", ex.Detail);
        Assert.Contains("could not be reached", ex.Message);
        Assert.DoesNotContain("192.0.2.1:22", ex.Message); // the dialled endpoint is log-only detail
        Assert.Equal(TimeSpan.FromMilliseconds(WorkspaceConnection.SshTcpConnectTimeoutMs), clock.GetElapsedTime(started));
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsUnreachable()
    {
        var clock = new FakeTimeProvider();
        using var watch = new SshTcpConnectWatch(TimeSpan.FromSeconds(5), clock);
        var log = watch.CreateLogger("Tmds.Ssh.SshClient");
        using var caller = new CancellationTokenSource();
        var dialled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connect = WorkspaceConnection.ConnectWithinTcpBudgetAsync(
            async ct =>
            {
                Emit(log, HostConnect);
                dialled.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
            watch, "h:22", "h", caller.Token);

        await dialled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(watch.HasExpired);
    }

    [Theory]
    [InlineData(null, WorkspaceConnection.SshTcpConnectTimeoutMs)]
    [InlineData("", WorkspaceConnection.SshTcpConnectTimeoutMs)]
    [InlineData("2.5", 2_500)]
    [InlineData("0", WorkspaceConnection.SshTcpConnectTimeoutMs)]
    [InlineData("-1", WorkspaceConnection.SshTcpConnectTimeoutMs)]
    [InlineData("15", WorkspaceConnection.SshTcpConnectTimeoutMs)] // not below the stage budget: would never fire
    [InlineData("abc", WorkspaceConnection.SshTcpConnectTimeoutMs)]
    public void EnvOverride_IsAcceptedOnlyBelowTheStageBudget(string? raw, int expectedMs)
    {
        Assert.Equal(expectedMs, WorkspaceConnection.ParseTcpConnectTimeoutMs(raw));
    }

    [Fact]
    public void TcpBudget_IsShorterThanTheHandshakeAndAuthBudget()
    {
        Assert.True(WorkspaceConnection.SshTcpConnectTimeoutMs < WorkspaceConnection.SshAuthTimeoutMs);
    }

    [Fact]
    public async Task RealClient_LogsHostConnectBeforeTheSocket_AndAnEventAfterIt()
    {
        // The contract the watch reads, pinned against the Tmds.Ssh actually referenced: a
        // loopback listener that accepts and never sends a banner. The TCP connect completes at
        // once, so the window must OPEN (HostConnect) and then CLOSE (the version exchange's log)
        // while the handshake is still hanging — a library that stopped logging after the socket
        // connect would cut every slow handshake short at 5s, and this is where that shows up.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = listener.AcceptTcpClientAsync();

        using var watch = new SshTcpConnectWatch(TimeSpan.FromMinutes(1));
        using var client = new SshClient(new SshClientSettings($"testuser@127.0.0.1:{port}"), watch);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connect = client.ConnectAsync(cts.Token);

        await watch.TcpConnectReturned.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, watch.ConnectAttempts);
        Assert.False(watch.HasExpired);
        Assert.False(connect.IsCompleted, "the silent server never sent a banner; the handshake must still be pending");

        cts.Cancel();
        await Record.ExceptionAsync(() => connect.WaitAsync(TimeSpan.FromSeconds(10)));
        (await accepted.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task RealClient_ResetConnection_FailsOnItsOwnError_NotTheTcpBudget()
    {
        // A host that answers and drops the connection (RST) fails immediately with the
        // library's own error; the watch has closed its window and plays no part.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var reset = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        });

        using var watch = new SshTcpConnectWatch(TimeSpan.FromMinutes(1));
        using var client = new SshClient(new SshClientSettings($"testuser@127.0.0.1:{port}"), watch);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var ex = await Record.ExceptionAsync(() =>
            WorkspaceConnection.ConnectWithinTcpBudgetAsync(client.ConnectAsync, watch,
                $"127.0.0.1:{port}", "127.0.0.1", cts.Token).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.NotNull(ex);
        Assert.IsNotType<ConnectionFailedException>(ex);
        Assert.False(cts.IsCancellationRequested, "the reset must fail the connect, not the 30s guard");
        Assert.False(watch.HasExpired);
        await reset.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [SkippableFact]
    public async Task RealClient_BlackholedHost_FailsAtTheTcpBudget()
    {
        // The real thing, end to end through Tmds.Ssh: 192.0.2.1 (TEST-NET-1) drops the SYN. A
        // short budget keeps this test cheap; the production figure is the fake-clock test above.
        const int budgetMs = 400;
        using var watch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(budgetMs));
        using var client = new SshClient(new SshClientSettings("testuser@192.0.2.1:22"), watch);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sw = Stopwatch.StartNew();

        var ex = await Record.ExceptionAsync(() =>
            WorkspaceConnection.ConnectWithinTcpBudgetAsync(client.ConnectAsync, watch,
                "192.0.2.1:22", "testuser@192.0.2.1", cts.Token).WaitAsync(TimeSpan.FromSeconds(40)));
        sw.Stop();

        // A machine with no route at all rejects TEST-NET-1 locally and at once; that host is not
        // blackholed, and the only thing it could prove is the refused path, covered above.
        Skip.If(!watch.HasExpired,
            $"192.0.2.1 was not blackholed on this machine ({ex?.GetType().Name}: {ex?.Message})");

        var failure = Assert.IsType<ConnectionFailedException>(ex);
        Assert.Equal(ConnectionFailureReason.HostUnreachable, failure.Reason);
        Assert.Equal("ssh:connect", failure.Stage);
        Assert.True(sw.ElapsedMilliseconds >= budgetMs - 50, $"failed after {sw.ElapsedMilliseconds}ms, before the budget");
        output.WriteLine($"blackholed host failed after {sw.ElapsedMilliseconds}ms on a {budgetMs}ms TCP budget");
    }

    private static void Emit(ILogger log, EventId id, LogLevel level = LogLevel.Information)
        => log.Log(level, id, "x", null, (s, _) => s);
}
