using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/secret-terminal-request.kdl: SecretRpcHandler over a real vault, a caller with a terminal's token and one window. The
/// window's part (SecretStoreRelay) is played by the driver.
///
/// Bindings: asks and asksNobody = secret.store with the token; putsItself = secret.put with it; take = secret.takeStore; puts =
/// secret.store from the window; report and declines = secret.answerStore; deadline passes the bound on the test clock; closes takes
/// the window out of the daemon's clients.
/// Observed: the vault's list, and the replies the terminal got.
/// </summary>
sealed class SecretTerminalDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-terminal-beside-the-vault";
    private const string Key = "SW_ASKED";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly ArmedTime _time = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new(StringComparer.Ordinal);
    private readonly string _terminalId = "statewalk-" + Guid.NewGuid().ToString("N");
    private Peer _terminal = null!, _window = null!;
    private SecretVault _vault = null!;
    private SecretRpcHandler _secrets = null!;
    private string _token = "";
    private Flight? _store, _put;
    private string _id = "";
    private bool _taken;

    public Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(directory);
        _vault = SecretVault.Open(directory, new OwnerOnlyFileKeyProtector());
        (_terminal, _window) = (new Peer(_clients), new Peer(_clients));
        _window.Client.TryDeclareWindow();
        _token = ProcessTokens.Issue(_terminalId);
        _secrets = new SecretRpcHandler(_vault, new SecretLeaseCache(), _time, clients: _clients);
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose() => ProcessTokens.Revoke(_terminalId);

    private JsonObject AsTerminal(JsonObject args)
    {
        args[ProcessTokens.Param] = _token;
        return args;
    }

    private static JsonObject Store() =>
        new() { ["secrets"] = new JsonArray(new JsonObject { ["name"] = Key, ["value"] = "not-a-secret" }) };

    private Task<JsonElement> WindowAsync(string method, JsonObject args)
    {
        args["storeId"] = _id;
        return Rpc.CallAsync(_secrets, _window, method, args);
    }

    private async Task<Reply> AnsweredAsync()
    {
        await _store!.Reply.WaitAsync(Bound);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "asks":
                _store = Flight.Send("terminal", _secrets, _terminal, "secret.store", AsTerminal(Store()));
                if (!await Waits.UntilAsync(() => _time.Armed == 1 || _store.Reply.IsCompleted)) return Reply.Fault("the terminal neither waits nor was answered");
                _id = _secrets.PendingStoreIds.SingleOrDefault() ?? "";
                return Reply.Done();
            case "asksNobody":
                _store = Flight.Send("terminal", _secrets, _terminal, "secret.store", AsTerminal(Store()));
                return await AnsweredAsync();
            case "putsItself":
                _put = Flight.Send("terminal", _secrets, _terminal, "secret.put",
                    AsTerminal(new JsonObject { ["name"] = "SW_PUT", ["value"] = "not-a-secret", ["scopes"] = new JsonArray("local") }));
                await _put.Reply.WaitAsync(Bound);
                return Reply.Done();
            case "take":
                if (Rpc.Refusal(await WindowAsync("secret.takeStore", [])) is { } late) return late;
                _taken = true;
                return Reply.Done();
            case "puts":
                return Rpc.Refusal(await Rpc.CallAsync(_secrets, _window, "secret.store", Store())) ?? Reply.Done();
            case "report":
                if (Rpc.Refusal(await WindowAsync("secret.answerStore", new JsonObject { ["stored"] = new JsonArray(Key) })) is { } unheard) return unheard;
                return await AnsweredAsync();
            case "declines":
                if (Rpc.Refusal(await WindowAsync("secret.answerStore", new JsonObject { ["reason"] = "declined" })) is { } unsaid) return unsaid;
                return await AnsweredAsync();
            case "deadline":
                _time.Advance(SecretRpcHandler.StoreAnswerTimeout);
                return await AnsweredAsync();
            case "closes":
                _clients.TryRemove(_window.Client.Id, out _);
                _secrets.CleanupClient(_window.Client.Id);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Vault" => _vault.List().Any(s => s.Name == Key) ? "Holds" : "Without",
        "Window" => _clients.ContainsKey(_window.Client.Id) ? "Here" : "Away",
        "Put" => _vault.List().Any(s => s.Name == "SW_PUT") ? "Made" : _put?.Outcome switch
        {
            null => "Unsent",
            "not-you" => "Refused",
            var other => $"Other({other})",
        },
        _ => _store is null ? "Unsent" : _store.Outcome switch
        {
            null => _taken ? "Taken" : "Open",
            "" => "Stored",
            "declined" => "Declined",
            "unanswered" => "Unanswered",
            "no-window" => "NoWindow",
            var other => $"Other({other})",
        },
    }));
}
