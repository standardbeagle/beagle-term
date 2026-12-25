using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/secret-store-race.kdl: SecretRpcHandler on a host without a vault, a program that asks to store a secret and two
/// windows. The windows' part (SecretStoreRelay) is played by the driver, as is the vault: it is on the user's computer.
///
/// Bindings: take = secret.takeStore; report and fails = secret.answerStore from the window that took it; windowGoes =
/// CleanupClient, as the daemon calls it; deadline and givesUp pass the two bounds on the test clock. declines sends
/// secret.answerStore {reason} from the other window, parked at <c>secret.store.declining</c>; inTime and tooLate let it go on.
/// Observed: the program's own reply to secret.store, and the other window's reply.
/// </summary>
sealed class SecretStoreDriver : IScenarioDriver
{
    public const string Fixture = "a-host-asks-to-store-a-secret";
    private const string Other = "other";
    private const string Point = "secret.store.declining";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly ArmedTime _time = new();
    private readonly Peer _program, _window, _other;
    private readonly SecretRpcHandler _secrets;
    private Flight _store = null!;
    private Flight? _decline;
    private string _id = "";
    private bool _taken, _overdue, _inVault;

    public SecretStoreDriver()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>(StringComparer.Ordinal);
        (_program, _window, _other) = (new Peer(clients), new Peer(clients), new Peer(clients));
        _window.Client.TryDeclareWindow();
        _other.Client.TryDeclareWindow();
        _secrets = new SecretRpcHandler(null, new SecretLeaseCache(), _time, clients: clients);
    }

    public void Dispose() => _seams.Dispose();

    public async Task<Reply?> StartAsync()
    {
        _store = Flight.Send("program", _secrets, _program, "secret.store",
            new JsonObject { ["secrets"] = new JsonArray(new JsonObject { ["name"] = "SW_KEY", ["value"] = "not-a-secret" }) });
        // Armed: its four minutes run on the test clock, so moving it counts.
        if (!await Waits.UntilAsync(() => _time.Armed == 1)) return Reply.Fault("the request was never opened");
        _id = _secrets.PendingStoreIds.Single();
        return null;
    }

    private Task<JsonElement> WindowAsync(string method, JsonObject args)
    {
        args["storeId"] = _id;
        return Rpc.CallAsync(_secrets, _window, method, args);
    }

    private async Task<Reply> AnsweredAsync()
    {
        await _store.Reply.WaitAsync(Bound);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "take":
                if (Rpc.Refusal(await WindowAsync("secret.takeStore", [])) is { } late) return late;
                _taken = true;
                return Reply.Done();
            case "puts":
                _inVault = true;
                return Reply.Done();
            case "report":
                if (Rpc.Refusal(await WindowAsync("secret.answerStore", new JsonObject { ["stored"] = new JsonArray("SW_KEY") })) is { } unheard) return unheard;
                return await AnsweredAsync();
            case "fails":
                if (Rpc.Refusal(await WindowAsync("secret.answerStore", new JsonObject { ["reason"] = "failed" })) is { } unsaid) return unsaid;
                return await AnsweredAsync();
            case "windowGoes":
                _secrets.CleanupClient(_window.Client.Id);
                return await AnsweredAsync();
            case "deadline":
                _time.Advance(SecretRpcHandler.StoreAnswerTimeout);
                if (!_taken) return await AnsweredAsync();
                _overdue = true;
                return await Waits.UntilAsync(() => _time.Armed == 2 || _store.Reply.IsCompleted) ? Reply.Done() : Reply.Fault("the program neither waits nor was answered");
            case "givesUp":
                _time.Advance(SecretRpcHandler.TakenAnswerTimeout);
                return await AnsweredAsync();
            case "declines":
                _seams.Arm(Other, Point);
                _decline = Flight.Send(Other, _secrets, _other, "secret.answerStore", new JsonObject { ["storeId"] = _id, ["reason"] = "declined" });
                return await _seams.UntilParkedAsync(Other, Point) ? Reply.Done() : Reply.Fault("the decline never stood before it counted");
            case "inTime":
            case "tooLate":
                if (!_seams.Go(Other)) return Reply.Fault("the decline was not parked");
                await _decline!.Reply.WaitAsync(Bound);
                return r.Action == "inTime" ? await AnsweredAsync() : Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Vault": return Reply.Ok(_inVault ? "Holds" : "Without");
            case "Decline":
                return Reply.Ok(_decline is null ? "Unsent" : _seams.ParkedAt(Other) is not null ? "Sent"
                    : _decline.Outcome switch { "" => "Counted", "not-found" => "Refused", var o => $"Other({o ?? "unanswered"})" });
        }
        // An answer that is wrongly on its way to the program would come now.
        await _seams.SettleAsync("program", _store.Reply);
        return Reply.Ok(_store.Outcome switch
        {
            null => _overdue ? "Overdue" : _taken ? "Taken" : "Open",
            "" => "Stored",
            "failed" => "Failed",
            "declined" => "Declined",
            "unanswered" => "Unanswered",
            "unconfirmed" or "window-gone" => "Unsure",
            var other => $"Other({other})",
        });
    }
}
