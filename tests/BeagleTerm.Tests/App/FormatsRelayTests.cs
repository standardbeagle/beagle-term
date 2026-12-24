using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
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

        /// <summary>The age in whole hours: the test takes some milliseconds itself.</summary>
        private static string Ago(JsonElement args) =>
            args.TryGetProperty("usedAgoMs", out var ms) ? $"used {(int)TimeSpan.FromMilliseconds(ms.GetInt64()).TotalHours}h ago" : "never used";

        public List<string> Reports
        {
            get
            {
                lock (_calls)
                    return [.. _calls.Where(c => c.Method == "formats.report").Select(c =>
                        $"{c.Args.GetProperty("timeZone").GetString()} seq={c.Args.GetProperty("seq").GetInt64()} window={c.Args.GetProperty("window").GetBoolean()} {Ago(c.Args)}")];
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
    public async Task EveryHostIsTold_AlsoOneThatConnectsLater_WhichHearsWhenTheWindowWasUsed()
    {
        FakeDaemon local = new("l"), remote = new("r");
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote), notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.ReportFormatsAsync("p1", "en-IN", "Asia/Kolkata", "h12", 7, TimeSpan.FromHours(2));
        Assert.Equal(["Asia/Kolkata seq=1 window=True used 2h ago"], local.Reports);

        await backend.GetLayoutAsync(Devbox);
        await Until(() => remote.Reports.Count > 0);
        Assert.Equal(["Asia/Kolkata seq=2 window=True used 2h ago"], remote.Reports);
    }

    [Fact]
    public async Task ABackgroundPage_DoesNotSpeakForTheOneInUse()
    {
        FakeDaemon local = new("l");
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.ReportFormatsAsync("p1", "en-IN", "Asia/Kolkata", "h12", 7, TimeSpan.FromHours(1));
        await backend.ReportFormatsAsync("p2", "de-DE", "Europe/Berlin", "h23", 1, null);
        await backend.ReportFormatsAsync("p2", "de-DE", "Europe/Berlin", "h23", 1, TimeSpan.FromHours(3));
        Assert.Equal(["Asia/Kolkata seq=1 window=True used 1h ago"], local.Reports);
        await backend.ReportFormatsAsync("p2", "de-DE", "Europe/Berlin", "h23", 1, TimeSpan.Zero);
        Assert.Equal("Europe/Berlin seq=2 window=True used 0h ago", local.Reports[^1]);
    }

    /// <summary>A page that starts in the background says the system's formats, and its stored choices arrive after that.</summary>
    [Fact]
    public async Task ThePageThatSpokeLast_MayChangeItsMindWithoutBeingUsed()
    {
        FakeDaemon local = new("l");
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.ReportFormatsAsync("p1", "en-US", "America/Chicago", "h12", 7, null);
        await backend.ReportFormatsAsync("p1", "en-IN", "Asia/Kolkata", "h12", 7, null);
        Assert.Equal(["America/Chicago seq=1 window=True never used", "Asia/Kolkata seq=2 window=True never used"], local.Reports);
    }
}
