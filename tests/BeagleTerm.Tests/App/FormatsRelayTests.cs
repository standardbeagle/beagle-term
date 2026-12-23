using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>The window tells every host how its user reads dates and times (DaemonDesktopBackend.Formats).</summary>
public sealed class FormatsRelayTests
{
    private const string Devbox = "workspace://me@devbox:22";

    private sealed class FakeDaemon(string clientId) : ISessionBridge
    {
        private readonly List<(string Method, JsonElement Args)> _calls = [];
        public string Host => "fake";
        public string? ClientId => clientId;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public List<string> Reports
        {
            get
            {
                lock (_calls)
                    return [.. _calls.Where(c => c.Method == "formats.report").Select(c =>
                        $"{c.Args.GetProperty("timeZone").GetString()} used={c.Args.GetProperty("used").GetBoolean()} window={c.Args.GetProperty("window").GetBoolean()}")];
            }
        }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (_calls) _calls.Add((method, JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            var result = method switch
            {
                "desktop.list" => """{"daemonInstanceId":"d","rev":0,"desktops":[]}""",
                "desktop.subscribe" => """{"daemonInstanceId":"d","rev":1}""",
                _ => """{"ok":true}""",
            };
            return Task.FromResult(new JsonRpcResponse(1, JsonDocument.Parse(result).RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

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
    public async Task EveryHostIsTold_AlsoOneThatConnectsLater_WhichIsNotAUse()
    {
        FakeDaemon local = new("l"), remote = new("r");
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote), notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.ReportFormatsAsync("en-IN", "Asia/Kolkata", "h12", 7, used: true);
        Assert.Equal(["Asia/Kolkata used=True window=True"], local.Reports);

        await backend.GetLayoutAsync(Devbox);
        await Until(() => remote.Reports.Count > 0);
        Assert.Equal(["Asia/Kolkata used=False window=True"], remote.Reports);
    }

    [Fact]
    public async Task ABackgroundPage_DoesNotSpeakForTheOneInUse()
    {
        FakeDaemon local = new("l");
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.ReportFormatsAsync("en-IN", "Asia/Kolkata", "h12", 7, used: true);
        await backend.ReportFormatsAsync("de-DE", "Europe/Berlin", "h23", 1, used: false);
        Assert.Equal(["Asia/Kolkata used=True window=True"], local.Reports);
    }
}
