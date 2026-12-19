using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's half of a cd across hosts (DaemonDesktopBackend.SmartCd): a daemon's forwarded lookup is asked of
/// every OTHER host the window holds, never the one that asked, and each answer comes back labelled with how the
/// window's console reaches that host.
/// </summary>
public sealed class SmartCdForwardTests
{
    private const string Devbox = "workspace://me@devbox:22";

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class FakeDaemon(string clientId, string? lookup = null) : ISessionBridge
    {
        private readonly object _gate = new();
        private readonly List<(string Method, JsonElement Args)> _calls = [];
        public string Host => "fake";
        public string? ClientId => clientId;
        private EventHandler<WorkspaceNotificationEventArgs>? _notification;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived
        {
            add => _notification += value;
            remove => _notification -= value;
        }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public List<(string Method, JsonElement Args)> Calls { get { lock (_gate) return [.. _calls]; } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var args = JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            lock (_gate) _calls.Add((method, args));
            var result = method switch
            {
                "desktop.list" => J("""{"daemonInstanceId":"d","rev":0,"desktops":[]}"""),
                "desktop.subscribe" => J("""{"daemonInstanceId":"d","rev":1}"""),
                "smartcd.lookup" => J(lookup ?? """{"projects":[],"places":[]}"""),
                _ => J("""{"ok":true}"""),
            };
            return Task.FromResult(new JsonRpcResponse(1, result, null));
        }

        public void Raise(string method, string json) =>
            _notification?.Invoke(this, new WorkspaceNotificationEventArgs(method, J(json)));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static DaemonDesktopBackend.SmartCdHostIdentity? Describe(string? host) => host switch
    {
        null => new("local", "local", null, "thispc"),
        Devbox => new("me@devbox:22", "workspace", Devbox, "devbox"),
        _ => null,
    };

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task CrossHost_ALookupFromOneHost_IsAskedOfTheOthers_AndLabelledHowTheConsoleReachesThem()
    {
        var local = new FakeDaemon("gui-local",
            """{"projects":[{"name":"agnt","key":"origin:x/agnt","roots":[{"path":"/home/me/work/core/agnt","score":4}]}],"places":[]}""");
        var remote = new FakeDaemon("gui-remote");
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }) { DescribeHost = Describe };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync(Devbox);

        remote.Raise("smartcd.forwardRequested", """{"forwardId":"s1","words":["agnt"]}""");
        await Until(() => remote.Calls.Any(c => c.Method == "smartcd.forwardResult"));

        // The asking host is never asked about itself.
        Assert.DoesNotContain(remote.Calls, c => c.Method == "smartcd.lookup");
        var lookup = Assert.Single(local.Calls, c => c.Method == "smartcd.lookup").Args;
        Assert.Equal(["agnt"], lookup.GetProperty("words").EnumerateArray().Select(w => w.GetString()));

        var answer = remote.Calls.Single(c => c.Method == "smartcd.forwardResult").Args;
        Assert.Equal("s1", answer.GetProperty("forwardId").GetString());
        Assert.True(answer.GetProperty("ok").GetBoolean());
        var host = Assert.Single(answer.GetProperty("result").GetProperty("hosts").EnumerateArray());
        Assert.Equal("local", host.GetProperty("hostKey").GetString());
        Assert.Equal("thispc", host.GetProperty("label").GetString());
        Assert.Equal("agnt", host.GetProperty("projects")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task WithoutAWayToNameHosts_NoHostIsOffered()
    {
        var local = new FakeDaemon("gui-local");
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { });
        var result = await backend.LookupOtherHostsAsync(Devbox, ["agnt"]);
        Assert.Empty(result["hosts"]!.AsArray());
    }
}
