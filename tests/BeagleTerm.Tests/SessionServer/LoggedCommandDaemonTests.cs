using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>A program started with a secret in its arguments and environment: the daemon's log and its events name the program only.</summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class LoggedCommandDaemonTests : IAsyncLifetime
{
    private readonly string _secret = $"secret-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<string> _events = new();
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += OnNotification;
        var subscribed = await _bridge.SendRequestAsync("events.subscribe", new { types = new[] { "process.*" } });
        Assert.False(subscribed.IsError, subscribed.Error?.Message);
    }

    public async Task DisposeAsync()
    {
        _bridge.NotificationReceived -= OnNotification;
        await _server.DisposeAsync();
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Method == "events.event") _events.Enqueue(e.Params?.GetRawText() ?? "");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStartedProgram_IsNamedWithoutItsArguments(bool usePty)
    {
        var (program, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", $"rem {_secret}" })
            : ("sh", new[] { "-c", $": {_secret}" });
        var spawn = await SpawnAsync(program, args, usePty);
        Assert.False(spawn.IsError, spawn.Error?.Message);
        var id = spawn.Result!.Value.GetProperty("processId").GetString()!;
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; !_events.Any(e => e.Contains("process.started", StringComparison.Ordinal) && e.Contains(id, StringComparison.Ordinal)); await Task.Delay(20))
            Assert.True(DateTime.UtcNow < until, "no process.started event: " + string.Join("\n", _events));
        Assert.Contains(_events, e => e.Contains(id, StringComparison.Ordinal) && e.Contains("\"args\":2", StringComparison.Ordinal));
        Assert.Contains($"{program} (2 args)", ServerLog.ReadAllForTests());
        NothingSaysTheSecret();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProgramThatCannotStart_IsNamedWithoutItsArguments(bool usePty)
    {
        var program = $"none-{Guid.NewGuid():N}"[..20];
        var spawn = await SpawnAsync(program, [_secret], usePty);
        Assert.True(spawn.IsError, "the spawn did not fail");
        Assert.Contains(program, ServerLog.ReadAllForTests());
        NothingSaysTheSecret();
    }

    /// <summary>A whole command line sent as the program: the system's own error quotes it.</summary>
    [Fact]
    public async Task AWholeLineSentAsTheProgram_IsNotQuotedWhenItCannotStart()
    {
        var program = $"none-{Guid.NewGuid():N}"[..20];
        var spawn = await SpawnAsync($"{program} --token {_secret}", [], usePty: false);
        Assert.True(spawn.IsError, "the spawn did not fail");
        Assert.Contains(program, ServerLog.ReadAllForTests());
        NothingSaysTheSecret();
    }

    private async Task<JsonRpcResponse> SpawnAsync(string program, string[] args, bool usePty)
    {
        var sm = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = $"logged-{Guid.NewGuid():N}" });
        Assert.False(sm.IsError, sm.Error?.Message);
        return await _bridge.SendRequestAsync("process.spawn", new
        {
            sessionManagerId = sm.Result!.Value.GetProperty("sessionManagerId").GetString(), command = program, args, usePty, cols = 80, rows = 24,
            env = new Dictionary<string, string> { ["BEAGLE_LOGGED_COMMAND_TEST"] = _secret },
        });
    }

    private void NothingSaysTheSecret()
    {
        Assert.DoesNotContain(_secret, ServerLog.ReadAllForTests());
        Assert.DoesNotContain(_events, e => e.Contains(_secret, StringComparison.Ordinal));
    }
}
