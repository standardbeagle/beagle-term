using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.ProjectWork;

namespace BeagleTerm.Tests.App;

/// <summary>A host with the session server's own goals: what it keeps outlives every connection to it.</summary>
internal sealed class GoalHost
{
    public readonly TransportConfig Config;
    public readonly GoalStore Goals;
    private readonly ProjectGoalRpcHandler _handler;

    public GoalHost(string directory, string uri, TimeProvider? time = null)
    {
        Config = uri == TransportConfig.LocalConnectionKey ? new LocalTransportConfig() : TransportConfig.Parse(uri)!;
        Goals = new GoalStore(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".db"), time);
        _handler = new ProjectGoalRpcHandler(new HostWork(new GitHubReposTests.Gh(), time, new WorktrackTasksTests.Worktrack { Installed = false }) { Goals = Goals });
    }

    public string Key => Config.ServedByLocalDaemon ? TransportConfig.LocalConnectionKey : Config.ConnectionKey!;

    /// <summary>All that it holds, deleted goals and removed links too.</summary>
    public string All()
    {
        var held = Goals.Read();
        return JsonSerializer.Serialize(new { goals = held.Goals.Values.OrderBy(g => g.Id, StringComparer.Ordinal), links = held.Links });
    }

    public Bridge Connect() => new(_handler);

    /// <summary>One connection to it: the window's requests and its answers cross as they do on the wire.</summary>
    internal sealed class Bridge(ProjectGoalRpcHandler handler) : ISessionBridge
    {
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> _asked = new();
        public (string Method, JsonElement Params)[] Asked => [.. _asked];
        public int Count(string method) => _asked.Count(a => a.Method == method);
        public string Host => "stub";
        /// <summary>A session server from before the goals.</summary>
        public bool IsOlder { get; set; }
        /// <summary>Runs when it was asked, before it does anything.</summary>
        public Func<string, Task>? OnAsked { get; set; }
        /// <summary>Runs when it has done what was asked, before its answer leaves.</summary>
        public Func<string, Task>? OnDone { get; set; }

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("cut"));

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var asked = JsonSerializer.SerializeToElement(@params ?? new { });
            _asked.Enqueue((method, asked));
            if (OnAsked is { } before) await before(method).WaitAsync(ct);
            if (IsOlder) return new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"));
            var (client, wire) = WireCapture.NewClient();
            await using var _ = client;
            await handler.HandleAsync(method, client, new JsonRpcRequest(1L, method, asked), ct);
            var reply = await wire.WaitForAsync(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number, TestTimeouts.Hang);
            if (OnDone is { } after) await after(method).WaitAsync(ct);
            return reply.TryGetProperty("error", out var e)
                ? new JsonRpcResponse(1L, null, new JsonRpcError(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!,
                    e.TryGetProperty("data", out var data) ? data : null))
                : new JsonRpcResponse(1L, reply.GetProperty("result"), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}

internal static class GoalCarrierTesting
{
    /// <summary>As the relay tells it once a host has made the user's change.</summary>
    public static void Changed(this GoalCarrier carrier, GoalHost on, GoalChange made) =>
        carrier.Changed(on.Key, [.. made.Goals.Select(g => JsonSerializer.SerializeToElement(g))], [.. made.Links.Select(l => JsonSerializer.SerializeToElement(l))]);
}
