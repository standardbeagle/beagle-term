using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// xUnit collection fixture that starts a single in-process SessionServer and exposes both a
/// "Local" BridgeSessionContext (via local bridge config) and a "Remote" BridgeSessionContext
/// (via WSL config) for the life of the test collection.
///
/// Both contexts use BridgeSessionContext since all sessions now route through session bridges.
/// Sharing one server across all collection members avoids repeated PowerShell runspace
/// initializations (each runspace cold-start takes ~2-3 s). Tests that need isolated server
/// state (InProcessSessionServerTests, PtySessionIntegrationTests, TransportStartupIntegrationTests)
/// are intentionally kept outside this collection.
/// </summary>
public sealed class SharedSessionServerFixture : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;

    public ISessionBridge Bridge { get; private set; } = null!;
    public BridgeSessionContext LocalContext { get; private set; } = null!;
    public BridgeSessionContext RemoteContext { get; private set; } = null!;
    internal TestSessionBridgeManager BridgeManager { get; private set; } = null!;

    // The WslTransportConfig distro name drives BridgeSessionContext.Host and
    // GetEnvironmentInfo().Hostname -- must match what SessionContextIntegrationTests expects.
    internal const string RemoteDistro = "test-integration";
    internal const string RemoteSessionId = "shared-remote";
    internal const string LocalSessionId = "shared-local";

    public async Task InitializeAsync()
    {
        // Start in-process server (no SSH, WSL, or sockets required)
        (var server, Bridge) = await InProcessSessionServer.CreateAsync();
        _server = server;

        BridgeManager = new TestSessionBridgeManager(Bridge);

        // "Local" context uses LocalTransportConfig (connectionKey == "local")
        var localConfig = new LocalTransportConfig();
        // Connected, not just constructed: ps.* requires a session manager the daemon holds
        // (it no longer creates one for whatever id it is handed), which is what sm.connect makes.
        LocalContext = await MultiSessionTestHelpers.ConnectAsync(BridgeManager, localConfig, LocalSessionId);

        // "Remote" context uses WslTransportConfig (connectionKey == distro name)
        var remoteConfig = new WslTransportConfig { Distro = RemoteDistro };
        RemoteContext = await MultiSessionTestHelpers.ConnectAsync(BridgeManager, remoteConfig, RemoteSessionId);
    }

    public async Task DisposeAsync()
    {
        RemoteContext?.Dispose();
        LocalContext?.Dispose();
        if (_server != null) await _server.DisposeAsync();
    }

    /// <summary>Returns the context for the given "Local" or "Remote" type string.</summary>
    public ISessionContext GetContext(string contextType) => contextType switch
    {
        "Local" => LocalContext,
        "Remote" => RemoteContext,
        _ => throw new ArgumentException($"Unknown context type: {contextType}")
    };

    /// <summary>
    /// Runs a command through <see cref="ISessionContext.ExecuteAsync"/> and collects all
    /// ObjectData and error strings produced before the call returns.
    /// </summary>
    public async Task<(List<ObjectData> Objects, List<string> Errors)> RunContextAsync(
        string contextType, string command)
    {
        var ctx = GetContext(contextType);
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await ctx.ExecuteAsync(command, _ => { }, o => objects.Add(o), e => errors.Add(e));
        return (objects, errors);
    }

    /// <summary>
    /// Sends ps.execute directly over the bridge and collects raw JSON ps.object / ps.error
    /// notifications until ps.complete, with a diagnostic timeout.
    /// </summary>
    public async Task<(List<JsonElement> Objects, List<string> Errors, JsonElement Complete)>
        ExecuteAndCollectAsync(string command, TimeSpan? timeout = null)
    {
        timeout ??= TestTimeouts.Hang;
        var objects = new List<JsonElement>();
        var errors = new List<string>();
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allNotifications = new List<(string method, string raw)>();

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            allNotifications.Add((e.Method, e.Params?.GetRawText() ?? "null"));
            if (e.Params is not { } p) return;

            switch (e.Method)
            {
                case "ps.object":
                    if (p.TryGetProperty("data", out var dataEl))
                        objects.Add(dataEl.Clone());
                    break;
                case "ps.error":
                    if (p.TryGetProperty("error", out var errEl))
                        errors.Add(errEl.GetString() ?? errEl.GetRawText());
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult(p.Clone());
                    break;
            }
        }

        Bridge.NotificationReceived += OnNotification;
        try
        {
            var response = await Bridge.SendRequestAsync("ps.execute", new { command });
            if (response.IsError)
                throw new InvalidOperationException($"ps.execute failed: {response.Error?.Message}");

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(timeout.Value));
            if (completed != completeTcs.Task)
            {
                var diag = string.Join("\n", allNotifications.Select(n =>
                    $"  {n.method}: {n.raw[..Math.Min(200, n.raw.Length)]}"));
                throw new TimeoutException(
                    $"Timed out waiting for ps.complete after {timeout.Value.TotalSeconds}s. " +
                    $"Notifications received ({allNotifications.Count}):\n{diag}");
            }

            return (objects, errors, await completeTcs.Task);
        }
        finally
        {
            Bridge.NotificationReceived -= OnNotification;
        }
    }
}

/// <summary>
/// xUnit collection definition -- all classes annotated with [Collection("IntegrationServer")]
/// share one <see cref="SharedSessionServerFixture"/> and run serially within the collection.
/// </summary>
[CollectionDefinition("IntegrationServer")]
public class IntegrationServerCollection : ICollectionFixture<SharedSessionServerFixture> { }
