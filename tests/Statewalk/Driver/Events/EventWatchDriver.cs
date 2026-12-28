using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/event-watch-race.kdl: events.subscribe on a real EventBus, and the clean-up of the connection it came on.
///
/// Bindings: subscribes = events.subscribe, parked at <c>events.subscribed</c>; answered and undone = the rest of it; leaves and
/// cleanedUp = the two steps the daemon's own clean-up takes: it marks the client, then calls CleanupClient.
/// Observed: how many watches the bus has, and whether the request was answered.
/// </summary>
sealed class EventWatchDriver : IScenarioDriver
{
    public const string Fixture = "a-client-about-to-watch-events";
    private const string Actor = "request", Point = "events.subscribed", Method = "events.subscribe";
    private const int Id = 1;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly EventBus _bus = new();
    private readonly EventRpcHandler _events;
    private readonly Peer _peer = new();
    private Task? _request;
    private bool _cleaned;

    public EventWatchDriver() => _events = new EventRpcHandler(_bus, _ => false);

    public Task<Reply?> StartAsync()
    {
        _seams.Arm(Actor, Point);
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "subscribes":
                var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(Id, Method, new JsonObject()))!;
                _request = SeamControl.Start(Actor, () => _events.HandleAsync(Method, _peer.Client, request, CancellationToken.None));
                return await _seams.UntilParkedAsync(Actor, Point) ? Reply.Done() : Reply.Fault("the watch was never registered");
            case "answered" or "undone":
                if (!_seams.Go(Actor)) return Reply.Fault("the request was not parked");
                await _request!.WaitAsync(Bound);
                return Reply.Done();
            case "leaves":
                _peer.Client.MarkDisconnectCleanupStarted();
                return Reply.Done();
            case "cleanedUp":
                _events.CleanupClient(_peer.Client.Id);
                _cleaned = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Client" => Reply.Ok(_cleaned ? "Gone" : _peer.Client.DisconnectCleanupStarted ? "Leaving" : "Connected"),
        "Watch" => Reply.Ok(_bus.SubscriptionCount == 0 ? "None" : "Held"),
        "Request" => Reply.Ok(_request is null ? "Unsent" : !_request.IsCompleted ? "Registered" : _peer.Reply(Id) is null ? "Undone" : "Answered"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
