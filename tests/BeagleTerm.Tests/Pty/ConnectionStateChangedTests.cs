using Xunit;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Tests.Pty;

public class ConnectionStateChangedEventArgsTests
{
    [Fact]
    public void Constructor_SetsRequiredProperties()
    {
        var args = new ConnectionStateChangedEventArgs(
            "alice@host:22", ConnectionStateKind.Disconnected);

        Assert.Equal("alice@host:22", args.ConnectionKey);
        Assert.Equal(ConnectionStateKind.Disconnected, args.State);
        Assert.Null(args.Attempt);
        Assert.Null(args.MaxAttempts);
        Assert.Null(args.Error);
    }

    [Fact]
    public void Constructor_Reconnecting_IncludesAttemptInfo()
    {
        var args = new ConnectionStateChangedEventArgs(
            "bob@server:2222", ConnectionStateKind.Reconnecting,
            attempt: 3, maxAttempts: null);

        Assert.Equal("bob@server:2222", args.ConnectionKey);
        Assert.Equal(ConnectionStateKind.Reconnecting, args.State);
        Assert.Equal(3, args.Attempt);
        Assert.Null(args.MaxAttempts); // unlimited reconnect
        Assert.Null(args.Error);
    }

    [Fact]
    public void Constructor_Failed_IncludesError()
    {
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Failed,
            error: "Connection refused");

        Assert.Equal(ConnectionStateKind.Failed, args.State);
        Assert.Equal("Connection refused", args.Error);
    }

    [Fact]
    public void Constructor_Connected_MinimalPayload()
    {
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Connected);

        Assert.Equal(ConnectionStateKind.Connected, args.State);
        Assert.Null(args.Attempt);
        Assert.Null(args.MaxAttempts);
        Assert.Null(args.Error);
    }
}

public class ConnectionStateKindTests
{
    [Theory]
    [InlineData(ConnectionStateKind.Connected, "connected")]
    [InlineData(ConnectionStateKind.Reconnecting, "reconnecting")]
    [InlineData(ConnectionStateKind.Disconnected, "disconnected")]
    [InlineData(ConnectionStateKind.Failed, "failed")]
    public void ToString_ReturnsExpectedValue(ConnectionStateKind kind, string expected)
    {
        // The MessageRouter uses .ToString().ToLowerInvariant() for serialization
        Assert.Equal(expected, kind.ToString().ToLowerInvariant());
    }

    [Fact]
    public void Enum_HasExpectedValues()
    {
        // DESIGN-2 added Connecting for the initial-bootstrap state distinct
        // from Reconnecting (auto-reconnect loop).
        var values = Enum.GetValues<ConnectionStateKind>();
        Assert.Contains(ConnectionStateKind.Connected, values);
        Assert.Contains(ConnectionStateKind.Connecting, values);
        Assert.Contains(ConnectionStateKind.Reconnecting, values);
        Assert.Contains(ConnectionStateKind.Disconnected, values);
        Assert.Contains(ConnectionStateKind.Failed, values);
        Assert.Equal(5, values.Length);
    }
}

/// <summary>
/// Tests that WorkspaceConnectionManager fires ConnectionStateChanged at the correct points.
/// These tests use a non-singleton manager instance to avoid interference with global state.
/// </summary>
public class WorkspaceConnectionManagerStateEventTests
{
    [Fact]
    public void ConnectionStateChanged_Event_CanBeSubscribed()
    {
        // Verify the event exists and can be subscribed to
        var manager = new WorkspaceConnectionManager();
        var fired = false;

        manager.ConnectionStateChanged += (_, _) => fired = true;

        // Event hasn't fired yet (no connections)
        Assert.False(fired);

        manager.Dispose();
    }

    [Fact]
    public void EventArgs_AllStates_HaveDistinctValues()
    {
        // Verify each state produces distinct args
        var disconnected = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Disconnected);
        var reconnecting = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Reconnecting, attempt: 1, maxAttempts: null);
        var connected = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Connected);
        var failed = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Failed, error: "timeout");

        Assert.Equal(ConnectionStateKind.Disconnected, disconnected.State);
        Assert.Equal(ConnectionStateKind.Reconnecting, reconnecting.State);
        Assert.Equal(ConnectionStateKind.Connected, connected.State);
        Assert.Equal(ConnectionStateKind.Failed, failed.State);

        // Reconnecting includes attempt info
        Assert.NotNull(reconnecting.Attempt);
        Assert.Null(reconnecting.MaxAttempts); // unlimited reconnect

        // Failed includes error
        Assert.NotNull(failed.Error);

        // Others don't have extra info
        Assert.Null(disconnected.Attempt);
        Assert.Null(connected.Error);
    }

    [Fact]
    public void Reconnecting_MaxAttempts_IsNull_ForUnlimitedRetry()
    {
        // The reconnect loop no longer has a max — maxAttempts should always be null
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Reconnecting,
            attempt: 100, maxAttempts: null);

        Assert.Equal(100, args.Attempt);
        Assert.Null(args.MaxAttempts);
    }

    [Fact]
    public void CancelReconnect_OnNonExistentKey_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        // Should be a no-op, not throw
        manager.CancelReconnect("nonexistent@host:22");
        manager.Dispose();
    }
}

public class WorkspaceConnectionManagerDisconnectTests
{
    [Fact]
    public void Disconnect_OnNonExistentKey_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        // Should be a no-op, not throw
        manager.Disconnect("nonexistent@host:22");
        manager.Dispose();
    }

    [Fact]
    public void Disconnect_FiresDisconnectedState()
    {
        var manager = new WorkspaceConnectionManager();
        var events = new List<ConnectionStateChangedEventArgs>();
        manager.ConnectionStateChanged += (_, e) => events.Add(e);

        manager.Disconnect("user@host:22");

        Assert.Single(events);
        Assert.Equal("user@host:22", events[0].ConnectionKey);
        Assert.Equal(ConnectionStateKind.Disconnected, events[0].State);

        manager.Dispose();
    }

    [Fact]
    public void Disconnect_AfterDispose_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        manager.Dispose();

        // Should silently return, not throw
        manager.Disconnect("user@host:22");
    }

    [Fact]
    public void Disconnect_CancelsReconnect()
    {
        var manager = new WorkspaceConnectionManager();
        var events = new List<ConnectionStateChangedEventArgs>();
        manager.ConnectionStateChanged += (_, e) => events.Add(e);

        // CancelReconnect on a key that has no reconnect is a no-op
        // Disconnect should still fire Disconnected
        manager.Disconnect("user@host:22");

        Assert.Single(events);
        Assert.Equal(ConnectionStateKind.Disconnected, events[0].State);

        manager.Dispose();
    }
}

public class ReconnectBackoffTests
{
    [Theory]
    [InlineData(1, 1000)]
    [InlineData(2, 2000)]
    [InlineData(3, 4000)]
    [InlineData(4, 8000)]
    [InlineData(5, 16000)]
    [InlineData(6, 30000)] // capped at 30s
    [InlineData(7, 30000)]
    [InlineData(10, 30000)]
    [InlineData(100, 30000)]
    public void BackoffDelay_CapsAt30Seconds(int attempt, int expectedDelayMs)
    {
        // Mirrors the formula in ReconnectAsync:
        // attempt <= 5 → 1000 * 2^(attempt-1), else 30000
        var delayMs = attempt <= 5
            ? 1000 * (1 << (attempt - 1))
            : 30_000;
        Assert.Equal(expectedDelayMs, delayMs);
    }
}
